using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PickCanvas
{
    internal static class EditableClipboardFormat
    {
        internal const string Name = "local.personal.PickCanvas.editable-token";
        internal static readonly DataFormat<byte[]> Token = DataFormat.CreateBytesPlatformFormat(Name);

        internal static byte[] Encode(Guid token) => Encoding.UTF8.GetBytes(token.ToString("D"));

        // HGLOBAL은 요청보다 큰 zero-filled 블록을 돌려줄 수 있어 뒤쪽 정렬 패딩만 허용한다.
        internal static Guid? Decode(byte[] bytes) =>
            bytes != null
            && bytes.Length >= 36
            && bytes.Length <= 64
            && bytes.Skip(36).All(x => x == 0)
            && Guid.TryParseExact(Encoding.UTF8.GetString(bytes, 0, 36), "D", out Guid token)
                ? token
                : null;
    }

    public sealed partial class EditorWindow
    {
        ICaptureService capture;
        CaptureSettings captureSettings = new CaptureSettings();
        CheckBox copySetting,
            saveSetting,
            activateSetting;
        TextBox folderSetting;
        HotkeyField screenHotkey,
            windowHotkey,
            regionHotkey;
        bool captureRecoveryBlocked;
        bool hotkeyRecording;
        readonly HashSet<Task> pendingCopies = new HashSet<Task>();
        readonly System.Threading.SemaphoreSlim fallbackCopyGate = new System.Threading.SemaphoreSlim(1, 1);

        long HoldClipboardBytes(long bytes)
        {
            ImageLimits.Reserve(checked(Document.WorkspaceBytes + bytes));
            return HoldBytes(bytes);
        }

        static long ClipboardElementBytes(Element source)
        {
            Page proof = new Page(Raster.Own(1, 1, new byte[4]));
            proof.Elements.Add(source);
            proof.Validate();
            return proof.MemoryBytes - 4;
        }

        sealed class EditableCopy : IDisposable
        {
            readonly EditorWindow owner;
            long lease;
            internal readonly Guid Token = Guid.NewGuid();
            internal Element Element;

            internal EditableCopy(EditorWindow owner, Element source)
            {
                this.owner = owner;
                lease = owner.HoldClipboardBytes(ClipboardElementBytes(source));
                try
                {
                    Element = source.Clone();
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                Element = null;
                if (lease != 0)
                {
                    owner.ReleaseBytes(lease);
                    lease = 0;
                }
            }
        }

        EditableCopy editableCopy;
        Raster privateClipboardImage;
        Guid? privateClipboardToken;
        long privateClipboardLease;
        internal Guid? EditableClipboardToken => editableCopy?.Token;

        internal void ClearEditableClipboard()
        {
            EditableCopy previous = editableCopy;
            editableCopy = null;
            previous?.Dispose();
        }

        internal void DisposeClipboardState()
        {
            ClearEditableClipboard();
            privateClipboardImage = null;
            privateClipboardToken = null;
            if (privateClipboardLease != 0)
            {
                ReleaseBytes(privateClipboardLease);
                privateClipboardLease = 0;
            }
        }

        // 후보 snapshot은 게시 성공 때만 단일 캐시가 된다. 실패하면 이전 캐시와 모델을 보존한다.
        internal async Task CopyToClipboardAsync(Func<Raster, Guid?, Action, Task> publish)
        {
            if (windowClosed || closingFlow || Active?.Document == null || Active.Document.EditingLocked)
                return;
            Page page = Active.Document.Page;
            Element source = page.Elements.FirstOrDefault(x => x.Id == page.Selected);
            EditableCopy candidate = null;
            bool accepted = false;
            try
            {
                Box bounds = source == null ? null : Document.CopyBounds(source);
                long previewBytes =
                    source == null
                        ? ImageLimits.ByteCount(page.Selection?.W ?? page.W, page.Selection?.H ?? page.H)
                        : ImageLimits.ByteCount(bounds.W, bounds.H);
                long working = source == null ? checked(page.MemoryBytes * 5) : checked(previewBytes * 5);
                // UI에서만 회수 가능한 Undo를 먼저 정리한다. 인코딩 worker에서는 이력을 건드리지 않는다.
                long transferWorking =
                    OperatingSystem.IsWindows() && !BuildIdentity.Development
                        ? checked(previewBytes * 6 + 2 * 1024 * 1024)
                        : checked(previewBytes * 2 + 2 * 1024 * 1024);
                Document.ReserveWorkspace(
                    checked((source == null ? 0 : ClipboardElementBytes(source)) + Math.Max(working, transferWorking))
                );
                Raster preview;
                if (source != null)
                {
                    candidate = new EditableCopy(this, source);
                    preview = Raster.Draw(bounds.W, bounds.H, dc =>
                    {
                        using (dc.PushTransform(Matrix.CreateTranslation(-bounds.X, -bounds.Y)))
                            candidate.Element.Draw(dc);
                    });
                }
                else
                {
                    preview = page.Render();
                    if (page.Selection != null)
                        preview = preview.Crop(page.Selection);
                }
                ImageLimits.Reserve(
                    checked(
                        Document.WorkspaceBytes + preview.Data.LongLength + Json.Memory(preview.Extra) + 1024 * 1024
                    )
                );
                await TrackClipboardCopy(preview, () =>
                    publish(preview, candidate?.Token, () =>
                    {
                        if (accepted || windowClosed)
                            return;
                        EditableCopy previous = editableCopy;
                        editableCopy = candidate;
                        accepted = true;
                        previous?.Dispose();
                    })
                );
            }
            finally
            {
                if (!accepted)
                    candidate?.Dispose();
            }
        }

        internal Point VisibleCanvasCenter(Document target)
        {
            Point fallback = new Point(target.Page.W / 2.0, target.Page.H / 2.0);
            if (Canvas.Document != target)
                return fallback;
            ScrollContentPresenter viewport = scroll
                .GetVisualDescendants()
                .OfType<ScrollContentPresenter>()
                .FirstOrDefault();
            if (viewport == null || viewport.Bounds.Width <= 0 || viewport.Bounds.Height <= 0)
                return fallback;
            Point? origin = viewport.TranslatePoint(new Point(0, 0), Canvas);
            if (!origin.HasValue)
                return fallback;
            Rect visible = new Rect(
                (origin.Value.X - CanvasView.Padding) / Canvas.Zoom,
                (origin.Value.Y - CanvasView.Padding) / Canvas.Zoom,
                viewport.Bounds.Width / Canvas.Zoom,
                viewport.Bounds.Height / Canvas.Zoom
            ).Intersect(new Rect(0, 0, target.Page.W, target.Page.H));
            return visible.Width > 0 && visible.Height > 0 ? visible.Center : fallback;
        }

        internal async Task<bool> PasteFromClipboardAsync(
            bool newTab,
            Func<Task<IAsyncDataTransfer>> read,
            Func<long> generation = null
        )
        {
            if (windowClosed || closingFlow)
                return false;
            Document target = Active?.Document;
            Guid? tabId = Active?.Id;
            bool create = newTab || target == null;
            if (target?.EditingLocked == true)
                return false;
            Point center = target == null ? default : VisibleCanvasCenter(target);
            long version = generation?.Invoke() ?? 0;
            bool Valid() =>
                !windowClosed
                && !closingFlow
                && (
                    target == null || (!target.EditingLocked && Entries.Any(x => x.Id == tabId && x.Document == target))
                );
            void SameGeneration()
            {
                if (generation != null && generation() != version)
                    throw new InvalidOperationException(
                        "붙여넣는 동안 클립보드가 변경되었습니다. 다시 붙여넣으십시오."
                    );
            }
            long temporaryLease = 0;
            ModalDepth++;
            try
            {
                using IAsyncDataTransfer data = await read();
                SameGeneration();
                if (!Valid())
                    return false;
                IAsyncDataTransferItem item = data?.Items.FirstOrDefault(x => x.Contains(EditableClipboardFormat.Token))
                    ?? data?.Items.FirstOrDefault(x => x.Contains(DataFormat.Bitmap));
                if (item == null)
                    throw new InvalidOperationException("클립보드에 이미지가 없습니다.");
                Guid? token = EditableClipboardFormat.Decode(
                    await item.TryGetValueAsync(EditableClipboardFormat.Token)
                );
                SameGeneration();
                if (!Valid())
                    return false;
                Element element;
                bool editable = token.HasValue && editableCopy?.Token == token.Value;
                if (editable)
                    element = editableCopy.Element;
                else
                {
                    using var bitmap = await item.TryGetBitmapAsync();
                    SameGeneration();
                    if (!Valid())
                        return false;
                    if (bitmap == null)
                        throw new InvalidOperationException("클립보드에 이미지가 없습니다.");
                    temporaryLease = HoldClipboardBytes(
                        ImageLimits.ByteCount(bitmap.PixelSize.Width, bitmap.PixelSize.Height)
                    );
                    Raster image = Raster.FromBitmapSource(bitmap);
                    element = new Element
                    {
                        Kind = "image",
                        Raster = image,
                        Box = new Box(0, 0, image.W, image.H),
                    };
                }
                if (create)
                {
                    Box bounds = Document.CopyBounds(element);
                    long bytes = checked(
                        ImageLimits.ByteCount(bounds.W, bounds.H) + (editable ? ClipboardElementBytes(element) : 0)
                    );
                    ImageLimits.Reserve(checked(Document.WorkspaceBytes + bytes * 3));
                    long held = HoldClipboardBytes(bytes);
                    try
                    {
                        Page initialPage;
                        if (editable)
                        {
                            Element initial = element.Clone();
                            initial.Id = Guid.NewGuid();
                            initial.Box.X -= bounds.X;
                            initial.Box.Y -= bounds.Y;
                            if (initial.Clip != null)
                            {
                                initial.Clip.X -= bounds.X;
                                initial.Clip.Y -= bounds.Y;
                            }
                            initialPage = new Page(new Raster(bounds.W, bounds.H));
                            initialPage.Elements.Add(initial);
                            initialPage.Selected = initial.Id;
                        }
                        else
                            initialPage = new Page(element.Raster);
                        Document document = new Document(UniqueTitle("붙여넣은 이미지"), initialPage)
                        {
                            RequiresInitialSave = true,
                        };
                        if (Active?.Id == tabId)
                            AddDocument(document, null, false);
                        else
                        {
                            TabEntry entry = new TabEntry
                            {
                                Id = document.Id,
                                Document = document,
                                Title = document.Title,
                            };
                            Entries.Add(entry);
                            ScheduleSessionRecovery(entry);
                            RefreshTabs();
                        }
                    }
                    finally
                    {
                        ReleaseBytes(held);
                    }
                }
                else
                {
                    if (target.InsertElement(element, center) == Guid.Empty)
                        return false;
                    TabEntry entry = Entries.First(x => x.Id == tabId && x.Document == target);
                    if (entry.IsCapture)
                        CaptureEdited(entry);
                    entry.Title = target.Title;
                    ScheduleSessionRecovery(entry);
                    if (Active == entry)
                    {
                        Changed();
                        SelectTool("move");
                    }
                    else
                        RefreshTabs();
                }
                return true;
            }
            finally
            {
                if (temporaryLease != 0)
                    ReleaseBytes(temporaryLease);
                ModalDepth--;
            }
        }

        sealed class PrivateClipboardRead : IAsyncDataTransfer
        {
            DataTransfer data = new DataTransfer();
            Action release;

            internal PrivateClipboardRead(Raster image, Guid? token, Action release)
            {
                this.release = release;
                DataTransferItem item = new DataTransferItem();
                item.Set(DataFormat.Bitmap, () => image.ToBitmapSource());
                if (token.HasValue)
                    item.Set(EditableClipboardFormat.Token, EditableClipboardFormat.Encode(token.Value));
                data.Add(item);
            }

            public IReadOnlyList<DataFormat> Formats => data.Formats;
            public IReadOnlyList<IAsyncDataTransferItem> Items => ((IAsyncDataTransfer)data).Items;

            public void Dispose()
            {
                data = null;
                Action action = release;
                release = null;
                action?.Invoke();
            }
        }

        internal Task PublishPrivateClipboardAsync(Raster image, Guid? token, Action published)
        {
            long held = HoldClipboardBytes(checked(image.Data.LongLength + Json.Memory(image.Extra)));
            Raster snapshot;
            try
            {
                snapshot = image.Clone();
            }
            catch
            {
                ReleaseBytes(held);
                throw;
            }
            long previous = privateClipboardLease;
            privateClipboardImage = snapshot;
            privateClipboardToken = token;
            privateClipboardLease = held;
            if (previous != 0)
                ReleaseBytes(previous);
            published();
            return Task.CompletedTask;
        }

        internal Task<IAsyncDataTransfer> ReadPrivateClipboardAsync()
        {
            if (privateClipboardImage == null)
                return Task.FromResult<IAsyncDataTransfer>(null);
            long held = HoldClipboardBytes(
                checked(privateClipboardImage.Data.LongLength + Json.Memory(privateClipboardImage.Extra))
            );
            return Task.FromResult<IAsyncDataTransfer>(
                new PrivateClipboardRead(privateClipboardImage, privateClipboardToken, () => ReleaseBytes(held))
            );
        }

        async Task PublishClipboardAsync(Raster image, Guid? token, Action published, bool manual)
        {
            if (BuildIdentity.Development)
            {
                await PublishPrivateClipboardAsync(image, token, published);
                return;
            }
            if (!PlatformEnabled || Clipboard == null)
                throw new NotSupportedException("클립보드를 사용할 수 없습니다.");
            bool Allowed() => PlatformEnabled && !windowClosed && (manual || !closingFlow);
            if (OperatingSystem.IsWindows())
                await WindowsClipboard.SetImageAsync(
                    image,
                    TryGetPlatformHandle()?.Handle ?? IntPtr.Zero,
                    Allowed,
                    null,
                    token,
                    published
                );
            else if (OperatingSystem.IsMacOS())
                await MacClipboard.SetImageAsync(image, Allowed, null, token, published);
            else
            {
                await fallbackCopyGate.WaitAsync();
                try
                {
                    if (!Allowed())
                        throw new InvalidOperationException("창을 닫는 동안에는 이미지를 복사할 수 없습니다.");
                    using var bitmap = image.ToBitmapSource();
                    DataTransfer data = new DataTransfer();
                    DataTransferItem item = new DataTransferItem();
                    item.SetBitmap(bitmap);
                    if (token.HasValue)
                        item.Set(EditableClipboardFormat.Token, EditableClipboardFormat.Encode(token.Value));
                    data.Add(item);
                    await Clipboard.SetDataAsync(data);
                    await Clipboard.FlushAsync();
                    published();
                }
                finally
                {
                    fallbackCopyGate.Release();
                }
            }
        }

        // 수명 task는 오류를 삼키는 작업이 아니라 종료용 신호다. 실제 오류는 원래 호출자에게 전달한다.
        internal async Task TrackClipboardCopy(Raster image, Func<Task> copy)
        {
            long held = 0;
            TaskCompletionSource<bool> lifetime = new TaskCompletionSource<bool>();
            pendingCopies.Add(lifetime.Task);
            // Mac은 원본과 고정 IDAT/행/zlib/pipe 버퍼를 포함한다. Windows의 기존 native 준비 경계는 유지한다.
            try
            {
                held = HoldBytes(checked(image.Data.LongLength + Json.Memory(image.Extra) + 1024 * 1024));
                await copy();
            }
            finally
            {
                if (held != 0)
                    ReleaseBytes(held);
                pendingCopies.Remove(lifetime.Task);
                lifetime.TrySetResult(true);
            }
        }

        internal async Task DrainClipboardCopies()
        {
            while (pendingCopies.Count > 0)
                await Task.WhenAll(pendingCopies.ToArray());
        }

        sealed class WindowClipboard : IClipboardSink
        {
            readonly EditorWindow window;
            readonly bool manual;

            internal WindowClipboard(EditorWindow window, bool manual = false)
            {
                this.window = window;
                this.manual = manual;
            }

            public async Task SetImageAsync(Raster image)
            {
                if (!window.PlatformEnabled || window.windowClosed)
                    throw new InvalidOperationException("검증 프로필에서는 일반 클립보드를 사용하지 않습니다.");
                await window.TrackClipboardCopy(image, () =>
                    window.PublishClipboardAsync(image, null, window.ClearEditableClipboard, manual)
                );
            }
        }

        internal static Task PersistClipboardBitmap(Avalonia.Input.Platform.IClipboard clipboard, Raster image)
        {
            return PersistClipboardBitmap(
                image,
                bitmap => clipboard.SetBitmapAsync(bitmap),
                () => clipboard.FlushAsync()
            );
        }

        internal static async Task PersistClipboardBitmap(
            Raster image,
            Func<Avalonia.Media.Imaging.Bitmap, Task> set,
            Func<Task> flush
        )
        {
            using var bitmap = image.ToBitmapSource();
            await set(bitmap);
            await flush();
        }

        partial void InitializePlatform(bool enabled)
        {
            if (!enabled)
                return;
            Safe(() =>
            {
                captureSettings = CaptureSettingsStore.Load(Profile);
                capture = PlatformServices.CreateCaptureService(
                    new CaptureServiceConfig
                    {
                        LibraryDirectory = Path.Combine(Profile, "captures"),
                        Settings = captureSettings,
                        Clipboard = new WindowClipboard(this),
                        RequestAllowed = () =>
                            !windowClosed && !closingFlow && !captureRecoveryBlocked && !hotkeyRecording,
                    }
                );
                capture.Completed += CaptureCompleted;
                capture.Failed += (_, e) =>
                    status.Text = (e.Cancelled ? "캡처를 취소했습니다." : "캡처 실패: " + e.Message);
                foreach (CaptureRecord record in capture.Library.Records)
                {
                    Guid.TryParse(record.Id, out Guid id);
                    Entries.Add(
                        new TabEntry
                        {
                            Id = id,
                            Title = record.Title,
                            IsCapture = true,
                            CaptureId = record.Id,
                            ArchivePath = Path.Combine(capture.Library.DirectoryPath, record.Filename),
                        }
                    );
                }
                RefreshTabs();
                string[] warnings = capture.RegisterHotkeys();
                if (warnings.Length > 0)
                    status.Text = string.Join(" · ", warnings);
            });
        }

        partial void DisposePlatform()
        {
            capture?.Dispose();
            DisposeClipboardState();
        }

        partial void LoadCaptureRaster(TabEntry entry, ref Raster image)
        {
            if (entry.CaptureId == null)
                return;
            CaptureRecord record = capture?.Library.Records.FirstOrDefault(x => x.Id == entry.CaptureId);
            if (record == null)
                throw new InvalidDataException("보관 목록에서 캡처를 찾을 수 없습니다. 원본은 변경하지 않았습니다.");
            image = capture.Library.LoadImage(record);
        }

        partial void RecoveryMaterialized()
        {
            if (!captureRecoveryBlocked || Entries.Any(x => x.PendingRaster != null))
                return;
            captureRecoveryBlocked = false;
            if (!closingFlow && capture != null)
            {
                string[] warnings = capture.RegisterHotkeys();
                if (warnings.Length > 0)
                    status.Text = string.Join(" · ", warnings);
            }
        }

        void BlockCaptureForRecovery(TabEntry entry, Exception error)
        {
            captureRecoveryBlocked = true;
            capture?.CancelPending();
            capture?.UnregisterHotkeys();
            entry.Warning =
                "캡처 원본을 메모리에 보존했습니다. 다른 문서를 닫은 후 이 탭을 다시 선택하여 저장하십시오. 복구 전까지 새 캡처를 중단합니다. "
                + error.Message;
            status.Text = entry.Warning;
        }

        partial void CaptureEdited(TabEntry entry)
        {
            entry.IsCapture = false;
            entry.Document.RequiresInitialSave = true;
        }

        partial void CaptureSaved(TabEntry entry)
        {
            if (capture == null || entry.CaptureId == null)
                return;
            try
            {
                string[] warnings = capture.Library.RemoveMany(new[] { entry.CaptureId });
                entry.CaptureId = null;
                entry.ArchivePath = null;
                if (warnings.Length > 0)
                    entry.Warning = string.Join(" · ", warnings);
            }
            catch (IOException error)
            {
                entry.Warning = "편집은 유지되었습니다. 보관 목록 정리를 완료하지 못했습니다: " + error.Message;
            }
            catch (UnauthorizedAccessException error)
            {
                entry.Warning = "편집은 유지되었습니다. 보관 목록 정리를 완료하지 못했습니다: " + error.Message;
            }
        }

        partial void RenameCapture(TabEntry entry, string title)
        {
            if (entry.CaptureId != null)
                capture?.Library.Rename(entry.CaptureId, title);
        }

        partial void BeforeCloseCaptures(TabEntry[] entries)
        {
            // 앱을 끝낼 때도 사용자가 고른 대로 지운다. 남겨 두면 저장하지 않기로 한 캡처가 다음 실행에 다시 열린다.
            if (capture == null)
                return;
            string[] ids = entries.Where(x => x.CaptureId != null).Select(x => x.CaptureId).ToArray();
            if (ids.Length > 0)
            {
                string[] warnings = capture.Library.RemoveMany(ids);
                if (warnings.Length > 0)
                    status.Text = string.Join(" · ", warnings);
            }
        }

        partial void PrepareCaptureDrain(ref Task task)
        {
            // 플랫폼을 제외한 빌드에도 기존 partial 종료 경계를 유지한다.
            if (pendingCopies.Count > 0)
                task = DrainClipboardCopies();
            if (capture == null || capture.PendingCount == 0)
                return;
            status.Text = "캡처 처리 완료 후 닫기를 계속합니다.";
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>();
            DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            timer.Tick += delegate
            {
                if (capture.PendingCount == 0)
                {
                    timer.Stop();
                    completion.TrySetResult(true);
                }
            };
            timer.Start();
            task = Task.WhenAll(task, completion.Task);
        }

        bool CaptureReady()
        {
            if (!PlatformEnabled)
            {
                status.Text = "검증 프로필에서는 OS 화면을 캡처하지 않습니다.";
                return false;
            }
            if (closingFlow)
                return false;
            if (captureRecoveryBlocked)
            {
                status.Text = "메모리에 보존한 캡처를 먼저 저장하거나 닫으십시오.";
                return false;
            }
            if (capture == null)
            {
                status.Text = "캡처 서비스를 사용할 수 없습니다.";
                return false;
            }
            return true;
        }

        partial void CaptureMenu()
        {
            if (CaptureReady())
                OpenMenu(BuildCaptureMenu());
        }

        partial void CaptureRegion()
        {
            if (CaptureReady())
                capture.Request(CaptureKind.Region);
        }

        partial void RefreshStartKeys()
        {
            startCaptureKeys.Text = KeyText(Gesture(captureSettings.RegionHotkey));
        }

        internal ContextMenu BuildCaptureMenu()
        {
            // 메뉴 폭이 긴 이름과 단축키를 함께 담지 못해 끝 글자가 잘리므로 최소 폭을 준다.
            ContextMenu menu = new ContextMenu { MinWidth = 260 };
            AddMenu(
                menu,
                "영역 선택 (드래그)…",
                () => capture.Request(CaptureKind.Region),
                Gesture(captureSettings.RegionHotkey)
            );
            AddMenu(
                menu,
                "전체 화면",
                () => capture.Request(CaptureKind.Screen),
                Gesture(captureSettings.ScreenHotkey)
            );
            AddMenu(menu, "창 선택…", () => capture.RequestWindowPick(), Gesture(captureSettings.WindowHotkey));
            return menu;
        }

        // 메뉴에 보여 주기만 한다. 실제 전역 단축키 등록은 캡처 서비스가 맡는다.
        static KeyGesture Gesture(CaptureHotkey hotkey)
        {
            uint code = hotkey.VirtualKey;
            if (!hotkey.Enabled || !CaptureHotkey.IsSupportedKey(code))
                return null;
            Key key =
                code >= 0x70 ? Key.F1 + (int)(code - 0x70)
                : code >= 0x41 ? Key.A + (int)(code - 0x41)
                : Key.D0 + (int)(code - 0x30);
            KeyModifiers modifiers = KeyModifiers.None;
            if ((hotkey.Modifiers & HotkeyModifiers.Ctrl) != 0)
                modifiers |= KeyModifiers.Control;
            if ((hotkey.Modifiers & HotkeyModifiers.Alt) != 0)
                modifiers |= KeyModifiers.Alt;
            if ((hotkey.Modifiers & HotkeyModifiers.Shift) != 0)
                modifiers |= KeyModifiers.Shift;
            if ((hotkey.Modifiers & HotkeyModifiers.Meta) != 0)
                modifiers |= KeyModifiers.Meta;
            return new KeyGesture(key, modifiers);
        }

        void CaptureCompleted(object sender, CaptureCompletedEventArgs e)
        {
            Safe(() =>
            {
                TabEntry target = new TabEntry
                {
                    Id = Guid.TryParse(e.Record.Id, out Guid id) ? id : Guid.NewGuid(),
                    Title = e.Record.Title,
                    IsCapture = true,
                    CaptureId = e.LibraryIndexed ? e.Record.Id : null,
                    ArchivePath = e.LibraryIndexed
                        ? Path.Combine(capture.Library.DirectoryPath, e.Record.Filename)
                        : e.RecoveryPath,
                };
                if (windowClosed)
                    return;
                if (target.ArchivePath == null)
                    target.PendingRaster = e.Image;
                Entries.Add(target);
                if (target.PendingRaster != null)
                {
                    try
                    {
                        target.PendingLeaseBytes = HoldBytes(target.PendingRaster.Data.LongLength);
                    }
                    catch (Exception error)
                        when (error is IOException
                            || error is InvalidDataException
                            || error is InvalidOperationException
                        )
                    {
                        BlockCaptureForRecovery(target, error);
                    }
                }
                if (textEditor == null && ModalDepth == 0 && !Canvas.HasGesture && !closingFlow)
                {
                    try
                    {
                        Activate(target);
                    }
                    catch (Exception error)
                    {
                        if (target.PendingRaster != null)
                            BlockCaptureForRecovery(target, error);
                        else
                            target.Warning = "캡처는 보관되었으나 편집 문서를 열지 못했습니다. " + error.Message;
                        status.Text = target.Warning;
                        RefreshTabs();
                    }
                }
                else
                    RefreshTabs();
                if (e.Warnings.Length > 0)
                    status.Text = string.Join(" · ", e.Warnings);
                if (e.ActivateRequested && ModalDepth == 0 && textEditor == null && !Canvas.HasGesture && !closingFlow)
                {
                    Show();
                    if (WindowState == WindowState.Minimized)
                        WindowState = WindowState.Normal;
                    Activate();
                }
            });
        }

        partial void PastePlatform(bool newTab, TaskCompletionSource<bool> completion)
        {
            _ = PasteImage();
            async Task PasteImage()
            {
                try
                {
                    if (!PlatformEnabled && !BuildIdentity.Development)
                    {
                        status.Text = "검증 프로필에서는 일반 클립보드를 사용하지 않습니다.";
                        completion.TrySetResult(false);
                        return;
                    }
                    Func<long> generation =
                        OperatingSystem.IsWindows() ? WindowsClipboard.SequenceNumber
                        : OperatingSystem.IsMacOS() ? MacClipboard.ChangeCount
                        : null;
                    bool pasted = BuildIdentity.Development
                        ? await PasteFromClipboardAsync(newTab, ReadPrivateClipboardAsync)
                        : await PasteFromClipboardAsync(newTab, () => Clipboard.TryGetDataAsync(), generation);
                    completion.TrySetResult(pasted);
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
            }
        }

        partial void BuildPlatformSettings(StackPanel panel)
        {
            panel.Children.Add(Skin.TextBlock("캡처 후 동작", 14));
            copySetting = new CheckBox { Content = "자동 복사", IsChecked = captureSettings.AutoCopy };
            saveSetting = new CheckBox { Content = "PNG 자동 저장", IsChecked = captureSettings.AutoSave };
            activateSetting = new CheckBox
            {
                Content = "편집 창 활성화",
                IsChecked = captureSettings.ActivateAfterCapture,
            };
            panel.Children.Add(copySetting);
            panel.Children.Add(saveSetting);
            panel.Children.Add(activateSetting);
            panel.Children.Add(Skin.TextBlock("자동 저장 폴더", 12));
            folderSetting = new TextBox
            {
                Text = captureSettings.AutoSaveDirectory,
                PlaceholderText = "PNG 파일을 저장할 폴더",
                MinHeight = 36,
                Padding = new Avalonia.Thickness(10, 5),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            Skin.Label(folderSetting, "자동 저장 폴더");
            TextBox folderTarget = folderSetting;
            Grid folderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            folderRow.Children.Add(folderSetting);
            Button folderButton = Skin.Button("폴더 선택…", "자동 저장 폴더 선택", () =>
                RunAsync(async () =>
                {
                    var selected = await StorageProvider.OpenFolderPickerAsync(
                        new FolderPickerOpenOptions { Title = "자동 저장 폴더 선택", AllowMultiple = false }
                    );
                    if (selected.Count > 0 && folderTarget.IsAttachedToVisualTree())
                        folderTarget.Text = selected[0].TryGetLocalPath();
                })
            );
            Grid.SetColumn(folderButton, 1);
            folderRow.Children.Add(folderButton);
            panel.Children.Add(folderRow);
            panel.Children.Add(Skin.TextBlock("전역 캡처 단축키", 14));
            panel.Children.Add(
                Skin.TextBlock(
                    "필드를 선택하고 사용할 키 조합을 누르십시오. 해제 버튼으로 사용을 중단합니다.",
                    11,
                    Skin.Muted
                )
            );
            HotkeyField AddHotkey(string label, CaptureHotkey value)
            {
                StackPanel group = new StackPanel { Spacing = 6 };
                group.Children.Add(Skin.TextBlock(label, 12));
                HotkeyField input = new HotkeyField { Value = value };
                Skin.Label(input, label + " 단축키");
                Grid row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                row.Children.Add(input);
                Button clear = Skin.Button("해제", label + " 단축키 해제", input.Disable);
                Grid.SetColumn(clear, 1);
                row.Children.Add(clear);
                group.Children.Add(row);
                TextBlock hint = Skin.TextBlock(input.Hint, 11, Skin.Muted);
                hint.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
                input.HintChanged += () => hint.Text = input.Hint;
                group.Children.Add(hint);
                input.RecordingChanged += recording =>
                {
                    hotkeyRecording = recording;
                    if (capture == null || windowClosed || closingFlow || captureRecoveryBlocked)
                        return;
                    string[] warnings = recording ? capture.UnregisterHotkeys() : capture.RegisterHotkeys();
                    if (warnings.Length > 0)
                        status.Text =
                            (
                                recording
                                    ? "기존 단축키 해제를 완료하지 못했습니다. 앱을 다시 실행한 후 기록하십시오. "
                                    : ""
                            ) + string.Join(" · ", warnings);
                };
                panel.Children.Add(group);
                return input;
            }
            regionHotkey = AddHotkey("영역 선택 (드래그)", captureSettings.RegionHotkey);
            screenHotkey = AddHotkey("전체 화면", captureSettings.ScreenHotkey);
            windowHotkey = AddHotkey("창 선택", captureSettings.WindowHotkey);
        }

        partial void SavePlatformSettings()
        {
            if (captureRecoveryBlocked)
                throw new InvalidOperationException("메모리에 보존한 캡처를 먼저 저장하거나 닫은 후 설정하십시오.");
            CaptureHotkey screen = screenHotkey.Value,
                window = windowHotkey.Value,
                region = regionHotkey.Value;
            CaptureSettings next = new CaptureSettings
            {
                AutoCopy = copySetting.IsChecked == true,
                AutoSave = saveSetting.IsChecked == true,
                ActivateAfterCapture = activateSetting.IsChecked == true,
                AutoSaveDirectory = folderSetting.Text,
                ScreenHotkey = screen,
                WindowHotkey = window,
                RegionHotkey = region,
            };
            string[] invalid = next.ValidateHotkeys(PlatformServices.Current);
            if (invalid.Length > 0)
                throw new InvalidOperationException(string.Join(" · ", invalid));
            CaptureSettings previous = captureSettings.Snapshot();
            try
            {
                capture?.UpdateSettings(next);
                string[] errors = capture?.RegisterHotkeys() ?? Array.Empty<string>();
                if (errors.Length > 0)
                    throw new InvalidOperationException(string.Join(" · ", errors));
                CaptureSettingsStore.Save(Profile, next);
                captureSettings = next;
                RefreshStartKeys();
            }
            catch (Exception error)
            {
                capture?.UpdateSettings(previous);
                string[] restore = capture?.RegisterHotkeys() ?? Array.Empty<string>();
                if (restore.Length > 0)
                    throw new InvalidOperationException(
                        "설정을 저장하지 못했으며 일부 단축키도 복원하지 못했습니다. 앱을 다시 실행하십시오. "
                            + string.Join(" · ", restore),
                        error
                    );
                throw;
            }
        }

        partial void HelpCaptureKeys(List<(string keys, string text)> rows)
        {
            rows.Add((captureSettings.RegionHotkey.ToString(), "영역 선택 캡처"));
            rows.Add((captureSettings.ScreenHotkey.ToString(), "전체 화면 캡처"));
            rows.Add((captureSettings.WindowHotkey.ToString(), "창 선택 캡처"));
        }
    }
}
