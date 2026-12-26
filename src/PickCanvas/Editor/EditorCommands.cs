using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public sealed partial class EditorWindow
    {
        internal static readonly FilePickerFileType ProjectType = new FilePickerFileType("PickCanvas 편집 파일")
        {
            Patterns = new[] { "*.pickcanvas" },
        };
        static readonly FilePickerFileType Images = new FilePickerFileType("지원 이미지")
        {
            Patterns = OperatingSystem.IsMacOS()
                ? new[]
                {
                    "*.png",
                    "*.jpg",
                    "*.jpeg",
                    "*.jfif",
                    "*.webp",
                    "*.bmp",
                    "*.gif",
                    "*.tif",
                    "*.tiff",
                    "*.heic",
                    "*.heif",
                }
                : new[] { "*.png", "*.jpg", "*.jpeg", "*.jfif", "*.webp", "*.bmp", "*.gif", "*.tif", "*.tiff" },
        };
        static readonly FilePickerFileType SupportedFiles = new FilePickerFileType("이미지 및 PickCanvas 편집 파일")
        {
            Patterns = Images.Patterns.Concat(ProjectType.Patterns).ToArray(),
        };

        // 같은 이름의 탭이 여럿이면 번호를 붙여 구분한다.
        string UniqueTitle(string title)
        {
            string name = title;
            for (int n = 2; Entries.Any(x => x.Title == name); n++)
                name = title + " " + n;
            return name;
        }

        async Task NewImage()
        {
            if (!CommitText())
                return;
            int[] size = await SizeDialog("새 이미지", 640, 480, true);
            if (size != null)
                Safe(() => AddBlank(UniqueTitle("새 이미지"), size[0], size[1]));
        }

        async Task ResizeCanvas()
        {
            if (Active == null || !CommitText())
                return;
            EndWidthEdit();
            Canvas.Cancel();
            Document target = Active.Document;
            int[] size = await SizeDialog("캔버스 크기", target.Page.W, target.Page.H);
            if (
                size != null
                && (size[0] != target.Page.W || size[1] != target.Page.H)
                && Entries.Any(x => x.Document == target)
            )
            {
                target.Change(p => p.Resize(new Box(0, 0, size[0], size[1])));
                Changed();
            }
        }

        public void OpenPath(string path) => Safe(() => OpenFile(path));

        void OpenFile(string path)
        {
            if (Path.GetExtension(path).Equals(".pickcanvas", StringComparison.OrdinalIgnoreCase))
            {
                Document doc = new Document(Path.GetFileName(path), PageStore.Load(path));
                doc.MarkSaved();
                AddDocument(doc, path, false);
            }
            else
                AddDocument(new Document(Path.GetFileName(path), PageStore.LoadImage(path)), null, false);
        }

        async Task OpenDialog()
        {
            if (!CommitText())
                return;
            ModalDepth++;
            try
            {
                IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions
                    {
                        Title = "이미지 또는 편집 파일 열기",
                        AllowMultiple = true,
                        FileTypeFilter = new[] { SupportedFiles, Images, ProjectType },
                    }
                );
                foreach (IStorageFile file in files)
                {
                    string path = file.TryGetLocalPath();
                    if (path == null)
                        throw new NotSupportedException("로컬 파일만 열 수 있습니다.");
                    OpenPath(path);
                }
            }
            finally
            {
                ModalDepth--;
            }
        }

        async Task ImportImage()
        {
            if (Active == null || !CommitText())
                return;
            Document target = Active.Document;
            ModalDepth++;
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions
                    {
                        Title = "현재 캔버스에 이미지 삽입",
                        AllowMultiple = false,
                        FileTypeFilter = new[] { Images },
                    }
                );
                if (files.Count == 0)
                    return;
                string path = files[0].TryGetLocalPath();
                if (path == null)
                    throw new NotSupportedException("로컬 파일만 열 수 있습니다.");
                Raster image = PageStore.LoadImage(path);
                if (Entries.Any(x => x.Document == target))
                {
                    InsertRaster(target, image);
                    Changed();
                    SelectTool("move");
                }
            }
            finally
            {
                ModalDepth--;
            }
        }

        partial void PastePlatform(bool newTab, TaskCompletionSource<bool> completion);

        async Task Paste(bool newTab)
        {
            if (windowClosed || closingFlow || !CommitText())
                return;
            Canvas.Cancel();
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>();
            PastePlatform(newTab, completion);
            await completion.Task;
        }

        async Task Copy()
        {
            if (windowClosed || closingFlow || Active == null || !CommitText())
                return;
            Canvas.Cancel();
            if (!PlatformEnabled && !BuildIdentity.Development)
            {
                status.Text = "검증 프로필에서는 일반 클립보드를 사용하지 않습니다.";
                return;
            }
            await CopyToClipboardAsync(
                (image, token, published) => PublishClipboardAsync(image, token, published, true)
            );
        }

        public void PasteRaster(Raster raster, bool newTab)
        {
            if (newTab || Active == null)
            {
                Document doc = new Document(UniqueTitle("붙여넣은 이미지"), raster);
                doc.RequiresInitialSave = true;
                AddDocument(doc, null, false);
            }
            else
            {
                InsertRaster(Active.Document, raster);
                SelectTool("move");
                Changed();
            }
        }

        static void InsertRaster(Document target, Raster raster) => target.InsertImage(raster);

        public Task<bool> Save(TabEntry target, bool project) => SaveToFile(target, project, false);

        async Task<bool> SaveToFile(TabEntry target, bool project, bool copyOnly)
        {
            if (!CommitText() || !Entries.Contains(target))
                return false;
            EndWidthEdit();
            Canvas.Cancel();
            Document doc = target.Document;
            if (doc == null)
            {
                Activate(target);
                doc = target.Document;
            }
            if (doc == null)
                return false;
            if (project && doc.Page.UsesExtendedEditing)
            {
                int choice = await Message(
                    "구버전 호환 경고",
                    "이 문서는 요소 지우개·투명도·텍스트 배경·정확한 선 끝점·요소 위에 그린 펜/형광펜 획을 사용합니다.\n공통 UI 확장 형식으로 저장하며, 구버전 Mac/Windows에서 열면 이 정보가 무시되거나 손실되어 지운 내용이 다시 보이고 색·배경이 달라질 수 있습니다.\n호환이 필요하면 합성 이미지 사본으로 저장하십시오.",
                    new[] { "확장 형식으로 저장", "이미지 사본으로 저장…", "취소" }
                );
                if (!Entries.Contains(target) || target.Document != doc)
                    return false;
                if (choice == 1)
                {
                    await SaveToFile(target, false, true);
                    return false;
                }
                if (choice != 0)
                    return false;
            }
            long held = 0;
            Page snapshot = null;
            ModalDepth++;
            TaskCompletionSource<bool> saveLifetime = new TaskCompletionSource<bool>();
            pendingSaves.Add(saveLifetime.Task);
            try
            {
                held = HoldBytes(doc.Page.MemoryBytes);
                snapshot = doc.Page.Clone();
                string name = SuggestedFileName(target.Title);
                List<FilePickerFileType> formats = project
                    ? new List<FilePickerFileType> { ProjectType }
                    : PageStore
                        .SupportedFormats.Select(x => new FilePickerFileType(x + " 이미지")
                        {
                            Patterns = new[] { "*." + (x == "JPEG" ? "jpg" : x.ToLowerInvariant()) },
                        })
                        .ToList();
                IStorageFile file = await StorageProvider.SaveFilePickerAsync(
                    new FilePickerSaveOptions
                    {
                        Title = project ? "편집 파일 저장" : "이미지 저장",
                        SuggestedFileName = name,
                        DefaultExtension = project ? "pickcanvas" : "png",
                        FileTypeChoices = formats,
                        ShowOverwritePrompt = true,
                    }
                );
                if (file == null)
                    return false;
                string path = file.TryGetLocalPath();
                if (path == null)
                    throw new NotSupportedException("로컬 파일만 저장할 수 있습니다.");
                string extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                if (project && extension != "PICKCANVAS")
                    throw new InvalidOperationException("편집 파일 확장자는 .pickcanvas를 사용하십시오.");
                double quality = .9;
                if (
                    !project
                    && (
                        extension == "JPG"
                        || extension == "JPEG"
                        || extension == "HEIC"
                        || extension == "HEIF"
                        || extension == "WEBP"
                    )
                )
                {
                    double? selected = await ExportQuality(extension == "WEBP");
                    if (!selected.HasValue)
                        return false;
                    quality = selected.Value;
                }
                if (project)
                    await PageStore.SaveHeldProjectAsync(snapshot, path);
                else
                    await PageStore.SaveImageAsync(snapshot, path, extension, quality);
                // 파일 쓰기가 끝난 독점 snapshot을 저장 기준으로 넘겨 두 번째 전체 픽셀 복사를 피한다.
                if (held != 0)
                {
                    ReleaseBytes(held);
                    held = 0;
                }
                CompleteSavedSnapshot(target, doc, snapshot, path, project, copyOnly, true);
                return true;
            }
            catch (Exception ex)
            {
                ShowError(ex);
                return false;
            }
            finally
            {
                ModalDepth--;
                if (held != 0)
                    ReleaseBytes(held);
                pendingSaves.Remove(saveLifetime.Task);
                saveLifetime.TrySetResult(true);
            }
        }

        // 캡처 제목의 밀리초는 확장자가 아니다. 저장할 수 있는 형식의 확장자만 떼고 파일 이름에 쓸 수 없는 문자는 바꾼다.
        internal static string SuggestedFileName(string title)
        {
            string extension = Path.GetExtension(title).TrimStart('.').ToUpperInvariant();
            string name =
                extension is "PICKCANVAS" or "JPG" or "JFIF" or "HEIF" or "TIF"
                || PageStore.SupportedFormats.Contains(extension)
                    ? Path.GetFileNameWithoutExtension(title)
                    : title;
            return string.Concat(name.Select(x => x < ' ' || "\\/:*?\"<>|".Contains(x) ? '-' : x));
        }

        internal void CompleteSavedSnapshot(
            TabEntry target,
            Document doc,
            Page snapshot,
            string path,
            bool project,
            bool copyOnly,
            bool ownedSnapshot = false
        )
        {
            if (copyOnly)
            {
                status.Text = "이미지 사본을 저장했습니다. 편집 원본의 저장 상태는 유지됩니다.";
                return;
            }
            if (Entries.Contains(target) && target.Document == doc)
            {
                if (ownedSnapshot)
                    doc.AdoptSavedSnapshot(snapshot);
                else
                    doc.MarkSaved(snapshot);
                doc.Title = Path.GetFileName(path);
                target.Title = doc.Title;
                if (project)
                    target.ProjectPath = path;
                if (!doc.Dirty)
                {
                    target.IsCapture = false;
                    CaptureSaved(target);
                }
                Changed();
            }
        }

        static bool NeedsCloseDecision(TabEntry entry) =>
            entry.Document?.Dirty == true || entry.PendingRaster != null || entry.IsCapture;

        public async Task<bool> CloseEntries(IEnumerable<TabEntry> targets)
        {
            if (!CommitText())
                return false;
            EndWidthEdit();
            Canvas.Cancel();
            TabEntry[] closing = targets.Where(Entries.Contains).Distinct().ToArray();
            TabEntry[] needsDecision = closing.Where(NeedsCloseDecision).ToArray();
            if (needsDecision.Length > 0)
            {
                int result = await Message(
                    "미저장 문서",
                    $"{needsDecision.Length}개의 변경된 문서 또는 사용자 저장 전 캡처를 닫습니다.\n저장하지 않으면 캡처와 변경 내용이 삭제되며 되돌릴 수 없습니다.",
                    new[] { "모두 저장…", "모두 저장하지 않음", "취소" }
                );
                if (result == 0)
                {
                    foreach (TabEntry entry in needsDecision)
                    {
                        if (!await Save(entry, true))
                            return false;
                        if (NeedsCloseDecision(entry))
                        {
                            status.Text = "저장 중 새 변경이 발생하여 닫기를 중단했습니다.";
                            return false;
                        }
                    }
                }
                else if (result != 1)
                    return false;
                if (result == 0 && closing.Any(NeedsCloseDecision))
                {
                    status.Text = "저장 중 새 변경이 발생하여 닫기를 중단했습니다.";
                    return false;
                }
            }
            try
            {
                await DiscardSessionRecovery(closing);
                BeforeCloseCaptures(closing);
            }
            catch (Exception error)
            {
                foreach (TabEntry entry in closing.Where(Entries.Contains))
                    if (entry.Document?.Dirty == true || entry.PendingRaster != null)
                        ScheduleSessionRecovery(entry);
                ShowError(error);
                return false;
            }
            foreach (TabEntry entry in closing)
            {
                if (!Entries.Contains(entry))
                    continue;
                if (!entry.IsCapture && entry.Document != null && entry.Document.Page.MemoryBytes <= 64L * 1024 * 1024)
                {
                    closed.Add((entry.Document.Page, entry.Title));
                    while (closed.Count > 5 || closed.Sum(x => x.page.MemoryBytes) > 64L * 1024 * 1024)
                        closed.RemoveAt(0);
                }
                entry.Document?.Release();
                if (entry.PendingLeaseBytes > 0)
                    ReleaseBytes(entry.PendingLeaseBytes);
                entry.PendingRaster = null;
                Entries.Remove(entry);
                RecoveryMaterialized();
            }
            SyncExternalBytes();
            if (Active == null || !Entries.Contains(Active))
            {
                Active = null;
                if (Entries.Count > 0)
                    Activate(Entries.Last());
                else if (!closingAllowed && !closingFlow)
                    AddBlank("새 이미지", 640, 480);
            }
            RefreshTabs();
            return true;
        }

        void Reopen()
        {
            if (closed.Count == 0)
                return;
            var item = closed[^1];
            closed.RemoveAt(closed.Count - 1);
            SyncExternalBytes();
            try
            {
                Document doc = new Document(item.title, item.page);
                doc.RequiresInitialSave = true;
                AddDocument(doc, null, false);
            }
            catch
            {
                closed.Add(item);
                SyncExternalBytes();
                throw;
            }
        }

        async void OnClosing(object sender, WindowClosingEventArgs e)
        {
            if (closingAllowed)
                return;
            e.Cancel = true;
            if (closingFlow || !CommitText())
                return;
            closingFlow = true;
            Control content = (Control)Content;
            content.IsEnabled = false;
            try
            {
                while (pendingSaves.Count > 0)
                    await Task.WhenAll(pendingSaves.ToArray());
                while (true)
                {
                    Task drain = Task.CompletedTask;
                    PrepareCaptureDrain(ref drain);
                    await drain;
                    if (!await CloseEntries(Entries.ToArray()))
                        return;
                    drain = Task.CompletedTask;
                    PrepareCaptureDrain(ref drain);
                    await drain;
                    if (Entries.Any(NeedsCloseDecision))
                        continue;
                    closingAllowed = true;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => Close());
                    return;
                }
            }
            catch (Exception error)
            {
                ShowError(error);
            }
            finally
            {
                closingFlow = false;
                if (!closingAllowed)
                    content.IsEnabled = true;
            }
        }

        // 바탕 이미지 행과 요소 행이 같은 높이·간격·기준선을 쓰고, 선택 표식은 목록 행 안쪽에서 그린다.
        ListBoxItem ElementRow(string text, Element tag, bool selected)
        {
            Grid row = new Grid { ColumnDefinitions = new ColumnDefinitions("10,22,*,24"), Height = 34 };
            row.Children.Add(
                new Border
                {
                    Width = 3,
                    Height = 16,
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Skin.Accent,
                    IsVisible = selected,
                }
            );
            Control icon = UiIcons.Create(
                tag == null ? "image"
                    : tag.Kind == "stroke"
                        ? IsMarker(tag) ? "highlighter"
                            : "brush"
                    : tag.Kind,
                selected ? Skin.Accent : Skin.Muted,
                14
            );
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(icon, 1);
            row.Children.Add(icon);
            TextBlock label = Skin.TextBlock(text, 12);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(label, 2);
            row.Children.Add(label);
            if (tag != null && tag.Id == InspectorTextDraft?.Id)
                liveTextLabel = label;
            ListBoxItem item = new ListBoxItem { Tag = tag, Content = row };
            if (tag != null)
            {
                TabEntry owner = Active;
                Document document = owner.Document;
                Guid id = tag.Id;
                Button remove = Skin.SquareButton(
                    "",
                    ElementName(tag) + " 요소 삭제",
                    () => Safe(() => DeleteElement(owner, document, id)),
                    24
                );
                remove.Content = UiIcons.Create("trash", Skin.Muted, 14);
                remove.Background = Brushes.Transparent;
                remove.BorderBrush = Brushes.Transparent;
                Skin.Id(remove, "element-delete-" + id.ToString("N"));
                remove.Click += (_, e) => e.Handled = true;
                Grid.SetColumn(remove, 3);
                row.Children.Add(remove);
                item.ContextMenu = BuildElementMenu(owner, document, id);
            }
            return item;
        }

        bool CanEditElement(TabEntry owner, Document document, Guid id) =>
            !windowClosed
            && !closingFlow
            && owner != null
            && Active == owner
            && Entries.Contains(owner)
            && owner.Document == document
            && !document.EditingLocked
            && (document.Page.Elements.Any(e => e.Id == id) || InspectorTextDraft?.Id == id);

        internal void DeleteElement(TabEntry owner, Document document, Guid id)
        {
            if (
                CanEditElement(owner, document, id)
                && InspectorTextDraft?.Id == id
                && !document.Page.Elements.Any(e => e.Id == id)
            )
            {
                if (HasPreedit())
                {
                    status.Text = "한글 조합을 완료한 후 요소를 삭제하십시오.";
                    return;
                }
                CancelText();
                return;
            }
            if (!CanEditElement(owner, document, id) || !CommitText())
                return;
            EndWidthEdit();
            Canvas.Cancel();
            if (!CanEditElement(owner, document, id))
                return;
            document.Change(p =>
            {
                p.Elements.RemoveAll(e => e.Id == id);
                if (p.Selected == id)
                    p.Selected = null;
            });
            Changed();
        }

        internal ContextMenu BuildElementMenu(TabEntry owner, Document document, Guid id)
        {
            ContextMenu menu = new ContextMenu();
            Skin.Id(menu, "element-menu");
            if (document.Page.Elements.Any(x => x.Id == id && x.Kind == "text"))
                AddMenu(menu, "텍스트 수정", () =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        Safe(() =>
                        {
                            if (
                                CanEditElement(owner, document, id)
                                && document.Page.Elements.FirstOrDefault(x => x.Id == id) is Element text
                            )
                                EditText(text, new Point(text.Box.X, text.Box.Y));
                        })
                    )
                );
            MenuItem remove = new MenuItem { Header = "요소 삭제", Icon = UiIcons.Create("trash", Skin.Muted, 16) };
            Skin.Id(remove, "element-menu-delete");
            remove.Click += delegate
            {
                Safe(() => DeleteElement(owner, document, id));
            };
            menu.Items.Add(remove);
            menu.Items.Add(new Separator());
            void Order(int direction)
            {
                if (!CanEditElement(owner, document, id) || !CommitText() || !CanEditElement(owner, document, id))
                    return;
                document.Page.Selected = id;
                ChangeOrder(direction);
            }
            AddMenu(menu, "앞으로 한 단계", () => Order(1));
            AddMenu(menu, "뒤로 한 단계", () => Order(-1));
            AddMenu(menu, "맨 앞으로", () => Order(2));
            AddMenu(menu, "맨 뒤로", () => Order(-2));
            menu.Items.Add(new Separator());
            AddCanvasMenu(menu);
            return menu;
        }

        // 펜·도형·글자가 바탕에 묻히지 않게, 사용자가 색을 고르기 전까지는 바탕 밝기로 기본색을 정한다.
        static Ink ContrastInk(double brightness) =>
            brightness > .5 ? new Ink(0x24 / 255.0, 0x28 / 255.0, 0x2B / 255.0) : new Ink(1, 1, 1);

        bool inkPicked,
            markerActive;
        Ink parkedInk = new Ink(1, 213 / 255.0, 0);
        double parkedWidth = 24;

        void RefreshAutoInk()
        {
            if (inkPicked || Active == null)
                return;
            Ink next = ContrastInk(CanvasView.Luminance(Active.Document.Page.Base));
            if (markerActive)
                parkedInk = next;
            else
                Canvas.Ink = next;
        }

        // 형광펜은 펜과 다른 색·두께를 쓰므로 도구를 오갈 때 서로의 값을 맡겨 둔다.
        void UseMarker(bool on)
        {
            if (markerActive == on)
                return;
            markerActive = on;
            (Canvas.Ink, parkedInk) = (parkedInk, Canvas.Ink);
            (Canvas.StrokeWidth, parkedWidth) = (parkedWidth, Canvas.StrokeWidth);
        }

        void AddCanvasMenu(ContextMenu menu)
        {
            AddMenu(menu, "캔버스 크기…", () => RunAsync(ResizeCanvas));
            AddMenu(menu, "화면에 맞춤", Fit);
            AddMenu(menu, "원래 크기 (100%)", () => SetZoom(1));
        }

        void SetPaintScope(PaintScope scope)
        {
            Canvas.Cancel();
            Canvas.PaintScope = scope;
            if (
                scope == PaintScope.SelectedElement
                && Active != null
                && !Active.Document.Page.Selected.HasValue
                && Active.Document.Page.Elements.Any(x => x.Id == deselected)
            )
            {
                Active.Document.Page.Selected = deselected;
                Canvas.Refresh(false);
                RefreshInfo();
            }
            else
                RefreshPaintScopes();
            Canvas.Focus();
        }

        void RefreshPaintScopes()
        {
            foreach (var pair in paintScopes)
            {
                bool on = pair.Key == Canvas.PaintScope;
                pair.Value.Background = Skin.Surface(on);
                pair.Value.BorderBrush = on ? Skin.Accent : Skin.Edge;
            }
        }

        void SetEraserScope(EraserScope scope)
        {
            Canvas.Cancel();
            Canvas.EraserScope = scope;
            RefreshEraserScopes();
            Canvas.Focus();
        }

        void RefreshEraserScopes()
        {
            foreach (var pair in eraserScopes)
            {
                bool on = pair.Key == Canvas.EraserScope;
                pair.Value.Background = Skin.Surface(on);
                pair.Value.BorderBrush = on ? Skin.Accent : Skin.Edge;
            }
        }

        // 기존 Ink의 알 수 없는 필드(.Extra)를 보존하도록 RGBA만 바꾼 복제를 돌려준다. 배경이 없다가 색이 생길 때만 새 Ink다.
        static Ink Recolor(Ink existing, Ink color)
        {
            if (color == null)
                return null;
            if (existing == null)
                return color.Clone();
            Ink result = existing.Clone();
            result.R = color.R;
            result.G = color.G;
            result.B = color.B;
            result.A = color.A;
            return result;
        }

        static Ink InkOf(Color color) =>
            new Ink(color.R / 255.0, color.G / 255.0, color.B / 255.0) { A = color.A / 255.0 };

        void RefreshSwatches()
        {
            if (colorButton == null || bgButton == null)
                return;
            Element el =
                textEditor != null
                    ? editingElement
                    : Active?.Document.Page.Elements.FirstOrDefault(x => x.Id == Active.Document.Page.Selected);
            if (el != null && el.Kind == "image")
                el = null;
            Ink ink = el != null ? el.Ink : Canvas.Ink;
            colorButton.Background = new SolidColorBrush(ink.Color);
            Ink background = el != null && el.Kind == "text" ? el.TextBackground : Canvas.TextBackground;
            bgButton.Background = background == null ? Skin.Surface(false) : new SolidColorBrush(background.Color);
            bgButton.Content = background == null ? Skin.TextBlock("∅", 14, Skin.Muted) : null;
        }

        const string HardToReadHint =
            "글자색이 바탕색과 비슷하여 잘 보이지 않습니다. 색상 또는 글자 배경을 바꾸십시오.";
        double textBackdrop = 1;

        bool HardToRead(Element draft) =>
            draft.TextBackground == null
            && draft.Ink.A > .5
            && Math.Abs(draft.Ink.R * .2126 + draft.Ink.G * .7152 + draft.Ink.B * .0722 - textBackdrop) < .15;

        void StyleTextEditor() => StyleTextEditor(textEditor, editingElement);

        void StyleTextEditor(TextBox editor, Element draft)
        {
            if (editor == null || draft == null || editor != textEditor)
                return;
            IBrush foreground = new SolidColorBrush(draft.Ink.Color),
                fill = draft.TextBackground == null
                    ? Brushes.Transparent
                    : new SolidColorBrush(draft.TextBackground.Color),
                edge = Skin.Accent;
            if (draft.Ink.A == 0)
            {
                Ink bg = draft.TextBackground;
                double light = bg == null || bg.A < .5 ? 1 : bg.R * .2126 + bg.G * .7152 + bg.B * .0722;
                foreground = light > .5 ? Brushes.Black : Brushes.White;
            }
            editor.Background = fill;
            editor.Foreground = foreground;
            editor.CaretBrush = Skin.Accent;
            editor.BorderBrush = edge;
            // Fluent 템플릿이 포커스·호버 때 검정으로 바꾸지 못하도록 이 편집기 안에서 같은 값을 다시 정의한다.
            foreach (
                string key in new[]
                {
                    "TextControlBackground",
                    "TextControlBackgroundPointerOver",
                    "TextControlBackgroundFocused",
                    "TextControlBackgroundDisabled",
                }
            )
                editor.Resources[key] = fill;
            foreach (
                string key in new[]
                {
                    "TextControlForeground",
                    "TextControlForegroundPointerOver",
                    "TextControlForegroundFocused",
                    "TextControlForegroundDisabled",
                }
            )
                editor.Resources[key] = foreground;
            foreach (
                string key in new[]
                {
                    "TextControlBorderBrush",
                    "TextControlBorderBrushPointerOver",
                    "TextControlBorderBrushFocused",
                    "TextControlBorderBrushDisabled",
                }
            )
                editor.Resources[key] = edge;
            if (draft.Ink.A == 0)
                status.Text = "글자색이 투명합니다. 편집 중에는 안내색으로 표시하며 저장 결과는 투명합니다.";
            if (HardToRead(draft))
                status.Text = HardToReadHint;
            RefreshSwatches();
        }

        // 스와치 아래 팝업. 열 때 문서·요소 ID를 고정하고, 조작 중에는 그 요소만 미리 보여 준다.
        // 닫을 때 미리 본 값을 원래대로 되돌린 뒤 확정이면 Document.Change 한 번으로 적용해서 다른 편집·삭제·탭 전환을 건드리지 않고 Undo도 한 번이다.
        // 글 편집 중에는 원본이 아니라 편집용 복제(draft)만 바꾸고, 확정은 기존 CommitText 한 번의 Undo가 맡는다.
        void OpenColorFlyout(bool background)
        {
            if (colorFlyout.IsOpen)
            {
                colorFlyout.Close(false);
                return;
            }
            if (Active == null)
                return;
            EndWidthEdit();
            Canvas.Cancel();
            Document target = Active.Document;
            TextBox editor = textEditor;
            Element draft = editor != null ? editingElement : null;
            bool editing = draft != null;
            Element selected = editing ? draft : target.Page.Elements.FirstOrDefault(x => x.Id == target.Page.Selected);
            if (selected != null && (selected.Kind == "image" || (background && selected.Kind != "text")))
                selected = null;
            Guid? id = selected?.Id;
            Ink startInk = background
                ? (selected != null ? selected.TextBackground : Canvas.TextBackground)
                : (selected != null ? selected.Ink : Canvas.Ink);
            Ink originalInk =
                    (
                        selected == null ? null
                        : background ? selected.TextBackground
                        : selected.Ink
                    )?.Clone(),
                toolBefore = (background ? Canvas.TextBackground : Canvas.Ink)?.Clone(),
                final = null;
            bool touched = false;
            bool Alive() => Entries.Any(x => x.Document == target);
            Element Find() =>
                selected == null ? null
                : editing ? draft
                : Alive() ? target.Page.Elements.FirstOrDefault(x => x.Id == id)
                : null;
            void Assign(Element el, Ink ink)
            {
                if (background)
                    el.TextBackground = Recolor(el.TextBackground ?? originalInk, ink);
                else if (ink != null)
                {
                    Ink next = Recolor(el.Ink, ink);
                    if (el.Kind == "stroke")
                        el.SetStrokeInk(next);
                    else
                        el.Ink = next;
                }
            }
            void LiveChange(Color? color)
            {
                Safe(() =>
                {
                    Ink ink = color.HasValue ? InkOf(color.Value) : null;
                    if (!background && ink == null)
                    {
                        ink = (startInk ?? Canvas.Ink).Clone();
                        ink.A = 0;
                    }
                    touched = true;
                    final = ink;
                    if (background)
                        Canvas.TextBackground = Recolor(Canvas.TextBackground ?? toolBefore, ink);
                    else
                        Canvas.Ink = Recolor(Canvas.Ink, ink);
                    if (editing && (editor != textEditor || draft != editingElement))
                        return;
                    Element el = Find();
                    if (el != null)
                    {
                        Assign(el, ink);
                        if (editing)
                            StyleTextEditor(editor, draft);
                        else if (Active != null && Active.Document == target)
                            Canvas.Refresh(true);
                    }
                    RefreshSwatches();
                });
            }
            void FinishChange(bool commit)
            {
                Safe(() =>
                {
                    Element el = Find();
                    if (el != null && touched && !editing)
                        Assign(el, originalInk);
                    if (el != null && touched && !commit && editing)
                    {
                        Assign(el, originalInk);
                        StyleTextEditor(editor, draft);
                    }
                    if (commit && touched && !editing && el != null)
                        target.Change(p =>
                        {
                            Element e = p.Elements.FirstOrDefault(x => x.Id == id);
                            if (e != null)
                                Assign(e, final);
                        });
                    if (!commit && touched)
                    {
                        if (background)
                            Canvas.TextBackground = toolBefore;
                        else
                            Canvas.Ink = toolBefore;
                    }
                    else if (touched && !background && !markerActive)
                        inkPicked = true;
                    if (Active != null && Active.Document == target)
                        Changed();
                    RefreshSwatches();
                });
            }
            colorFlyout.Open(
                background ? bgButton : colorButton,
                startInk == null ? Colors.White : startInk.Color,
                true,
                background ? startInk == null : startInk?.A == 0,
                true,
                background ? "첫 번째 견본은 투명 배경입니다." : null,
                LiveChange,
                FinishChange
            );
        }

        Window Dialog(string title, double width, double height) =>
            new Window
            {
                Title = title,
                Width = width,
                Height = height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false,
                Background = Skin.Background,
                Foreground = Skin.Text,
                FontFamily = FontFamily,
                FontSize = 12,
            };

        public void ApplyDefaultFont(string family)
        {
            if (!FontCatalog.IsAvailable(family))
                throw new InvalidOperationException("사용 가능한 글꼴을 선택하십시오.");
            Directory.CreateDirectory(Profile);
            string json = JsonSerializer.Serialize(new { family });
            PageStore.AtomicWrite(Path.Combine(Profile, "default-font.json"), s =>
            {
                using StreamWriter writer = new StreamWriter(s, System.Text.Encoding.UTF8, 1024, true);
                writer.Write(json);
                writer.Flush();
            });
            defaultFont = family;
            FontCatalog.DefaultTextName = family;
            FontFamily = FontCatalog.Resolve(family);
            currentTextFont = family;
        }

        async Task Settings()
        {
            StackPanel panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(Skin.TextBlock("기본 글꼴 · 작업대 및 새 텍스트", 14));
            FontPicker picker = FontPicker.Create(defaultFont, null, 320);
            picker.HorizontalAlignment = HorizontalAlignment.Left;
            Skin.Id(picker, "default-font-picker");
            panel.Children.Add(picker);
            BuildPlatformSettings(panel);
            Window dialog = DialogFrame("환경설정", 600, 620, panel, out StackPanel commands);
            commands.Children.Add(DialogButton("취소", "환경설정 취소", "settings-cancel", () => dialog.Close()));
            commands.Children.Add(
                DialogButton(
                    "저장",
                    "환경설정 저장",
                    "settings-save",
                    () =>
                    {
                        Safe(() =>
                        {
                            if (!String.Equals(picker.Value, defaultFont, StringComparison.Ordinal))
                                ApplyDefaultFont(picker.Value);
                            SavePlatformSettings();
                            dialog.Close();
                        });
                    },
                    true
                )
            );
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && !e.Handled)
                {
                    dialog.Close();
                    e.Handled = true;
                }
            };
            ModalDepth++;
            try
            {
                await dialog.ShowDialog(this);
            }
            finally
            {
                ModalDepth--;
            }
        }

        partial void BuildPlatformSettings(StackPanel panel);

        partial void SavePlatformSettings();

        static readonly (string label, string key, ThemeVariant variant)[] Themes =
        {
            ("시스템 설정", "system", ThemeVariant.Default),
            ("라이트", "light", ThemeVariant.Light),
            ("다크", "dark", ThemeVariant.Dark),
        };
        string ThemePath => Path.Combine(Profile, "theme.json");

        internal ContextMenu BuildThemeMenu()
        {
            ContextMenu menu = new ContextMenu();
            foreach (var choice in Themes)
            {
                var item = choice;
                AddMenu(menu, item.label, () =>
                    Safe(() =>
                    {
                        ApplyTheme(item.variant);
                        SaveTheme(item.key);
                    })
                );
                if (Application.Current.RequestedThemeVariant == item.variant)
                    ((MenuItem)menu.Items[^1]).Icon = UiIcons.Create("check", Skin.Accent, 16);
            }
            Skin.Id(menu, "theme-menu");
            return menu;
        }

        void ApplyTheme(ThemeVariant variant)
        {
            Application.Current.RequestedThemeVariant = variant;
            RequestedThemeVariant = variant;
            RefreshTheme();
        }

        // 시스템 설정을 고른 동안에는 OS의 밝기 변경도 이 경로로 들어온다.
        void RefreshTheme()
        {
            Skin.SetLight(Application.Current.ActualThemeVariant == ThemeVariant.Light);
            RefreshSwatches();
            Canvas?.InvalidateVisual();
        }

        void SaveTheme(string theme)
        {
            Directory.CreateDirectory(Profile);
            string json = JsonSerializer.Serialize(new { theme });
            PageStore.AtomicWrite(ThemePath, s =>
            {
                using StreamWriter writer = new StreamWriter(s, new System.Text.UTF8Encoding(false), 1024, true);
                writer.Write(json);
                writer.Flush();
            });
        }

        // 테마는 문서와 무관하므로 읽지 못해도 앱은 기본 테마로 시작하고 상태 줄에 알린다.
        string LoadTheme()
        {
            if (!File.Exists(ThemePath))
                return null;
            try
            {
                if (new FileInfo(ThemePath).Length > 16384)
                    throw new InvalidDataException("테마 설정 파일이 제한을 초과했습니다.");
                using JsonDocument settings = JsonDocument.Parse(File.ReadAllText(ThemePath));
                string key =
                    settings.RootElement.ValueKind == JsonValueKind.Object
                    && settings.RootElement.TryGetProperty("theme", out JsonElement value)
                    && value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null;
                int index = Array.FindIndex(Themes, x => x.key == key);
                if (index < 0)
                    throw new InvalidDataException("테마 설정 값이 올바르지 않습니다.");
                ApplyTheme(Themes[index].variant);
                return null;
            }
            catch (Exception ex)
                when (ex is IOException
                    || ex is InvalidDataException
                    || ex is UnauthorizedAccessException
                    || ex is JsonException
                )
            {
                return "저장된 테마를 읽지 못해 기본 테마로 시작했습니다. 테마를 다시 선택하십시오.";
            }
        }

        void ThemeMenu() => OpenMenu(BuildThemeMenu());

        // 창에서 바로 여는 메뉴는 앱 글꼴을 물려받지 않아 직접 지정한다.
        void OpenMenu(ContextMenu menu)
        {
            menu.FontFamily = FontFamily;
            menu.FontSize = FontSize;
            menu.Open(this);
        }

        static bool ShortcutInput(object source) =>
            source is Control c
            && (
                c is TextBox
                || c is AutoCompleteBox
                || c is Slider
                || c.GetVisualAncestors().Any(x => x is TextBox || x is AutoCompleteBox || x is Slider)
            );

        static bool SliderInput(object source) =>
            source is Control c && (c is Slider || c.GetVisualAncestors().Any(x => x is Slider));

        bool CanNavigateDocumentTabs()
        {
            if (
                windowClosed
                || closingFlow
                || ModalDepth > 0
                || colorFlyout.IsOpen
                || fonts.IsListOpen
                || Canvas.HasGesture
                || panPointer != null
                || widthBefore != null
                || Entries.Count == 0
                || HasPreedit()
            )
                return false;
            return FocusManager?.GetFocusedElement() is not Control focused
                || !focused
                    .GetVisualDescendants()
                    .OfType<Avalonia.Controls.Presenters.TextPresenter>()
                    .Any(x => !string.IsNullOrEmpty(x.PreeditText));
        }

        void NavigateDocumentTabs(int direction, int index = -1)
        {
            if (!CanNavigateDocumentTabs())
                return;
            if (direction != 0)
                index = (Math.Max(0, Entries.IndexOf(Active)) + direction + Entries.Count) % Entries.Count;
            if (index < 0 || index >= Entries.Count)
                return;
            TabEntry target = Entries[index];
            if (!CommitText())
                return;
            // LostFocus의 숫자/글자 스타일 확정은 원래 탭에서 끝낸다.
            Canvas.Focus();
            if (!CanNavigateDocumentTabs() || !Entries.Contains(target))
                return;
            Activate(target);
            Canvas.Focus();
        }

        void InstallDocumentNativeMenu()
        {
            if (!OperatingSystem.IsMacOS())
                return;
            NativeMenu commands = new NativeMenu();
            foreach (
                var option in new[]
                {
                    ("다음 탭", 1, KeyModifiers.Control),
                    ("이전 탭", -1, KeyModifiers.Control | KeyModifiers.Shift),
                }
            )
            {
                int direction = option.Item2;
                NativeMenuItem item = new NativeMenuItem(option.Item1)
                {
                    Gesture = new KeyGesture(Key.Tab, option.Item3),
                };
                item.Click += (_, __) =>
                {
                    if (IsActive)
                        Safe(() => NavigateDocumentTabs(direction));
                };
                commands.Items.Add(item);
            }
            commands.NeedsUpdate += (_, __) =>
            {
                foreach (NativeMenuItem item in commands.Items)
                    item.IsEnabled = IsActive && !windowClosed && !closingFlow && Entries.Count > 0;
            };
            NativeMenu menu = new NativeMenu();
            menu.Items.Add(new NativeMenuItem("문서") { Menu = commands });
            NativeMenu.SetMenu(this, menu);
        }

        void NavigationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || !CanNavigateDocumentTabs())
                return;
            bool controlTab =
                e.Key == Key.Tab
                && (
                    e.KeyModifiers == KeyModifiers.Control
                    || e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)
                );
            if (!controlTab && (textEditor != null || ShortcutInput(e.Source)))
                return;
            int direction = 0,
                index = -1;
            if (
                e.Key == Key.Tab
                && (
                    e.KeyModifiers == KeyModifiers.Control
                    || e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)
                )
            )
                direction = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1;
            else if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.Shift && e.Source == Canvas)
                direction = -1;
            else if ((e.Key == Key.PageUp || e.Key == Key.PageDown) && e.KeyModifiers == KeyModifiers.Control)
                direction = e.Key == Key.PageUp ? -1 : 1;
            else if (
                e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)
                && e.Key >= Key.D1
                && e.Key <= Key.D9
            )
                index = e.Key == Key.D9 ? Entries.Count - 1 : (int)e.Key - (int)Key.D1;
            else
                return;
            e.Handled = true;
            Safe(() => NavigateDocumentTabs(direction, index));
        }

        // 연속 방향키는 한 Undo 단계로 합친다. 다른 변경·탭·요소가 끼거나 1초 이상 쉬면 새 단계다.
        Page nudgedPage;
        Guid nudgedElement;
        long nudgedAt;

        void Nudge(Guid id, int dx, int dy)
        {
            Document doc = Active.Document;
            bool merge =
                ReferenceEquals(nudgedPage, doc.Page)
                && nudgedElement == id
                && System.Diagnostics.Stopwatch.GetElapsedTime(nudgedAt) < TimeSpan.FromSeconds(1);
            void Move(Page page)
            {
                Element a = page.Elements.First(x => x.Id == id);
                a.Box.X += dx;
                a.Box.Y += dy;
                if (a.Clip != null)
                {
                    a.Clip.X += dx;
                    a.Clip.Y += dy;
                }
            }
            if (merge)
                doc.ChangeInPlace(Move);
            else
                doc.Change(Move);
            Changed();
            nudgedPage = doc.Page;
            nudgedElement = id;
            nudgedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        async void KeyDownHandler(object sender, KeyEventArgs e)
        {
            if (e.Handled || windowClosed || closingFlow || ModalDepth > 0)
                return;
            bool command = Command(e.KeyModifiers),
                shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            // 슬라이더는 방향키만 직접 쓰므로 보조 키 조합은 문서 명령으로 처리한다.
            if (
                textEditor != null
                || ShortcutInput(e.Source) && !(command && !colorFlyout.IsOpen && SliderInput(e.Source))
            )
                return;
            if (colorFlyout.IsOpen)
                colorFlyout.Close(false);
            // 드래그 중 다른 편집이 끼면 중간 상태가 이력에 남는다. 취소만 받는다.
            if (Canvas.HasGesture && e.Key != Key.Escape)
                return;
            try
            {
                if (
                    !Canvas.HasGesture
                    && command
                    && (
                        e.Key == Key.OemPlus
                        || e.Key == Key.Add
                        || e.Key == Key.OemMinus
                        || e.Key == Key.Subtract
                        || e.Key == Key.D0
                    )
                )
                {
                    SetZoom(
                        e.Key == Key.D0
                            ? 1
                            : Canvas.Zoom * ((e.Key == Key.OemPlus || e.Key == Key.Add) ? 1.25 : 1 / 1.25)
                    );
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.None)
                {
                    e.Handled = true;
                    await Help();
                    return;
                }
                if (!Canvas.HasGesture && e.KeyModifiers == KeyModifiers.None && e.Source == Canvas)
                {
                    string tool = e.Key switch
                    {
                        Key.V => "move",
                        Key.M => "select",
                        Key.I => "eyedropper",
                        Key.B => "brush",
                        Key.H => "highlighter",
                        Key.E => "eraser",
                        Key.T => "text",
                        Key.L => "line",
                        Key.R => "rectangle",
                        Key.O => "ellipse",
                        Key.A => "arrow",
                        _ => null,
                    };
                    if (tool != null)
                    {
                        SelectTool(tool);
                        e.Handled = true;
                        return;
                    }
                }
                // 대화상자를 기다리기 전에 처리했다고 알려야 같은 키가 다른 곳에서 다시 처리되지 않는다.
                if (command)
                {
                    e.Handled = true;
                    switch (e.Key)
                    {
                        case Key.N:
                            await NewImage();
                            break;
                        case Key.O:
                            await OpenDialog();
                            break;
                        case Key.V:
                            await Paste(shift);
                            break;
                        case Key.C:
                            await Copy();
                            break;
                        case Key.S:
                            if (Active != null)
                                await Save(Active, shift);
                            break;
                        case Key.Z:
                            if (shift)
                                Redo();
                            else
                                Undo();
                            break;
                        case Key.Y:
                            Redo();
                            break;
                        case Key.W:
                            if (Active != null)
                                await CloseEntries(new[] { Active });
                            break;
                        case Key.T:
                            if (shift)
                                Reopen();
                            else
                                e.Handled = false;
                            break;
                        case Key.OemComma:
                            await Settings();
                            break;
                        case Key.A:
                            if (Active != null)
                            {
                                Active.Document.Page.Selected = null;
                                Active.Document.Page.Selection = new Box(
                                    0,
                                    0,
                                    Active.Document.Page.W,
                                    Active.Document.Page.H
                                );
                                Changed();
                            }
                            break;
                        default:
                            e.Handled = false;
                            break;
                    }
                    return;
                }
                if (e.Key == Key.Escape)
                {
                    Canvas.Cancel();
                    if (Active != null)
                    {
                        Active.Document.Page.Selected = null;
                        Active.Document.Page.Selection = null;
                        Changed();
                    }
                    return;
                }
                if (Active == null)
                    return;
                Page p = Active.Document.Page;
                Element el = p.Elements.FirstOrDefault(x => x.Id == p.Selected);
                bool delete =
                    e.Key == Key.Delete
                    || (OperatingSystem.IsMacOS() && e.Key == Key.Back && e.KeyModifiers == KeyModifiers.None);
                if (delete && el != null)
                {
                    DeleteElement(Active, Active.Document, el.Id);
                    e.Handled = true;
                }
                else if (delete && p.Selection != null)
                {
                    Active.Document.Change(x =>
                    {
                        x.Base.Fill(x.Selection);
                        x.Selection = null;
                    });
                    Changed();
                    e.Handled = true;
                }
                int dx = e.Key == Key.Left ? -1
                    : e.Key == Key.Right ? 1
                    : 0,
                    dy = e.Key == Key.Up ? -1
                    : e.Key == Key.Down ? 1
                    : 0;
                if (el != null && (dx != 0 || dy != 0))
                {
                    int step = shift ? 10 : 1;
                    Nudge(el.Id, dx * step, dy * step);
                    e.Handled = true;
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }
    }
}
