using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;

namespace PickCanvas
{
    // 수동 dispatcher·자체 Raster·격리 파일·메모리 clipboard·가짜 키 등록만 사용한다.
    // UI 복구는 비표시 자체 EditorWindow를 쓴다. Mac 명시 옵션 때만 격리 이름 보드에 쓰며 일반 클립보드·화면 캡처·전역 키는 쓰지 않는다.
    public static class IntegrationValidation
    {
        internal sealed class ClipboardFixture : IAsyncDataTransfer, IAsyncDataTransferItem
        {
            internal Guid? Token;
            internal Raster Image;
            internal int TokenReads,
                BitmapReads;
            internal bool Disposed,
                ForbidBitmap;
            internal TaskCompletionSource<object> MarkerWait,
                BitmapWait;
            internal Action BitmapReading;
            public IReadOnlyList<DataFormat> Formats =>
                Token.HasValue
                    ? new DataFormat[] { EditableClipboardFormat.Token, DataFormat.Bitmap }
                    : new DataFormat[] { DataFormat.Bitmap };
            public IReadOnlyList<IAsyncDataTransferItem> Items => new IAsyncDataTransferItem[] { this };

            public Task<object> TryGetRawAsync(DataFormat format)
            {
                if (format == EditableClipboardFormat.Token)
                {
                    TokenReads++;
                    return MarkerWait?.Task
                        ?? Task.FromResult<object>(Token.HasValue ? EditableClipboardFormat.Encode(Token.Value) : null);
                }
                if (format != DataFormat.Bitmap)
                    return Task.FromResult<object>(null);
                BitmapReads++;
                if (ForbidBitmap)
                    throw new InvalidOperationException("matching token은 bitmap을 읽으면 안 됨");
                BitmapReading?.Invoke();
                return BitmapWait?.Task ?? Task.FromResult<object>(Image?.ToBitmapSource());
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeBitmap
        {
            internal int Type,
                Width,
                Height,
                Stride;
            internal ushort Planes,
                BitsPerPixel;
            internal IntPtr Pixels;
        }

        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
        static extern int GetBitmapObject(IntPtr bitmap, int size, out NativeBitmap value);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr bitmap);

        [DllImport("kernel32.dll")]
        static extern UIntPtr GlobalSize(IntPtr memory);

        [DllImport("kernel32.dll")]
        static extern uint GlobalFlags(IntPtr memory);

        static byte[] NativeBytes(IntPtr handle)
        {
            byte[] bytes = new byte[checked((int)GlobalSize(handle).ToUInt64())];
            IntPtr address = WindowsClipboard.GlobalLock(handle);
            if (address == IntPtr.Zero)
                throw new InvalidOperationException("자체 HGLOBAL 잠금 실패");
            try
            {
                Marshal.Copy(address, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                WindowsClipboard.GlobalUnlock(handle);
            }
        }

        sealed class MemoryWindowsClipboardApi : IWindowsClipboardApi, IDisposable
        {
            internal int Opens,
                Empties,
                Sets,
                Closes,
                Delays,
                Busy,
                FailSet = -1;
            internal bool FailEmpty,
                FailClose,
                Owner = true;
            internal TaskCompletionSource<bool> DelayBlock;
            internal readonly List<IntPtr> Received = new List<IntPtr>();

            public bool IsOwner(IntPtr owner) => Owner;

            public bool Open(IntPtr owner)
            {
                Assert(owner == new IntPtr(123), "복사 HWND 누락");
                Opens++;
                return Opens > Busy;
            }

            public bool Empty()
            {
                Empties++;
                return !FailEmpty;
            }

            public IntPtr Set(uint format, IntPtr handle)
            {
                if (Sets++ == FailSet)
                    return IntPtr.Zero;
                Received.Add(handle);
                return handle;
            }

            public bool Close()
            {
                Closes++;
                return !FailClose;
            }

            public Task RetryDelay()
            {
                Delays++;
                return DelayBlock?.Task ?? Task.CompletedTask;
            }

            public void Dispose()
            {
                foreach (IntPtr value in Received)
                    WindowsClipboard.GlobalFree(value);
                Received.Clear();
            }
        }

        sealed class CountingPngStream : Stream
        {
            internal long Bytes;
            internal int MaxWrite;
            internal volatile int WriteThread;
            internal bool BlockWrites;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Bytes;
            public override long Position
            {
                get => Bytes;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                Bytes += count;
                MaxWrite = Math.Max(MaxWrite, count);
                WriteThread = Environment.CurrentManagedThreadId;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
            {
                cancellation.ThrowIfCancellationRequested();
                WriteThread = Environment.CurrentManagedThreadId;
                Bytes += buffer.Length;
                MaxWrite = Math.Max(MaxWrite, buffer.Length);
                return BlockWrites
                    ? new ValueTask(Task.Delay(Timeout.Infinite, cancellation))
                    : ValueTask.CompletedTask;
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }

        sealed class ManualDispatcher : ICaptureDispatcher
        {
            sealed class Context : SynchronizationContext
            {
                readonly ManualDispatcher dispatcher;

                internal Context(ManualDispatcher dispatcher)
                {
                    this.dispatcher = dispatcher;
                }

                public override void Post(SendOrPostCallback callback, object state)
                {
                    dispatcher.Post(() => callback(state));
                }
            }

            readonly int owner = Environment.CurrentManagedThreadId;
            readonly Queue<Action> work = new Queue<Action>();
            internal bool Shutdown;

            public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;

            public void Post(Action action)
            {
                lock (work)
                {
                    if (Shutdown)
                        throw new InvalidOperationException("fixture dispatcher 종료");
                    work.Enqueue(action);
                }
            }

            internal void PumpOne()
            {
                Action action = null;
                lock (work)
                {
                    if (work.Count > 0)
                        action = work.Dequeue();
                }
                if (action == null)
                    return;
                SynchronizationContext prior = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new Context(this));
                    action();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prior);
                }
            }

            internal void Until(Func<bool> done)
            {
                Stopwatch watch = Stopwatch.StartNew();
                while (!done())
                {
                    if (watch.ElapsedMilliseconds > 10000)
                        throw new TimeoutException("격리 캡처 회귀 대기 초과");
                    PumpOne();
                    Thread.Sleep(1);
                }
            }

            internal void Flush()
            {
                for (int i = 0; i < 100; i++)
                {
                    lock (work)
                    {
                        if (work.Count == 0)
                            return;
                    }
                    PumpOne();
                }
                throw new InvalidOperationException("dispatcher 작업이 수렴하지 않음");
            }
        }

        sealed class MemoryClipboard : IClipboardSink
        {
            internal Raster Image;
            internal int Count,
                Calls,
                FirstDelayMs;
            internal bool Throw,
                ThrowAsync;
            internal TaskCompletionSource<bool> Block;

            public Task SetImageAsync(Raster image)
            {
                int call = ++Calls;
                if (Throw)
                    throw new IOException("fixture clipboard 실패");
                return CopyAsync(image, call);
            }

            async Task CopyAsync(Raster image, int call)
            {
                if (ThrowAsync)
                    throw new IOException("fixture 비동기 clipboard 실패");
                if (call == 1 && FirstDelayMs > 0)
                    await Task.Delay(FirstDelayMs);
                if (Block != null)
                    await Block.Task;
                Image = image.Clone();
                Count++;
            }
        }

        sealed class SelectionFixture : ICaptureSelectionUi
        {
            internal int CancelCount;

            public void SelectRegion(ScreenRect bounds, Action<ScreenRect?, Exception> complete)
            {
                throw new InvalidOperationException("fixture backend는 선택 GUI를 호출하면 안 됨");
            }

            public void PickWindow(IReadOnlyList<CaptureWindowInfo> windows, Action<long?> complete)
            {
                throw new InvalidOperationException("fixture backend는 창 목록 GUI를 호출하면 안 됨");
            }

            public void Cancel()
            {
                CancelCount++;
            }
        }

        sealed class MemoryBitmapTransfer : IDisposable
        {
            internal Avalonia.Media.Imaging.Bitmap Bitmap;
            internal int Sets,
                Flushes;
            internal Raster Flushed;
            internal TaskCompletionSource<bool> FlushBlock = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            public Task SetBitmapAsync(Avalonia.Media.Imaging.Bitmap bitmap)
            {
                Bitmap = bitmap;
                Sets++;
                return Task.CompletedTask;
            }

            public async Task FlushAsync()
            {
                Flushes++;
                await FlushBlock.Task;
                if (Bitmap == null)
                    throw new InvalidOperationException("flush 시 bitmap 누락");
                Flushed = Raster.FromBitmapSource(Bitmap);
            }

            public void Dispose()
            {
                Bitmap = null;
            }
        }

        sealed class GeneratedBackend : ICaptureBackend
        {
            readonly ManualDispatcher dispatcher;
            internal readonly List<CaptureRequest> Requests = new List<CaptureRequest>();
            internal long Foreground = 101;
            internal bool Hold,
                Error,
                CancelNext,
                Disposed,
                SuppressCancelCallback;
            internal int Counter,
                Active,
                MaxActive,
                CancelCount,
                ForegroundCalls;
            internal Action<Raster, Exception, bool> LastCallback,
                held;
            public CaptureCapabilities Capabilities { get; } =
                new CaptureCapabilities
                {
                    Platform = PlatformKind.Windows,
                    ScreenSupported = true,
                    WindowSupported = true,
                    RegionSupported = true,
                    HotkeysSupported = true,
                };

            internal GeneratedBackend(ManualDispatcher dispatcher)
            {
                this.dispatcher = dispatcher;
            }

            public long GetForeground()
            {
                ForegroundCalls++;
                return Foreground;
            }

            public IReadOnlyList<CaptureWindowInfo> EnumerateWindows() =>
                new[]
                {
                    new CaptureWindowInfo
                    {
                        Handle = 456,
                        Title = "자체 fixture",
                        Bounds = new ScreenRect(-50, 10, 13, 9),
                    },
                };

            public ScreenRect VirtualBounds() => new ScreenRect(-1920, -300, 4480, 1740);

            public void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete)
            {
                Requests.Add(request);
                Active++;
                MaxActive = Math.Max(MaxActive, Active);
                LastCallback = complete;
                if (Hold)
                {
                    held = complete;
                    return;
                }
                dispatcher.Post(() =>
                {
                    Active--;
                    if (Error)
                    {
                        Error = false;
                        complete(null, new IOException("fixture capture 실패"), false);
                    }
                    else if (CancelNext)
                    {
                        CancelNext = false;
                        complete(null, null, true);
                    }
                    else
                        complete(Image(++Counter), null, false);
                });
            }

            public void Cancel()
            {
                CancelCount++;
                if (held != null)
                {
                    var callback = held;
                    held = null;
                    Active--;
                    if (!SuppressCancelCallback)
                        callback(null, null, true);
                }
            }

            public void Dispose()
            {
                Disposed = true;
                Cancel();
            }
        }

        sealed class FakeHotkeys : IHotkeyRegistrar
        {
            internal int Attempts,
                FailAt,
                UnregisterCalls;
            internal bool FailUnregister,
                Disposed;
            internal readonly HashSet<CaptureKind> Registered = new HashSet<CaptureKind>();
            internal Action<CaptureKind> Pressed;

            public string[] Register(IList<KeyValuePair<CaptureKind, CaptureHotkey>> keys, Action<CaptureKind> pressed)
            {
                foreach (var key in keys)
                {
                    Attempts++;
                    if (Attempts == FailAt)
                    {
                        Registered.Clear();
                        return new[] { "fixture registration 실패" };
                    }
                    Registered.Add(key.Key);
                }
                Pressed = pressed;
                return Array.Empty<string>();
            }

            public string[] Unregister()
            {
                UnregisterCalls++;
                if (FailUnregister)
                    return new[] { "fixture unregister 실패" };
                Registered.Clear();
                Pressed = null;
                return Array.Empty<string>();
            }

            public void Dispose()
            {
                Disposed = true;
                Registered.Clear();
            }
        }

        sealed class FakeWindowsApi : IWindowsHotkeyApi
        {
            internal int Attempts,
                FailAt;
            internal bool FailUnregister;
            internal readonly HashSet<int> Registered = new HashSet<int>();

            public bool Register(int id, uint modifiers, uint key, out int error)
            {
                Attempts++;
                error = 1409;
                if (Attempts == FailAt)
                    return false;
                if (!Registered.Add(id))
                    return false;
                error = 0;
                return true;
            }

            public bool Unregister(int id) => !FailUnregister && Registered.Remove(id);
        }

        sealed class Fixture : IDisposable
        {
            internal readonly ManualDispatcher Dispatcher = new ManualDispatcher();
            internal readonly MemoryClipboard Clipboard = new MemoryClipboard();
            internal readonly SelectionFixture Selection = new SelectionFixture();
            internal readonly FakeHotkeys Hotkeys = new FakeHotkeys();
            internal readonly GeneratedBackend Backend;
            internal readonly CaptureService Service;
            internal readonly List<CaptureCompletedEventArgs> Completed = new List<CaptureCompletedEventArgs>();
            internal readonly List<CaptureFailureEventArgs> Failed = new List<CaptureFailureEventArgs>();

            internal Fixture(string directory, CaptureSettings settings = null, Func<bool> requestAllowed = null)
            {
                Backend = new GeneratedBackend(Dispatcher);
                Service = new CaptureService(
                    new CaptureServiceConfig
                    {
                        LibraryDirectory = directory,
                        Settings = settings ?? new CaptureSettings(),
                        Dispatcher = Dispatcher,
                        Clipboard = Clipboard,
                        SelectionUi = Selection,
                        Backend = Backend,
                        Hotkeys = Hotkeys,
                        RequestAllowed = requestAllowed,
                    }
                );
                Service.Completed += (_, e) => Completed.Add(e);
                Service.Failed += (_, e) => Failed.Add(e);
            }

            internal void Done(int count) =>
                Dispatcher.Until(() => Completed.Count == count && Service.PendingCount == 0);

            public void Dispose()
            {
                Service.Dispose();
                Dispatcher.Flush();
            }
        }

        static Raster Image(int n)
        {
            Raster image = new Raster(13, 9);
            for (int i = 0; i < image.Data.Length; i += 4)
            {
                image.Data[i] = (byte)n;
                image.Data[i + 1] = (byte)(n * 3);
                image.Data[i + 2] = 91;
            }
            return image;
        }

        static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }

        static void Reject(Action action)
        {
            bool rejected = false;
            try
            {
                action();
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            catch (UnauthorizedAccessException)
            {
                rejected = true;
            }
            catch (IOException)
            {
                rejected = true;
            }
            catch (ArgumentException)
            {
                rejected = true;
            }
            catch (InvalidOperationException)
            {
                rejected = true;
            }
            Assert(rejected, "거절해야 할 작업이 성공함");
        }

        static bool NoTemps(string directory) =>
            !Directory.GetFiles(directory, ".pickcanvas-*.tmp", SearchOption.AllDirectories).Any();

        public static int Run(string root)
        {
            if (String.IsNullOrWhiteSpace(root))
                throw new ArgumentException("격리 검증 경로가 필요함");
            Directory.CreateDirectory(root);
            string scratch = Path.Combine(Path.GetFullPath(root), "integration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            List<object> checks = new List<object>();
            List<MacClipboard.ClipboardTiming> clipboardTimings = new List<MacClipboard.ClipboardTiming>();
            int failures = 0,
                notRun = 0;
            void Check(string name, Action action)
            {
                try
                {
                    action();
                    checks.Add(new { name, status = "pass" });
                }
                catch (Exception error)
                {
                    failures++;
                    checks.Add(
                        new
                        {
                            name,
                            status = "fail",
                            error = error.ToString(),
                        }
                    );
                }
            }
            void WindowsCheck(string name, Action action)
            {
                if (OperatingSystem.IsWindows())
                    Check(name, action);
                else
                {
                    notRun++;
                    checks.Add(
                        new
                        {
                            name,
                            status = "notRun",
                            reason = "Windows FileShare 교체/삭제 경계: 다른 OS 통과로 옮기지 않음",
                        }
                    );
                }
            }
            Check("U14 첫 편집: 캡처 보관 원본 유지", () =>
            {
                using Fixture f = new Fixture(Path.Combine(scratch, "first-edit-archive"));
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "first-edit-profile"), false);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                try
                {
                    var captured = f.Service.Library.Store(Image(3), CaptureKind.Screen, new CaptureSettings());
                    typeof(EditorWindow).GetField("capture", flags).SetValue(w, f.Service);
                    TabEntry entry = w.Active;
                    entry.IsCapture = true;
                    entry.CaptureId = captured.Record.Id;
                    entry.ArchivePath = captured.RecoveryPath;
                    entry.Document.MarkSaved();
                    entry.Document.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "편집",
                                Box = new Box(1, 1, 4, 4),
                            }
                        )
                    );
                    w.Changed();
                    Assert(
                        !entry.IsCapture
                            && entry.CaptureId == captured.Record.Id
                            && File.Exists(captured.RecoveryPath)
                            && f.Service.Library.Records.Any(x => x.Id == captured.Record.Id),
                        "첫 편집에서 캡처 원본이 사라짐"
                    );
                    entry.Document.Undo();
                    w.Changed();
                    Assert(
                        entry.Document.Dirty && File.Exists(captured.RecoveryPath),
                        "첫 편집 Undo가 저장 전 상태 또는 원본을 없앰"
                    );
                    Page saved = entry.Document.Page.Clone();
                    string path = Path.Combine(scratch, "capture-explicit-save.pickcanvas");
                    PageStore.SaveProject(saved, path);
                    w.CompleteSavedSnapshot(entry, entry.Document, saved, path, true, false);
                    Assert(
                        !entry.Document.Dirty
                            && entry.CaptureId == null
                            && !File.Exists(captured.RecoveryPath)
                            && f.Service.Library.Records.Length == 0,
                        "명시 저장 뒤 보관 정리 실패"
                    );
                }
                finally
                {
                    typeof(EditorWindow).GetField("capture", flags).SetValue(w, null);
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U15 지연 붙여넣기: 실제 대상과 비활성 새 탭 복구 예약", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "paste-recovery"), false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var dirty = (HashSet<Guid>)typeof(EditorWindow).GetField("recoveryDirty", flags).GetValue(w);
                try
                {
                    typeof(EditorWindow).GetField("recoveryReady", flags).SetValue(w, true);
                    foreach (bool create in new[] { false, true })
                    {
                        w.Activate(w.Entries[0]);
                        TabEntry a = w.Active;
                        w.PasteRaster(Image(4), true);
                        TabEntry b = w.Active;
                        w.Activate(a);
                        dirty.Clear();
                        Page before = b.Document.Page.Clone();
                        TaskCompletionSource<IAsyncDataTransfer> read = new TaskCompletionSource<IAsyncDataTransfer>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        Task<bool> paste = null;
                        dispatcher.Post(() => paste = w.PasteFromClipboardAsync(create, () => read.Task));
                        dispatcher.Until(() => paste != null);
                        w.Activate(b);
                        dirty.Clear();
                        int count = w.Entries.Count;
                        read.SetResult(new ClipboardFixture { Image = Image(5) });
                        dispatcher.Until(() => paste.IsCompleted);
                        Assert(paste.GetAwaiter().GetResult(), "붙여넣기 실패");
                        TabEntry target = create ? w.Entries.Last() : a;
                        Assert(
                            (!create || w.Entries.Count == count + 1)
                                && w.Active == b
                                && b.Document.Page.Same(before)
                                && dirty.Contains(target.Id)
                                && !dirty.Contains(b.Id),
                            "실제 대상 대신 활성 탭을 복구 예약함"
                        );
                    }
                }
                finally
                {
                    (
                        (Avalonia.Threading.DispatcherTimer)
                            typeof(EditorWindow).GetField("recoveryTimer", flags).GetValue(w)
                    ).Stop();
                    w.DisposeClipboardState();
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U16 복구 쓰기 실패: ID 유지·제한된 재시도·회복", () =>
            {
                string profile = Path.Combine(scratch, "recovery-retry");
                EditorWindow w = new EditorWindow(profile, false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                using SessionRecovery recovery = new SessionRecovery(profile);
                var dirty = (HashSet<Guid>)typeof(EditorWindow).GetField("recoveryDirty", flags).GetValue(w);
                var timer = (Avalonia.Threading.DispatcherTimer)
                    typeof(EditorWindow).GetField("recoveryTimer", flags).GetValue(w);
                var write = typeof(EditorWindow).GetMethod("WriteSessionRecovery", flags);
                try
                {
                    typeof(EditorWindow).GetField("sessionRecovery", flags).SetValue(w, recovery);
                    typeof(EditorWindow).GetField("recoveryReady", flags).SetValue(w, true);
                    TabEntry entry = w.Active;
                    entry.Document.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "복구",
                                Box = new Box(1, 1, 4, 4),
                            }
                        )
                    );
                    dirty.Add(entry.Id);
                    using (
                        FileStream blocker = new FileStream(
                            Path.Combine(recovery.Root, "write.lock"),
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None
                        )
                    )
                    {
                        Task attempt = null;
                        dispatcher.Post(() => attempt = (Task)write.Invoke(w, null));
                        dispatcher.Until(() => attempt != null && attempt.IsCompleted);
                        attempt.GetAwaiter().GetResult();
                        Assert(
                            dirty.Contains(entry.Id)
                                && timer.IsEnabled
                                && timer.Interval >= TimeSpan.FromMilliseconds(900),
                            "실패한 ID 또는 지연 재시도 누락"
                        );
                    }
                    timer.Stop();
                    Task retry = null;
                    dispatcher.Post(() => retry = (Task)write.Invoke(w, null));
                    dispatcher.Until(() => retry != null && retry.IsCompleted);
                    retry.GetAwaiter().GetResult();
                    Assert(
                        !dirty.Contains(entry.Id) && File.Exists(recovery.PathFor(entry.Id)) && entry.Warning == null,
                        "추가 편집 없이 복구 재시도 실패"
                    );
                    entry.Document.Change(p => p.Elements[0].Text = "계속 실패");
                    w.Changed();
                    timer.Stop();
                    using (
                        FileStream blocker = new FileStream(
                            Path.Combine(recovery.Root, "write.lock"),
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None
                        )
                    )
                    {
                        TimeSpan previous = TimeSpan.Zero;
                        for (int i = 0; i < 5; i++)
                        {
                            Task attempt = null;
                            dispatcher.Post(() => attempt = (Task)write.Invoke(w, null));
                            dispatcher.Until(() => attempt != null && attempt.IsCompleted);
                            attempt.GetAwaiter().GetResult();
                            Assert(
                                dirty.Contains(entry.Id) && (!timer.IsEnabled || timer.Interval >= previous),
                                "실패 ID 소실 또는 대기시간 감소"
                            );
                            if (!timer.IsEnabled)
                                break;
                            previous = timer.Interval;
                            timer.Stop();
                        }
                        Assert(!timer.IsEnabled, "계속 실패할 때 재시도가 제한되지 않음");
                        entry.Document.Change(p => p.Elements[0].Text = "새 편집");
                        w.Changed();
                        Assert(
                            timer.IsEnabled && timer.Interval == TimeSpan.FromMilliseconds(900),
                            "새 편집에서 재시도 예산을 초기화하지 않음"
                        );
                        timer.Stop();
                        Task renewed = null;
                        dispatcher.Post(() => renewed = (Task)write.Invoke(w, null));
                        dispatcher.Until(() => renewed != null && renewed.IsCompleted);
                        renewed.GetAwaiter().GetResult();
                        Assert(
                            dirty.Contains(entry.Id)
                                && timer.IsEnabled
                                && timer.Interval == TimeSpan.FromMilliseconds(1800),
                            "새 편집의 첫 실패가 이전 예산을 사용함"
                        );
                    }
                }
                finally
                {
                    timer.Stop();
                    typeof(EditorWindow).GetField("sessionRecovery", flags).SetValue(w, null);
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U16 실제 타이머: 일시 실패 뒤 추가 편집 없이 자동 복구", () =>
            {
                string profile = Path.Combine(scratch, "recovery-timer");
                EditorWindow w = new EditorWindow(profile, false);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var initialize = typeof(EditorWindow).GetMethod("InitializeSessionRecovery", flags);
                void Until(Func<bool> done)
                {
                    using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    Task poll = Task.Run(async () =>
                    {
                        try
                        {
                            while (!timeout.IsCancellationRequested)
                            {
                                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                {
                                    if (!timeout.IsCancellationRequested && done())
                                        timeout.Cancel();
                                });
                                await Task.Delay(20, timeout.Token);
                            }
                        }
                        catch (OperationCanceledException) { }
                    });
                    Avalonia.Threading.Dispatcher.UIThread.MainLoop(timeout.Token);
                    poll.GetAwaiter().GetResult();
                    if (!done())
                        throw new TimeoutException("복구 타이머 대기 초과");
                }
                try
                {
                    ((Task)initialize.Invoke(w, null)).GetAwaiter().GetResult();
                    SessionRecovery recovery = (SessionRecovery)
                        typeof(EditorWindow).GetField("sessionRecovery", flags).GetValue(w);
                    TabEntry entry = w.Active;
                    entry.Document.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "타이머",
                                Box = new Box(1, 1, 4, 4),
                            }
                        )
                    );
                    using (
                        FileStream blocker = new FileStream(
                            Path.Combine(recovery.Root, "write.lock"),
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None
                        )
                    )
                    {
                        w.Changed();
                        Until(() =>
                            entry.Warning?.StartsWith("편집 복구본 저장에 실패했습니다.", StringComparison.Ordinal)
                            == true
                        );
                    }
                    Until(() => File.Exists(recovery.PathFor(entry.Id)) && entry.Warning == null);
                    Assert(
                        PageStore.Load(recovery.PathFor(entry.Id)).Same(entry.Document.Page),
                        "자동 재시도 복구본 불일치"
                    );
                }
                finally
                {
                    typeof(EditorWindow).GetMethod("StopSessionRecovery", flags).Invoke(w, null);
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U10 편집 복사: 게시순서 cache·실패보존·drain·별도 lease 반납", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "editable-copy-lifetime"), false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                try
                {
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "text",
                            Text = "첫 복사",
                            Box = new Box(20, 30, 60, 40),
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    long baseline = Document.ExternalRetainedBytes;
                    Task first = null,
                        second = null;
                    TaskCompletionSource<bool> block = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    List<Guid> published = new List<Guid>();
                    int calls = 0;
                    Task Publish(Raster image, Guid? token, Action committed) =>
                        MacClipboard.SetImageAsync(
                            image,
                            () => true,
                            _ => new byte[] { 1 },
                            async _ =>
                            {
                                if (++calls == 1)
                                    await block.Task;
                                published.Add(token.Value);
                            },
                            committed
                        );
                    dispatcher.Post(() => first = w.CopyToClipboardAsync(Publish));
                    dispatcher.Until(() => calls == 1);
                    Assert(
                        w.EditableClipboardToken == null
                            && !first.IsCompleted
                            && Document.ExternalRetainedBytes > baseline,
                        "게시 전 cache교체 또는 snapshot 무예약"
                    );
                    doc.Change(p => p.Elements[0].Text = "두 번째");
                    dispatcher.Post(() => second = w.CopyToClipboardAsync(Publish));
                    dispatcher.Until(() => second != null);
                    Assert(
                        !second.IsCompleted && !w.DrainClipboardCopies().IsCompleted,
                        "대기 복사/종료 drain 조기완료"
                    );
                    block.SetResult(true);
                    dispatcher.Until(() => first.IsCompleted && second.IsCompleted);
                    first.GetAwaiter().GetResult();
                    second.GetAwaiter().GetResult();
                    Assert(
                        published.Count == 2
                            && w.EditableClipboardToken == published[1]
                            && w.DrainClipboardCopies().IsCompletedSuccessfully,
                        "최종 cache가 실제 게시순서와 다름"
                    );
                    Guid? retained = w.EditableClipboardToken;
                    long held = Document.ExternalRetainedBytes;
                    Page unchanged = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    Task failed = w.CopyToClipboardAsync(
                        (_, __, ___) => Task.FromException(new IOException("fixture 게시 실패"))
                    );
                    Reject(() => failed.GetAwaiter().GetResult());
                    Assert(
                        w.EditableClipboardToken == retained
                            && Document.ExternalRetainedBytes == held
                            && doc.Page.Same(unchanged)
                            && doc.UndoCount == undo,
                        "게시 실패가 이전 cache/모델/lease 변경"
                    );
                    while (doc.DropOldestHistory()) { }
                    unchanged = doc.Page.Clone();
                    undo = doc.UndoCount;
                    long pressure = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes);
                    bool invoked = false;
                    try
                    {
                        Task denied = w.CopyToClipboardAsync(
                            (_, __, ___) =>
                            {
                                invoked = true;
                                return Task.CompletedTask;
                            }
                        );
                        Reject(() => denied.GetAwaiter().GetResult());
                        Assert(
                            !invoked
                                && w.EditableClipboardToken == retained
                                && doc.Page.Same(unchanged)
                                && doc.UndoCount == undo,
                            "메모리 거절 후 게시/모델/이력 변경"
                        );
                    }
                    finally
                    {
                        w.ReleaseBytes(pressure);
                    }
                    w.DisposeClipboardState();
                    Assert(Document.ExternalRetainedBytes == baseline, "최종 cache lease 미반납");
                }
                finally
                {
                    w.DisposeClipboardState();
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U12 2000² 복사 입장: 회수가능Undo 정리 후 합성·원본/픽셀보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "copy-admission"), false);
                long pressure = 0;
                try
                {
                    w.PasteRaster(new Raster(2000, 2000), true);
                    Document doc = w.Active.Document;
                    for (int i = 0; i < 6; i++)
                    {
                        int x = i;
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(20 + x, 30, 60, 40) });
                            p.Selected = null;
                        });
                    }
                    int undo = doc.UndoCount;
                    Page before = doc.Page.Clone();
                    pressure = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 40L * 1024 * 1024);
                    Raster copied = null;
                    w.CopyToClipboardAsync(
                            (image, token, published) =>
                            {
                                Assert(!token.HasValue, "바탕복사에 편집토큰을 게시함");
                                copied = image;
                                published();
                                return Task.CompletedTask;
                            }
                        )
                        .GetAwaiter()
                        .GetResult();
                    Assert(
                        copied != null
                            && copied.W == 2000
                            && copied.H == 2000
                            && doc.UndoCount < undo
                            && doc.Page.Same(before),
                        "회수가능Undo 때문에2000²합성 실패 또는 원본변경"
                    );
                }
                finally
                {
                    if (pressure != 0)
                        w.ReleaseBytes(pressure);
                    w.DisposeClipboardState();
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("U10 붙여넣기: 토큰우선·unknown/재시작bitmap·세대변경·닫힘/잠금 거절", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "editable-paste-race"), false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                try
                {
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element { Kind = "rectangle", Box = new Box(20, 20, 40, 30) };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    w.CopyToClipboardAsync(
                            (_, token, published) =>
                            {
                                published();
                                return Task.CompletedTask;
                            }
                        )
                        .GetAwaiter()
                        .GetResult();
                    Guid token = w.EditableClipboardToken.Value;
                    ClipboardFixture exact = new ClipboardFixture { Token = token, ForbidBitmap = true };
                    Assert(
                        w.PasteFromClipboardAsync(false, () => Task.FromResult<IAsyncDataTransfer>(exact))
                            .GetAwaiter()
                            .GetResult()
                            && exact.BitmapReads == 0
                            && exact.Disposed,
                        "matchingGUID가 bitmap을 읽거나 transfer 미해제"
                    );
                    foreach (Guid? marker in new Guid?[] { null, Guid.NewGuid(), token })
                    {
                        if (marker == token)
                            w.ClearEditableClipboard();
                        ClipboardFixture external = new ClipboardFixture { Token = marker, Image = Image(23) };
                        int undo = doc.UndoCount;
                        Assert(
                            w.PasteFromClipboardAsync(false, () => Task.FromResult<IAsyncDataTransfer>(external))
                                .GetAwaiter()
                                .GetResult()
                                && external.BitmapReads == 1
                                && doc.Page.Elements.Last().Kind == "image"
                                && doc.Page.Elements.Last().Raster.Same(external.Image)
                                && doc.UndoCount == undo + 1,
                            "외부/unknown/재시작 fallback 호환 실패"
                        );
                    }
                    long sequence = 7;
                    ClipboardFixture changed = new ClipboardFixture
                    {
                        Image = Image(25),
                        BitmapReading = () => sequence++,
                    };
                    Page before = doc.Page.Clone();
                    int oldUndo = doc.UndoCount;
                    Reject(() =>
                        w.PasteFromClipboardAsync(
                                false,
                                () => Task.FromResult<IAsyncDataTransfer>(changed),
                                () => sequence
                            )
                            .GetAwaiter()
                            .GetResult()
                    );
                    Assert(
                        changed.Disposed && doc.Page.Same(before) && doc.UndoCount == oldUndo,
                        "클립보드 세대 변경 후 다른 이미지 삽입"
                    );
                    foreach (bool markerStage in new[] { true, false })
                    {
                        TaskCompletionSource<object> wait = new TaskCompletionSource<object>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        ClipboardFixture delayed = new ClipboardFixture { Image = Image(29) };
                        if (markerStage)
                            delayed.MarkerWait = wait;
                        else
                            delayed.BitmapWait = wait;
                        Task<bool> delayedPaste = null;
                        dispatcher.Post(() =>
                            delayedPaste = w.PasteFromClipboardAsync(
                                false,
                                () => Task.FromResult<IAsyncDataTransfer>(delayed),
                                () => sequence
                            )
                        );
                        dispatcher.Until(() => delayedPaste != null && !delayedPaste.IsCompleted);
                        sequence++;
                        wait.SetResult(markerStage ? null : delayed.Image.ToBitmapSource());
                        dispatcher.Until(() => delayedPaste.IsCompleted);
                        Reject(() => delayedPaste.GetAwaiter().GetResult());
                        Assert(
                            delayed.Disposed && doc.Page.Same(before) && doc.UndoCount == oldUndo,
                            "토큰/이미지 await 중 외부 복사 변경을 혼합함"
                        );
                    }
                    foreach (string reason in new[] { "closed", "closing", "locked" })
                    {
                        TaskCompletionSource<IAsyncDataTransfer> read = new TaskCompletionSource<IAsyncDataTransfer>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        Task<bool> paste = null;
                        dispatcher.Post(() => paste = w.PasteFromClipboardAsync(false, () => read.Task));
                        dispatcher.Until(() => paste != null);
                        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        if (reason == "locked")
                            doc.EditingLocked = true;
                        else
                            typeof(EditorWindow)
                                .GetField(reason == "closed" ? "windowClosed" : "closingFlow", flags)
                                .SetValue(w, true);
                        ClipboardFixture data = new ClipboardFixture { Image = Image(27) };
                        read.SetResult(data);
                        dispatcher.Until(() => paste.IsCompleted);
                        Assert(
                            !paste.GetAwaiter().GetResult()
                                && data.Disposed
                                && doc.Page.Same(before)
                                && doc.UndoCount == oldUndo,
                            "await 뒤 닫힘/잠금 삽입: " + reason
                        );
                        if (reason == "locked")
                            doc.EditingLocked = false;
                        else
                            typeof(EditorWindow)
                                .GetField(reason == "closed" ? "windowClosed" : "closingFlow", flags)
                                .SetValue(w, false);
                    }
                }
                finally
                {
                    w.DisposeClipboardState();
                    w.Canvas.ClearCache();
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("빌드 채널: 고정 metadata·기본 프로필·단일 실행 mutex 분리", () =>
            {
#if PICKCANVAS_DEVELOPMENT
                bool development = true;
#else
                bool development = false;
#endif
                string channel = development ? "development" : "production";
                Assert(
                    BuildIdentity.Development == development && BuildIdentity.Channel == channel,
                    "빌드 채널 상수 불일치"
                );
                var metadata = System
                    .Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(
                        typeof(Program).Assembly
                    )
                    .Where(x => x.Key == "PickCanvas.Channel")
                    .ToArray();
                Assert(metadata.Length == 1 && metadata[0].Value == channel, "채널 AssemblyMetadata 누락/중복/불일치");
                string productionProfile = OperatingSystem.IsMacOS()
                    ? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "Library",
                        "Application Support",
                        "local.personal.PickCanvas.REA"
                    )
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PickCanvas",
                        "Windows"
                    );
                string developmentProfile = OperatingSystem.IsMacOS()
                    ? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "Library",
                        "Application Support",
                        "local.personal.PickCanvas.Development"
                    )
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PickCanvas",
                        "Development"
                    );
                Assert(
                    BuildIdentity.DefaultProfile() == (development ? developmentProfile : productionProfile),
                    "채널 기본 프로필 불일치"
                );
                Assert(EditorWindow.DefaultProfile() == BuildIdentity.DefaultProfile(), "편집기 기본 프로필 채널 누락");
                string productionMutex = OperatingSystem.IsWindows()
                    ? @"Local\PickCanvas.Windows.Main"
                    : @"Global\PickCanvas.CrossPlatform.Main";
                string developmentMutex = OperatingSystem.IsWindows()
                    ? @"Local\PickCanvas.Windows.Development.Main"
                    : @"Global\PickCanvas.CrossPlatform.Development.Main";
                Assert(
                    BuildIdentity.MainMutexName == (development ? developmentMutex : productionMutex),
                    "채널 단일 실행 mutex 불일치"
                );
                Assert(
                    productionProfile != developmentProfile && productionMutex != developmentMutex,
                    "실사용·개발 경로/mutex 충돌"
                );
                EditorWindow window = new EditorWindow(Path.Combine(scratch, "channel-constructor"), true);
                try
                {
                    Assert(window.PlatformEnabled == !development, "개발 채널의 OS 통합 기본 차단 누락");
                    Assert(window.Title.Contains("PickCanvas Dev") == development, "개발 창 제목 식별 불일치");
                }
                finally
                {
                    window.DisposeClipboardState();
                    window.Canvas.ClearCache();
                    foreach (TabEntry entry in window.Entries)
                        entry.Document?.Release();
                    window.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("Mac 영역 좌표: 반 포인트·음수 원점·문화권 독립·작은 영역 취소", () =>
            {
                var culture = System.Globalization.CultureInfo.CurrentCulture;
                try
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(
                        "fr-FR"
                    );
                    using JsonDocument rect = JsonDocument.Parse("{\"x\":-1400.5,\"y\":20.5,\"w\":120.5,\"h\":80.5}");
                    Assert(
                        MacCaptureBackend.FormatRegion(rect.RootElement) == "-1400.5,20.5,120.5,80.5",
                        "좌표 반올림 또는 소수점 문화권 손실"
                    );
                    using JsonDocument tiny = JsonDocument.Parse("{\"x\":0,\"y\":0,\"w\":0.5,\"h\":80}");
                    Assert(MacCaptureBackend.FormatRegion(tiny.RootElement) == null, "작은 선택을 캡처함");
                    using JsonDocument invalid = JsonDocument.Parse("{\"x\":1e309,\"y\":0,\"w\":10,\"h\":10}");
                    Reject(() => MacCaptureBackend.FormatRegion(invalid.RootElement));
                }
                finally
                {
                    System.Globalization.CultureInfo.CurrentCulture = culture;
                }
            });
            Check("연속10회 순차큐·PNG/index/픽셀/순서·요청옵션/foreground 고정", () =>
            {
                string library = Path.Combine(scratch, "ten"),
                    auto = Path.Combine(scratch, "ten-auto");
                Directory.CreateDirectory(auto);
                CaptureSettings initial = new CaptureSettings
                {
                    AutoCopy = true,
                    AutoSave = true,
                    AutoSaveDirectory = auto,
                };
                using Fixture f = new Fixture(library, initial);
                for (int i = 0; i < 10; i++)
                    Assert(f.Service.Request((CaptureKind)(i % 3)), "10회 요청 거절");
                f.Backend.Foreground = 999;
                initial.AutoCopy = false;
                initial.AutoSave = false;
                f.Service.UpdateSettings(new CaptureSettings { ActivateAfterCapture = true });
                f.Done(10);
                Assert(
                    f.Backend.MaxActive == 1
                        && f.Backend.Requests.All(x =>
                            x.Foreground == 101
                            && x.Settings.AutoCopy
                            && x.Settings.AutoSave
                            && !x.Settings.ActivateAfterCapture
                        ),
                    "큐/foreground/옵션 고정 실패"
                );
                Assert(
                    f.Completed.All(x => x.LibraryIndexed && !x.ActivateRequested && x.Warnings.Length == 0)
                        && Directory.GetFiles(library, "*.png").Length == 10
                        && Directory.GetFiles(auto, "*.png").Length == 10,
                    "연속 보관/독립 옵션 실패"
                );
                CaptureLibrary reload = new CaptureLibrary(library);
                Assert(
                    reload.Records.Length == 10 && f.Clipboard.Count == 10 && f.Clipboard.Image.Data[0] == 10,
                    "보관 재시작/최종 복사 실패"
                );
                for (int i = 0; i < 10; i++)
                    Assert(reload.LoadImage(reload.Records[i]).Same(Image(i + 1)), "PNG 행/채널/원본 순서 실패");
                Assert(NoTemps(scratch), "임시 파일 누수");
            });
            Check("32개 큐는 실행중1개 포함·33번째 거절·취소 정리", () =>
            {
                using Fixture f = new Fixture(Path.Combine(scratch, "queue"));
                f.Backend.Hold = true;
                for (int i = 0; i < 32; i++)
                    Assert(f.Service.Request(CaptureKind.Screen), "32개내 거절");
                Assert(
                    !f.Service.Request(CaptureKind.Screen) && f.Service.PendingCount == 32 && f.Failed.Count == 1,
                    "33번째 허용"
                );
                f.Dispatcher.Until(() => f.Backend.Active == 1);
                Assert(!f.Service.Request(CaptureKind.Window), "active를 큐한도에서 제외함");
                f.Service.CancelPending();
                f.Dispatcher.Until(() => f.Service.PendingCount == 0);
                Assert(
                    f.Failed.Count(x => x.Cancelled) == 1 && f.Backend.CancelCount > 0 && f.Backend.MaxActive == 1,
                    "취소 누락"
                );
            });
            Check("실패/사용자 취소 뒤 다음 요청 계속 처리", () =>
            {
                using Fixture f = new Fixture(Path.Combine(scratch, "recovery"));
                f.Backend.Error = true;
                f.Service.Request(CaptureKind.Window);
                f.Dispatcher.Until(() => f.Failed.Count == 1 && f.Service.PendingCount == 0);
                f.Backend.CancelNext = true;
                f.Service.Request(CaptureKind.Region);
                f.Dispatcher.Until(() => f.Failed.Count == 2 && f.Service.PendingCount == 0);
                f.Service.Request(CaptureKind.Screen);
                f.Done(1);
                Assert(
                    !f.Failed[0].Cancelled && f.Failed[1].Cancelled && f.Service.Library.Records.Length == 1,
                    "실패/취소 결과가 보관됨"
                );
            });
            Check("copy/save OFF와 activate 의사 독립·설정 반환 snapshot 격리", () =>
            {
                using Fixture f = new Fixture(
                    Path.Combine(scratch, "options"),
                    new CaptureSettings { ActivateAfterCapture = true }
                );
                CaptureSettings detached = f.Service.Settings;
                detached.AutoCopy = true;
                detached.AutoSave = true;
                f.Service.Request(CaptureKind.Screen);
                f.Done(1);
                var result = f.Completed[0];
                Assert(
                    f.Clipboard.Count == 0
                        && result.Record.SavedPath == null
                        && result.ActivateRequested
                        && result.LibraryIndexed,
                    "옵션 결합/Settings alias 발생"
                );
            });
            Check("자동저장/비동기 clipboard 부분실패에도 PNG/이미지 보존", () =>
            {
                using Fixture f = new Fixture(
                    Path.Combine(scratch, "partial"),
                    new CaptureSettings
                    {
                        AutoCopy = true,
                        AutoSave = true,
                        AutoSaveDirectory = Path.Combine(scratch, "missing"),
                    }
                );
                f.Clipboard.Throw = true;
                f.Service.Request(CaptureKind.Screen);
                f.Done(1);
                var result = f.Completed[0];
                Assert(
                    result.Image.Same(Image(1))
                        && result.LibraryIndexed
                        && result.Warnings.Length == 2
                        && File.Exists(result.RecoveryPath),
                    "동기 복사/자동저장 부분실패 원본 누락"
                );
                f.Clipboard.Throw = false;
                f.Clipboard.ThrowAsync = true;
                f.Service.Request(CaptureKind.Window);
                f.Done(2);
                result = f.Completed[1];
                Assert(
                    result.Image.Same(Image(2))
                        && result.LibraryIndexed
                        && result.Warnings.Length == 2
                        && File.Exists(result.RecoveryPath)
                        && f.Service.Library.Records.Length == 2,
                    "비동기 복사/자동저장 부분실패 원본 누락"
                );
            });
            WindowsCheck("index 교체 실패는 기존목록/PNG와 새 복구원본 보존", () =>
            {
                string directory = Path.Combine(scratch, "index-lock");
                CaptureLibrary library = new CaptureLibrary(directory);
                var first = library.Store(Image(1), CaptureKind.Screen, new CaptureSettings());
                byte[] before = File.ReadAllBytes(library.IndexPath);
                CaptureCompletedEventArgs second;
                using (
                    FileStream locked = new FileStream(
                        library.IndexPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read
                    )
                )
                    second = library.Store(Image(2), CaptureKind.Screen, new CaptureSettings());
                Assert(
                    first.LibraryIndexed
                        && !second.LibraryIndexed
                        && second.Warnings.Length == 1
                        && before.SequenceEqual(File.ReadAllBytes(library.IndexPath))
                        && library.Records.Length == 1
                        && Directory.GetFiles(directory, "*.png").Length == 2
                        && File.Exists(second.RecoveryPath)
                        && NoTemps(directory),
                    "index 실패가 원본/이전목록 파괴"
                );
            });
            WindowsCheck("이름 원자저장/재시작·외부 metadata 격리·교체실패 보존", () =>
            {
                string directory = Path.Combine(scratch, "rename");
                CaptureLibrary library = new CaptureLibrary(directory);
                var result = library.Store(Image(5), CaptureKind.Screen, new CaptureSettings());
                library.Rename(result.Record.Id, "새 이름");
                Assert(new CaptureLibrary(directory).Records.Single().Title == "새 이름", "rename 재시작 실패");
                CaptureRecord external = library.Records[0];
                external.Title = "외부 변경";
                result.Record.Id = "외부 변경";
                Assert(library.Records[0].Title == "새 이름" && library.Records[0].Id != "외부 변경", "metadata alias");
                byte[] before = File.ReadAllBytes(library.IndexPath);
                using (
                    FileStream locked = new FileStream(
                        library.IndexPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read
                    )
                )
                    Reject(() => library.Rename(library.Records[0].Id, "실패 이름"));
                Assert(
                    library.Records[0].Title == "새 이름" && before.SequenceEqual(File.ReadAllBytes(library.IndexPath)),
                    "실패한 rename 반영됨"
                );
            });
            Check("창선택/명시 native ID 요청은 동일 순차큐·취소 원본불변", () =>
            {
                using Fixture f = new Fixture(Path.Combine(scratch, "window"));
                Assert(f.Service.RequestWindowPick() && f.Service.RequestWindow(456), "창 요청 거절");
                f.Done(2);
                Assert(
                    f.Backend.Requests[0].PickWindow
                        && f.Backend.Requests[0].Kind == CaptureKind.Window
                        && f.Backend.Requests[1].Foreground == 456,
                    "고정 창 ID 전달 실패"
                );
                f.Backend.CancelNext = true;
                f.Service.RequestWindowPick();
                f.Dispatcher.Until(() => f.Failed.Any(x => x.Cancelled) && f.Service.PendingCount == 0);
                Assert(f.Service.Library.Records.Length == 2, "취소된 창선택 보관됨");
            });
            WindowsCheck("보관 일괄제거 index 실패는 목록/PNG 전부 보존", () =>
            {
                CaptureLibrary library = new CaptureLibrary(Path.Combine(scratch, "remove-index"));
                var a = library.Store(Image(1), CaptureKind.Screen, new CaptureSettings()).Record;
                var b = library.Store(Image(2), CaptureKind.Screen, new CaptureSettings()).Record;
                byte[] before = File.ReadAllBytes(library.IndexPath);
                using (
                    FileStream locked = new FileStream(
                        library.IndexPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read
                    )
                )
                    Reject(() => library.RemoveMany(new[] { a.Id, b.Id }));
                Assert(
                    library.Records.Length == 2
                        && new CaptureLibrary(library.DirectoryPath).Records.Length == 2
                        && before.SequenceEqual(File.ReadAllBytes(library.IndexPath))
                        && File.Exists(a.ImagePath)
                        && File.Exists(b.ImagePath),
                    "index 실패가 일부 제거함"
                );
            });
            WindowsCheck("보관 PNG 삭제실패는 논리제거/원본/독립저장 구분", () =>
            {
                string auto = Path.Combine(scratch, "remove-auto");
                Directory.CreateDirectory(auto);
                CaptureLibrary library = new CaptureLibrary(Path.Combine(scratch, "remove-png"));
                var a = library
                    .Store(
                        Image(3),
                        CaptureKind.Screen,
                        new CaptureSettings { AutoSave = true, AutoSaveDirectory = auto }
                    )
                    .Record;
                var b = library.Store(Image(4), CaptureKind.Screen, new CaptureSettings()).Record;
                string[] warnings;
                using (FileStream locked = new FileStream(a.ImagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    warnings = library.RemoveMany(new[] { a.Id, b.Id, a.Id.ToUpperInvariant() });
                Assert(
                    warnings.Length == 1
                        && library.Records.Length == 0
                        && new CaptureLibrary(library.DirectoryPath).Records.Length == 0
                        && File.Exists(a.ImagePath)
                        && !File.Exists(b.ImagePath)
                        && File.Exists(a.SavedPath),
                    "논리삭제/원본/별도저장 구분 실패"
                );
                Assert(
                    library.RemoveMany(new[] { a.Id, Guid.NewGuid().ToString("D") }).Length == 0
                        && File.Exists(a.ImagePath),
                    "목록밖 orphan 임의삭제"
                );
            });
            Check("삭제 ID 전체 선검증·UUID 대소문자·반복제거 안전", () =>
            {
                CaptureLibrary library = new CaptureLibrary(Path.Combine(scratch, "remove-id"));
                var record = library.Store(Image(5), CaptureKind.Screen, new CaptureSettings()).Record;
                Reject(() => library.RemoveMany(new[] { record.Id, "..\\outside" }));
                Assert(library.Records.Length == 1 && File.Exists(record.ImagePath), "잘못된 ID전 일부변경");
                Assert(
                    library.RemoveMany(new[] { record.Id.ToUpperInvariant() }).Length == 0
                        && library.Records.Length == 0
                        && !File.Exists(record.ImagePath)
                        && NoTemps(library.DirectoryPath),
                    "정상 UUID제거 실패"
                );
            });
            Check("손상 index/보관폴더 실패는 기존 index·새 PNG·독립저장 보존", () =>
            {
                string directory = Path.Combine(scratch, "corrupt");
                Directory.CreateDirectory(directory);
                string index = Path.Combine(directory, "index.json");
                File.WriteAllText(index, "invalid-index");
                var corrupt = new CaptureLibrary(directory).Store(Image(3), CaptureKind.Screen, new CaptureSettings());
                Assert(
                    !corrupt.LibraryIndexed
                        && File.Exists(corrupt.RecoveryPath)
                        && File.ReadAllText(index) == "invalid-index",
                    "손상 index 덮어씀"
                );
                string blocked = Path.Combine(scratch, "not-directory");
                File.WriteAllText(blocked, "fixture");
                string auto = Path.Combine(scratch, "partial-auto");
                Directory.CreateDirectory(auto);
                var result = new CaptureLibrary(blocked).Store(
                    Image(4),
                    CaptureKind.Screen,
                    new CaptureSettings { AutoSave = true, AutoSaveDirectory = auto }
                );
                Assert(
                    !result.LibraryIndexed
                        && result.Image.Same(Image(4))
                        && result.Warnings.Length == 1
                        && File.Exists(result.RecoveryPath),
                    "보관실패가 독립저장을 파괴함"
                );
            });
            Check("서비스 키등록 실패/재등록/해제실패중 중복거절·Dispose", () =>
            {
                Fixture f = new Fixture(Path.Combine(scratch, "hotkeys"));
                try
                {
                    f.Hotkeys.FailAt = 2;
                    Assert(
                        f.Service.RegisterHotkeys().Length > 0 && f.Hotkeys.Registered.Count == 0,
                        "가짜 atomic registrar 실패전달 누락"
                    );
                    f.Hotkeys.FailAt = 0;
                    Assert(
                        f.Service.RegisterHotkeys().Length == 0 && f.Hotkeys.Registered.Count == 3,
                        "3키 재등록 실패"
                    );
                    f.Hotkeys.FailUnregister = true;
                    int attempts = f.Hotkeys.Attempts;
                    Assert(
                        f.Service.RegisterHotkeys().Length > 0 && f.Hotkeys.Attempts == attempts,
                        "해제실패 뒤 중복등록"
                    );
                    f.Hotkeys.FailUnregister = false;
                }
                finally
                {
                    f.Dispose();
                }
                Assert(
                    f.Hotkeys.Disposed && f.Hotkeys.Registered.Count == 0 && f.Backend.Disposed,
                    "Dispose 해제 실패"
                );
            });
            Check("중복/지원밖 키는 registrar 전에 거절·사용안함은 등록0", () =>
            {
                CaptureSettings settings = new CaptureSettings();
                settings.WindowHotkey = settings.ScreenHotkey.Snapshot();
                using Fixture f = new Fixture(Path.Combine(scratch, "invalid-hotkey"), settings);
                Assert(f.Service.RegisterHotkeys().Length > 0 && f.Hotkeys.Attempts == 0, "중복키 등록됨");
                settings.WindowHotkey = new CaptureHotkey(0, 0);
                f.Service.UpdateSettings(settings);
                Assert(f.Service.RegisterHotkeys().Length > 0 && f.Hotkeys.Attempts == 0, "지원밖키 등록됨");
                settings.ScreenHotkey.Enabled = false;
                settings.WindowHotkey.Enabled = false;
                settings.RegionHotkey.Enabled = false;
                f.Service.UpdateSettings(settings);
                Assert(f.Service.RegisterHotkeys().Length == 0 && f.Hotkeys.Attempts == 0, "사용안함 키 등록됨");
            });
            Check("키 문자열 Windows/Mac 표기·잘못된 조합·시스템예약 조합", () =>
            {
                Assert(
                    CaptureHotkey.TryParse("Ctrl+Alt+F7", out var key)
                        && key.Modifiers == 3
                        && key.VirtualKey == 0x76
                        && key.ToString(PlatformKind.Windows) == "Ctrl+Alt+F7",
                    "키 문자열 왕복 실패"
                );
                Assert(
                    CaptureHotkey.TryParse("Command+Option+Shift+6", out key)
                        && key.ToString(PlatformKind.MacOS) == "Option+Shift+Command+6",
                    "Mac 표기 실패"
                );
                Assert(
                    CaptureHotkey.TryParse("사용 안 함", out key)
                        && !key.Enabled
                        && !CaptureHotkey.TryParse("F7", out key)
                        && !CaptureHotkey.TryParse("Ctrl+A+B", out key)
                        && !CaptureHotkey.TryParse("Ctrl+LeftShift", out key),
                    "잘못된 키 허용"
                );
                CaptureSettings settings = new CaptureSettings
                {
                    ScreenHotkey = new CaptureHotkey(HotkeyModifiers.Meta | HotkeyModifiers.Shift, 0x33),
                };
                Assert(settings.ValidateHotkeys(PlatformKind.MacOS).Length > 0, "Mac 시스템예약키 허용");
            });
            Check("공유 FromDrag 역방향·음수 가상원점·화면밖/빈 경계", () =>
            {
                ScreenRect bounds = new ScreenRect(-1920, -300, 4480, 1740);
                ScreenRect result = ScreenRect.FromDrag(bounds, 5000, 2000, -2000, -500);
                Assert(
                    result.X == -1920 && result.Y == -300 && result.Width == 4480 && result.Height == 1740,
                    "음수 가상원점/클램프 실패"
                );
                result = ScreenRect.FromDrag(bounds, 300, 200, -1800, -100);
                Assert(
                    result.X == -1800 && result.Y == -100 && result.Width == 2100 && result.Height == 300,
                    "실제 역방향 정규화 실패"
                );
                Assert(
                    ScreenRect.FromDrag(bounds, 5, 5, 5, 40).Width == 0
                        && ScreenRect.FromDrag(bounds, 6000, 2000, 7000, 3000).Width == 0,
                    "빈영역/화면밖 영역 허용"
                );
            });
            Check("픽셀/메모리 상한·해제후 새 요청 거절", () =>
            {
                Reject(() => CaptureLibrary.ValidateDimensions(12001, 1));
                Reject(() => CaptureLibrary.ValidateDimensions(12000, 12000));
                Fixture f = new Fixture(Path.Combine(scratch, "disposed"));
                f.Dispose();
                Assert(!f.Service.Request(CaptureKind.Screen) && f.Service.PendingCount == 0, "Dispose후 요청 허용");
            });
            Check("종료 dispatcher 뒤 최초/중복 backend callback 무시·pending0", () =>
            {
                Fixture f = new Fixture(Path.Combine(scratch, "shutdown"));
                f.Backend.Hold = true;
                f.Backend.SuppressCancelCallback = true;
                f.Service.Request(CaptureKind.Screen);
                f.Dispatcher.Until(() => f.Backend.Active == 1);
                var callback = f.Backend.LastCallback;
                f.Service.Dispose();
                f.Dispatcher.Shutdown = true;
                callback(Image(9), null, false);
                callback(Image(10), null, false);
                Assert(
                    f.Completed.Count == 0
                        && f.Failed.Count == 0
                        && f.Service.PendingCount == 0
                        && !f.Service.Request(CaptureKind.Screen),
                    "종료 callback/상태 누출"
                );
            });
            Check("설정 저장/재시작·snapshot 키격리·손상원본 보존", () =>
            {
                string profile = Path.Combine(scratch, "settings");
                CaptureSettings settings = new CaptureSettings
                {
                    AutoCopy = true,
                    AutoSave = true,
                    ActivateAfterCapture = false,
                    AutoSaveDirectory = Path.Combine(scratch, "settings-auto"),
                };
                CaptureSettingsStore.Save(profile, settings);
                CaptureSettings loaded = CaptureSettingsStore.Load(profile);
                Assert(
                    loaded.AutoCopy
                        && loaded.AutoSave
                        && !loaded.ActivateAfterCapture
                        && loaded.AutoSaveDirectory == settings.AutoSaveDirectory
                        && loaded.ScreenHotkey.VirtualKey == settings.ScreenHotkey.VirtualKey,
                    "설정 왕복 실패"
                );
                CaptureSettings clone = settings.Snapshot();
                clone.ScreenHotkey.VirtualKey = 0;
                Assert(settings.ScreenHotkey.VirtualKey != 0, "키 snapshot alias");
                string path = Path.Combine(profile, CaptureSettingsStore.FileName);
                File.WriteAllText(path, "corrupt-settings");
                Reject(() => CaptureSettingsStore.Load(profile));
                Assert(File.ReadAllText(path) == "corrupt-settings", "손상 설정 덮어씀");
            });
            Check("비동기 자동복사 대기중 큐활성/완료 순서 고정", () =>
            {
                using Fixture f = new Fixture(
                    Path.Combine(scratch, "async-copy"),
                    new CaptureSettings { AutoCopy = true }
                );
                f.Clipboard.Block = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                f.Service.Request(CaptureKind.Screen);
                f.Dispatcher.Until(() => f.Clipboard.Calls == 1);
                Assert(f.Service.PendingCount == 1 && f.Completed.Count == 0, "clipboard await중 active 조기해제");
                f.Service.Request(CaptureKind.Window);
                f.Dispatcher.Flush();
                Assert(
                    f.Backend.Requests.Count == 1 && f.Service.PendingCount == 2,
                    "clipboard완료전 다음 backend 시작"
                );
                f.Clipboard.Block.SetResult(true);
                f.Done(2);
                Assert(
                    f.Clipboard.Count == 2
                        && f.Completed[0].Image.Data[0] == 1
                        && f.Completed[1].Image.Data[0] == 2
                        && f.Clipboard.Image.Data[0] == 2,
                    "복사/완료 순서 변경"
                );
            });
            Check("중복 backend callback은 보관/복사/완료 한번만", () =>
            {
                using Fixture f = new Fixture(
                    Path.Combine(scratch, "duplicate-callback"),
                    new CaptureSettings { AutoCopy = true }
                );
                f.Backend.Hold = true;
                f.Service.Request(CaptureKind.Screen);
                f.Dispatcher.Until(() => f.Backend.Active == 1);
                var callback = f.Backend.LastCallback;
                callback(Image(7), null, false);
                callback(Image(8), null, false);
                f.Done(1);
                Assert(
                    f.Completed[0].Image.Data[0] == 7
                        && f.Service.Library.Records.Length == 1
                        && f.Clipboard.Count == 1,
                    "중복 callback이 내용/보관 변경"
                );
            });
            Check("다른 스레드 서비스 변경 거절·지원불가와 취소 분리", () =>
            {
                using Fixture f = new Fixture(Path.Combine(scratch, "thread-and-support"));
                Exception failure = null;
                Thread thread = new Thread(() =>
                {
                    try
                    {
                        f.Service.Request(CaptureKind.Screen);
                    }
                    catch (Exception e)
                    {
                        failure = e;
                    }
                });
                thread.Start();
                thread.Join();
                Assert(failure is InvalidOperationException && f.Service.PendingCount == 0, "다른스레드 요청 허용");
                f.Backend.Capabilities.RegionSupported = false;
                f.Backend.Capabilities.UnsupportedReason = "fixture unsupported";
                Assert(
                    !f.Service.Request(CaptureKind.Region)
                        && f.Failed.Single().Unsupported
                        && !f.Failed[0].Cancelled
                        && f.Backend.Requests.Count == 0,
                    "미지원/취소 상태 혼동"
                );
            });
            Check("실제 WindowsHotkeyTable 등록중 실패 rollback·해제실패 상태 보존", () =>
            {
                FakeWindowsApi api = new FakeWindowsApi { FailAt = 2 };
                WindowsHotkeyTable table = new WindowsHotkeyTable(api);
                CaptureSettings settings = new CaptureSettings();
                var keys = new[]
                {
                    new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Screen, settings.ScreenHotkey),
                    new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Window, settings.WindowHotkey),
                    new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Region, settings.RegionHotkey),
                };
                Assert(
                    table.RegisterAll(keys).Length > 0
                        && table.Count == 0
                        && api.Registered.Count == 0
                        && api.Attempts == 2,
                    "실제 등록 로직의 부분실패 rollback 실패"
                );
                api.FailAt = 0;
                Assert(
                    table.RegisterAll(keys).Length == 0 && table.Count == 3 && api.Registered.Count == 3,
                    "실제 등록 로직 재등록 실패"
                );
                api.FailUnregister = true;
                Assert(table.UnregisterAll().Length == 3 && table.Count == 3, "해제실패 상태 숨김");
                api.FailUnregister = false;
                Assert(
                    table.UnregisterAll().Length == 0 && table.Count == 0 && api.Registered.Count == 0,
                    "해제 재시도 실패"
                );
            });
            Check("실제 WindowsHotkeyTable 64비트/범위밖/미등록 ID 무시", () =>
            {
                FakeWindowsApi api = new FakeWindowsApi();
                WindowsHotkeyTable table = new WindowsHotkeyTable(api);
                CaptureSettings settings = new CaptureSettings();
                Assert(
                    table
                        .RegisterAll(
                            new[]
                            {
                                new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Screen, settings.ScreenHotkey),
                            }
                        )
                        .Length == 0,
                    "ID fixture 등록 실패"
                );
                foreach (
                    long value in new[]
                    {
                        -1L,
                        0L,
                        (long)WindowsHotkeyTable.IdBase - 1,
                        WindowsHotkeyTable.IdBase + 1L,
                        WindowsHotkeyTable.IdBase + 3L,
                        0x10000006B10L,
                        long.MaxValue,
                    }
                )
                    Assert(!table.TryResolve(value, out _), "범위밖/미등록 ID 수용: " + value);
                Assert(
                    table.TryResolve(WindowsHotkeyTable.IdBase, out var kind) && kind == CaptureKind.Screen,
                    "등록된 ID 무시"
                );
                table.UnregisterAll();
                Assert(!table.TryResolve(WindowsHotkeyTable.IdBase, out _), "해제한 ID 수용");
            });
            Check("늦은 첫 비동기 복사가 다음 복사 뒤 최신값을 덮지 않음", () =>
            {
                using Fixture f = new Fixture(
                    Path.Combine(scratch, "late-copy"),
                    new CaptureSettings { AutoCopy = true }
                );
                f.Clipboard.FirstDelayMs = 5600;
                f.Service.Request(CaptureKind.Screen);
                f.Service.Request(CaptureKind.Window);
                f.Dispatcher.Until(() =>
                    f.Clipboard.Count == 2 && f.Completed.Count == 2 && f.Service.PendingCount == 0
                );
                Assert(
                    f.Clipboard.Image.Data[0] == 2
                        && f.Completed[0].Image.Data[0] == 1
                        && f.Completed[1].Image.Data[0] == 2,
                    "시간초과 뒤 살아있는 이전 복사가 최신 결과를 덮음"
                );
            });
            Check("비표시 편집기 예산압력: raw 원본 retain·키차단·해제후 dirty 복구", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "recovery-profile"), false);
                using Fixture f = new Fixture(Path.Combine(scratch, "recovery-service"));
                long pressure = 0;
                try
                {
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    typeof(EditorWindow).GetField("capture", flags).SetValue(w, f.Service);
                    Assert(
                        f.Service.RegisterHotkeys().Length == 0 && f.Hotkeys.Registered.Count == 3,
                        "복구 fixture 가짜키 등록 실패"
                    );
                    Action<CaptureKind> staleKey = f.Hotkeys.Pressed;
                    Raster raw = Image(19);
                    Guid id = Guid.NewGuid();
                    CaptureCompletedEventArgs result = new CaptureCompletedEventArgs
                    {
                        Image = raw,
                        Record = new CaptureRecord
                        {
                            Id = id.ToString("D"),
                            Title = "메모리 원본 fixture",
                            Width = raw.W,
                            Height = raw.H,
                        },
                        Warnings = Array.Empty<string>(),
                        Kind = CaptureKind.Screen,
                        LibraryIndexed = false,
                    };
                    pressure = w.HoldBytes(
                        ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - raw.Data.LongLength
                    );
                    typeof(EditorWindow)
                        .GetMethod("CaptureCompleted", flags)
                        .Invoke(w, new object[] { f.Service, result });
                    TabEntry pending = w.Entries.Single(x => x.Id == id);
                    Assert(
                        pending.Document == null
                            && pending.PendingRaster != null
                            && pending.PendingRaster.Same(raw)
                            && pending.PendingLeaseBytes == raw.Data.LongLength
                            && (bool)typeof(EditorWindow).GetField("captureRecoveryBlocked", flags).GetValue(w),
                        "예산압력에서 raw 원본/예약/복구차단 누락"
                    );
                    staleKey(CaptureKind.Screen);
                    f.Dispatcher.Flush();
                    Assert(
                        f.Hotkeys.Registered.Count == 0 && f.Backend.Requests.Count == 0 && f.Service.PendingCount == 0,
                        "가짜키 해제후 늦은 키 callback이 새 캡처 시작"
                    );
                    w.ReleaseBytes(pressure);
                    pressure = 0;
                    w.Activate(pending);
                    Assert(
                        w.Active == pending
                            && pending.Document != null
                            && pending.Document.Dirty
                            && pending.Document.Page.Base.Same(raw)
                            && pending.PendingRaster == null
                            && pending.PendingLeaseBytes == 0
                            && Document.ExternalRetainedBytes == 0
                            && !(bool)typeof(EditorWindow).GetField("captureRecoveryBlocked", flags).GetValue(w),
                        "압력 해제후 원본/dirty/예약 복원 실패"
                    );
                    // 두 번째 경계는 Document 생성뿐 아니라 raw 자체 예약도 한도에서 거절된다.
                    Raster second = Image(23);
                    Guid secondId = Guid.NewGuid();
                    result = new CaptureCompletedEventArgs
                    {
                        Image = second,
                        Record = new CaptureRecord
                        {
                            Id = secondId.ToString("D"),
                            Title = "raw 예약 실패 fixture",
                            Width = second.W,
                            Height = second.H,
                        },
                        Warnings = Array.Empty<string>(),
                        Kind = CaptureKind.Screen,
                    };
                    pressure = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes);
                    typeof(EditorWindow)
                        .GetMethod("CaptureCompleted", flags)
                        .Invoke(w, new object[] { f.Service, result });
                    pending = w.Entries.Single(x => x.Id == secondId);
                    Assert(
                        pending.PendingRaster != null
                            && pending.PendingRaster.Same(second)
                            && pending.PendingLeaseBytes == 0
                            && (bool)typeof(EditorWindow).GetField("captureRecoveryBlocked", flags).GetValue(w),
                        "raw 예약 예외가 원본보존/복구차단 경로를 우회함"
                    );
                    w.ReleaseBytes(pressure);
                    pressure = 0;
                    w.Activate(pending);
                    Assert(
                        pending.Document.Dirty
                            && pending.Document.Page.Base.Same(second)
                            && pending.PendingRaster == null
                            && Document.ExternalRetainedBytes == 0,
                        "raw 예약 실패후 원본 복구 실패"
                    );
                }
                finally
                {
                    if (pressure > 0)
                        w.ReleaseBytes(pressure);
                    foreach (TabEntry entry in w.Entries)
                    {
                        if (entry.PendingLeaseBytes > 0)
                            w.ReleaseBytes(entry.PendingLeaseBytes);
                        entry.PendingRaster = null;
                        entry.Document?.Release();
                    }
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("생산 bitmap 전달 helper: Set 후 Flush 완료까지 수명 유지·완료후 dispose", () =>
            {
                using MemoryBitmapTransfer board = new MemoryBitmapTransfer();
                ManualDispatcher dispatcher = new ManualDispatcher();
                Task persisted = null;
                Raster source = Image(31);
                dispatcher.Post(() =>
                    persisted = EditorWindow.PersistClipboardBitmap(source, board.SetBitmapAsync, board.FlushAsync)
                );
                dispatcher.Until(() => board.Flushes == 1);
                Assert(
                    board.Sets == 1 && persisted != null && !persisted.IsCompleted,
                    "Set/Flush 순서 또는 Flush await 누락"
                );
                board.FlushBlock.SetResult(true);
                dispatcher.Until(() => persisted.IsCompleted);
                persisted.GetAwaiter().GetResult();
                Assert(
                    board.Flushes == 1 && board.Flushed != null && board.Flushed.Same(source),
                    "Flush 전에 bitmap dispose 또는 RGBA 변경"
                );
                bool disposed = false;
                try
                {
                    Raster.FromBitmapSource(board.Bitmap);
                }
                catch (ObjectDisposedException)
                {
                    disposed = true;
                }
                Assert(disposed, "Flush 완료뒤 bitmap 미해제");
            });
            Check("S03 생산 복사 수명: drain·예약·실패·취소 뒤 해제", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "copy-lifetime"), false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                try
                {
                    long baseline = Document.ExternalRetainedBytes;
                    Raster source = Image(61);
                    source.Extra["future"] = new string('x', 128 * 1024);
                    Task copy = null,
                        drain = null;
                    TaskCompletionSource<bool> block = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    dispatcher.Post(() => copy = w.TrackClipboardCopy(source, () => block.Task));
                    dispatcher.Until(() => copy != null);
                    dispatcher.Post(() =>
                    {
                        object[] args = { Task.CompletedTask };
                        typeof(EditorWindow)
                            .GetMethod(
                                "PrepareCaptureDrain",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                            )
                            .Invoke(w, args);
                        drain = (Task)args[0];
                    });
                    dispatcher.Until(() => drain != null);
                    Assert(
                        !copy.IsCompleted
                            && !drain.IsCompleted
                            && Document.ExternalRetainedBytes
                                >= baseline + Json.Memory(source.Extra) + source.Data.LongLength,
                        "수동 복사 완료 전 drain/확장필드 예약 조기해제"
                    );
                    block.SetResult(true);
                    dispatcher.Until(() => copy.IsCompleted && drain.IsCompleted);
                    copy.GetAwaiter().GetResult();
                    Assert(Document.ExternalRetainedBytes == baseline, "성공 뒤 복사 예약 누수");
                    foreach (bool cancelled in new[] { false, true })
                    {
                        Task failed = null;
                        dispatcher.Post(() =>
                            failed = w.TrackClipboardCopy(source, () =>
                                cancelled
                                    ? Task.FromCanceled(new CancellationToken(true))
                                    : Task.FromException(new IOException("자체 복사 실패"))
                            )
                        );
                        dispatcher.Until(() => failed != null && failed.IsCompleted);
                        Assert(
                            (cancelled ? failed.IsCanceled : failed.IsFaulted)
                                && w.DrainClipboardCopies().IsCompletedSuccessfully
                                && Document.ExternalRetainedBytes == baseline,
                            "실패/취소 뒤 종료 정지 또는 예약 누수"
                        );
                    }
                    long pressure = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes);
                    bool invoked = false;
                    try
                    {
                        Task denied = w.TrackClipboardCopy(source, () =>
                        {
                            invoked = true;
                            return Task.CompletedTask;
                        });
                        Assert(
                            denied.IsFaulted && !invoked && w.DrainClipboardCopies().IsCompletedSuccessfully,
                            "예약 실패가 복사 시작/종료 누수를 일으킴"
                        );
                    }
                    finally
                    {
                        w.ReleaseBytes(pressure);
                    }
                    Assert(Document.ExternalRetainedBytes == baseline, "예약 거절 뒤 논리 메모리 누수");
                }
                finally
                {
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("S04 PNG streaming: RGBA 왕복·64KiB IDAT·5K 고정버퍼/예약", () =>
            {
                Raster sample = new Raster(512, 256);
                Random random = new Random(704);
                for (int i = 0; i < sample.Data.Length; i += 4)
                {
                    sample.Data[i] = (byte)random.Next(256);
                    sample.Data[i + 1] = (byte)random.Next(256);
                    sample.Data[i + 2] = (byte)random.Next(256);
                    sample.Data[i + 3] = 255;
                }
                using MemoryStream encoded = new MemoryStream();
                PngCodec.EncodeTo(sample, encoded);
                byte[] bytes = encoded.ToArray();
                Assert(PngCodec.Decode(bytes).Same(sample), "stream PNG 픽셀/행 왕복 불일치");
                int chunks = 0;
                for (int pos = 8; pos < bytes.Length; )
                {
                    int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4));
                    if (
                        bytes[pos + 4] == 'I'
                        && bytes[pos + 5] == 'D'
                        && bytes[pos + 6] == 'A'
                        && bytes[pos + 7] == 'T'
                    )
                    {
                        Assert(length <= 64 * 1024, "IDAT가 고정 버퍼 초과");
                        chunks++;
                    }
                    pos += 12 + length;
                }
                Assert(chunks > 1, "여러 IDAT 회귀가 실제 분할을 검증하지 않음");
                using (CountingPngStream blocked = new CountingPngStream { BlockWrites = true })
                using (CancellationTokenSource deadline = new CancellationTokenSource())
                {
                    Task pending = MacClipboard.WriteImageAsync(sample, blocked, deadline.Token);
                    Stopwatch timeout = Stopwatch.StartNew();
                    while (blocked.WriteThread == 0)
                    {
                        if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("fixture pipe 쓰기 시작 대기");
                        Thread.Sleep(1);
                    }
                    Assert(!pending.IsCompleted, "막힌 pipe 쓰기를 기다리지 않음");
                    deadline.Cancel();
                    while (!pending.IsCompleted)
                    {
                        if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("fixture pipe 취소 대기");
                        Thread.Sleep(1);
                    }
                    Assert(pending.IsCanceled, "deadline이 막힌 PNG pipe 쓰기를 취소하지 않음");
                }
                EditorWindow w = new EditorWindow(Path.Combine(scratch, "stream-5k"), false);
                ManualDispatcher dispatcher = new ManualDispatcher();
                Raster large = new Raster(5120, 3200);
                Task copy = null;
                TaskCompletionSource<bool> block = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                try
                {
                    w.PasteRaster(large, true);
                    long baseline = Document.ExternalRetainedBytes;
                    dispatcher.Post(() => copy = w.TrackClipboardCopy(large, () => block.Task));
                    dispatcher.Until(() => copy != null);
                    Assert(
                        !copy.IsCompleted
                            && Document.ExternalRetainedBytes - baseline < large.Data.LongLength + 2 * 1024 * 1024,
                        "5K 복사 예약이 전체 PNG 버퍼 복제를 요구함"
                    );
                    using CountingPngStream sink = new CountingPngStream();
                    Task write = MacClipboard.WriteImageAsync(large, sink);
                    dispatcher.Until(() => write.IsCompleted);
                    write.GetAwaiter().GetResult();
                    Assert(
                        sink.Bytes > 0
                            && sink.MaxWrite <= 64 * 1024
                            && sink.WriteThread != Environment.CurrentManagedThreadId,
                        "5K PNG가 전체 압축 바이트를 한 번에 전달함"
                    );
                    block.SetResult(true);
                    dispatcher.Until(() => copy.IsCompleted);
                    copy.GetAwaiter().GetResult();
                    Assert(Document.ExternalRetainedBytes == baseline, "5K streaming 완료 뒤 예약 누수");
                }
                finally
                {
                    block.TrySetResult(true);
                    if (copy != null)
                        dispatcher.Until(() => copy.IsCompleted);
                    foreach (TabEntry entry in w.Entries)
                        entry.Document?.Release();
                    w.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            Check("S04 Mac 생산 gate: worker PNG·요청 순서·인코딩 후 취소·실패 해제", () =>
            {
                ManualDispatcher dispatcher = new ManualDispatcher();
                using ManualResetEventSlim started = new ManualResetEventSlim();
                using ManualResetEventSlim release = new ManualResetEventSlim();
                List<byte> published = new List<byte>();
                Task first = null,
                    second = null;
                int encoded = 0;
                byte[] Encode(Raster image)
                {
                    Assert(!dispatcher.CheckAccess(), "PNG가 호출/UI 스레드에서 인코딩됨");
                    Interlocked.Increment(ref encoded);
                    if (image.Data[0] == 61)
                    {
                        started.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(5)))
                            throw new TimeoutException("fixture 인코딩 대기");
                    }
                    return PngCodec.Encode(image);
                }
                Task Publish(byte[] png)
                {
                    Assert(dispatcher.CheckAccess(), "게시 허용 확인이 dispatcher를 이탈함");
                    published.Add(PngCodec.Decode(png).Data[0]);
                    return Task.CompletedTask;
                }
                dispatcher.Post(() => first = MacClipboard.SetImageAsync(Image(61), () => true, Encode, Publish));
                dispatcher.Until(() => started.IsSet);
                dispatcher.Post(() => second = MacClipboard.SetImageAsync(Image(62), () => true, Encode, Publish));
                dispatcher.Until(() => second != null);
                Assert(
                    !first.IsCompleted && !second.IsCompleted && encoded == 1 && published.Count == 0,
                    "gate 이전 인코딩/후속 게시가 순서를 추월함"
                );
                release.Set();
                dispatcher.Until(() => first.IsCompleted && second.IsCompleted);
                first.GetAwaiter().GetResult();
                second.GetAwaiter().GetResult();
                Assert(published.SequenceEqual(new byte[] { 61, 62 }), "수동/자동 공통 gate 게시 순서 변경");
                bool allowed = true;
                Task cancelled = null;
                dispatcher.Post(() =>
                    cancelled = MacClipboard.SetImageAsync(
                        Image(63),
                        () => allowed,
                        image =>
                        {
                            allowed = false;
                            return Encode(image);
                        },
                        Publish
                    )
                );
                dispatcher.Until(() => cancelled != null && cancelled.IsCompleted);
                Assert(cancelled.IsFaulted && published.Count == 2, "인코딩 중 닫힌 창을 게시함");
                Task broken = null,
                    recovered = null;
                dispatcher.Post(() =>
                    broken = MacClipboard.SetImageAsync(
                        Image(64),
                        () => true,
                        _ => throw new IOException("자체 PNG 실패"),
                        Publish
                    )
                );
                dispatcher.Until(() => broken != null && broken.IsCompleted);
                Assert(broken.IsFaulted, "인코딩 실패 누락");
                dispatcher.Post(() => recovered = MacClipboard.SetImageAsync(Image(65), () => true, Encode, Publish));
                dispatcher.Until(() => recovered != null && recovered.IsCompleted);
                recovered.GetAwaiter().GetResult();
                Assert(published.Last() == 65, "실패 뒤 gate 미해제");

                Task canceledPublish = null;
                dispatcher.Post(() =>
                    canceledPublish = MacClipboard.SetImageAsync(
                        Image(66),
                        () => true,
                        Encode,
                        _ => Task.FromCanceled(new CancellationToken(true))
                    )
                );
                dispatcher.Until(() => canceledPublish != null && canceledPublish.IsCompleted);
                Assert(canceledPublish.IsCanceled, "게시 취소가 완료 task에 전파되지 않았습니다.");
                Task[] burst = null;
                int offset = published.Count;
                dispatcher.Post(() =>
                    burst = Enumerable
                        .Range(70, 10)
                        .Select(i => MacClipboard.SetImageAsync(Image(i), () => true, Encode, Publish))
                        .ToArray()
                );
                dispatcher.Until(() => burst != null && burst.All(x => x.IsCompleted));
                foreach (Task task in burst)
                    task.GetAwaiter().GetResult();
                Assert(
                    published.Skip(offset).SequenceEqual(Enumerable.Range(70, 10).Select(x => (byte)x)),
                    "10개 대기 복사가 gate 등록 순서를 추월했습니다."
                );
            });
            string macBoard = Environment.GetEnvironmentVariable("PICKCANVAS_MAC_CLIPBOARD_FIXTURE");
            if (OperatingSystem.IsMacOS() && macBoard != null)
                Check("Mac 격리 NSPasteboard: 생산 경로 연속10회·helper 종료·닫힌 창 게시 차단", () =>
                {
                    Assert(
                        macBoard.StartsWith("local.personal.PickCanvas.fixture.", StringComparison.Ordinal),
                        "일반 클립보드는 검증에 사용하지 않음"
                    );
                    ManualDispatcher dispatcher = new ManualDispatcher();
                    Task copies = null;
                    dispatcher.Post(() => copies = Copy());
                    async Task Copy()
                    {
                        for (int i = 1; i <= 10; i++)
                        {
                            Raster frame = Image(i);
                            if (i <= 2)
                            {
                                frame = new Raster(i == 1 ? 1920 : 3840, i == 1 ? 1080 : 2160);
                                uint seed = 74593;
                                for (int p = 0; p < frame.Data.Length; p += 4)
                                {
                                    seed = unchecked(seed * 1664525 + 1013904223);
                                    frame.Data[p] = (byte)(seed >> 24);
                                    frame.Data[p + 1] = (byte)(seed >> 16);
                                    frame.Data[p + 2] = (byte)(seed >> 8);
                                    frame.Data[p + 3] = 255;
                                }
                            }
                            await MacClipboard.SetImageAsync(frame, () => true, macBoard);
                            MacClipboard.ClipboardTiming timing = MacClipboard.LastTiming;
                            clipboardTimings.Add(timing);
                            Assert(
                                timing.Succeeded
                                    && timing.GateWaitMs >= 0
                                    && timing.ProcessStartMs >= 0
                                    && timing.PngPipeMs >= 0
                                    && timing.HelperTailMs >= 0
                                    && timing.TotalMs >= timing.PngPipeMs,
                                "생산 복사 완료/구간 계측이 다릅니다."
                            );
                        }
                    }
                    dispatcher.Until(() => copies != null && copies.IsCompleted);
                    copies.GetAwaiter().GetResult();
                    Task denied = null;
                    dispatcher.Post(() => denied = MacClipboard.SetImageAsync(Image(99), () => false, macBoard));
                    dispatcher.Until(() => denied != null && denied.IsCompleted);
                    Assert(
                        denied.IsFaulted && denied.Exception.GetBaseException() is InvalidOperationException,
                        "닫힌 창 복사를 허용함"
                    );
                });
            string macRaw = Environment.GetEnvironmentVariable("PICKCANVAS_MAC_CAPTURE_FIXTURE_RAW");
            if (OperatingSystem.IsMacOS() && macBoard != null && macRaw != null)
                Check("Mac 자체 실제 캡처: raw→캔버스 합성→PNG→격리 복사 원본 픽셀 보존", () =>
                {
                    Assert(
                        macBoard.StartsWith("local.personal.PickCanvas.fixture.", StringComparison.Ordinal),
                        "일반 클립보드는 검증에 사용하지 않음"
                    );
                    Raster source = MacCaptureBackend.ReadRaw(macRaw),
                        rendered = new Page(source).Render();
                    Assert(rendered.Same(source), "캔버스 합성에서 캡처 픽셀이 변경됨");
                    Assert(PngCodec.Decode(PngCodec.Encode(rendered)).Same(source), "PNG 저장에서 캡처 픽셀이 변경됨");
                    ManualDispatcher dispatcher = new ManualDispatcher();
                    Task copied = null;
                    dispatcher.Post(() =>
                        copied = MacClipboard.SetImageAsync(rendered, () => true, macBoard + ".quality")
                    );
                    dispatcher.Until(() => copied != null && copied.IsCompleted);
                    copied.GetAwaiter().GetResult();
                });
            if (OperatingSystem.IsWindows())
                Check("Windows 실제 메모리 GDI: 기존 1비트 결함·새 PNG/24비트 DIB 색상·행·알파", () =>
                {
                    Raster source = new Raster(
                        3,
                        2,
                        new byte[]
                        {
                            255,
                            0,
                            0,
                            255,
                            0,
                            255,
                            0,
                            255,
                            0,
                            0,
                            255,
                            255,
                            0,
                            0,
                            0,
                            0,
                            128,
                            0,
                            0,
                            128,
                            50,
                            50,
                            50,
                            255,
                        }
                    );
                    byte[] original = (byte[])source.Data.Clone();
                    IntPtr dc = CreateCompatibleDC(IntPtr.Zero),
                        old = IntPtr.Zero;
                    try
                    {
                        Assert(dc != IntPtr.Zero, "자체 메모리 DC 생성 실패");
                        old = CreateCompatibleBitmap(dc, 3, 2);
                        Assert(
                            old != IntPtr.Zero
                                && GetBitmapObject(old, Marshal.SizeOf<NativeBitmap>(), out NativeBitmap bad) > 0
                                && bad.BitsPerPixel == 1,
                            "기존 변환의 1비트 결함이 재현되지 않음"
                        );
                    }
                    finally
                    {
                        if (old != IntPtr.Zero)
                            DeleteObject(old);
                        if (dc != IntPtr.Zero)
                            DeleteDC(dc);
                    }
                    using WindowsClipboard.PreparedImage prepared = WindowsClipboard.Prepare(source);
                    Assert(
                        prepared.Formats.Count == 2 && prepared.Formats[1].Id == 8,
                        "PNG/DIB 형식 누락 또는 결함 CF_BITMAP 직접 게시"
                    );
                    byte[] png = NativeBytes(prepared.Formats[0].Handle);
                    using (var stream = new MemoryStream(png))
                    using (var bitmap = new Avalonia.Media.Imaging.Bitmap(stream))
                    {
                        Raster decoded = Raster.FromBitmapSource(bitmap);
                        Assert(decoded.Same(source), "PNG 픽셀·투명도·방향 변경");
                    }
                    byte[] dib = NativeBytes(prepared.Formats[1].Handle);
                    Assert(
                        BitConverter.ToInt32(dib, 0) == 40
                            && BitConverter.ToInt32(dib, 4) == 3
                            && BitConverter.ToInt32(dib, 8) == 2
                            && BitConverter.ToUInt16(dib, 14) == 24
                            && BitConverter.ToInt32(dib, 20) == 24,
                        "DIB 헤더/홀수폭 패딩 오류"
                    );
                    byte[] expectedBottom =  { 255, 255, 255, 127, 127, 255, 50, 50, 50, 0, 0, 0 },
                        expectedTop =  { 0, 0, 255, 0, 255, 0, 255, 0, 0, 0, 0, 0 };
                    Assert(
                        dib.Skip(40).Take(12).SequenceEqual(expectedBottom)
                            && dib.Skip(52).Take(12).SequenceEqual(expectedTop),
                        "DIB BGR·하단부터 행·흰 합성·패딩 오류"
                    );
                    Assert(source.Data.SequenceEqual(original), "전송 준비가 원본 변경");
                });
            if (OperatingSystem.IsWindows())
                Check("U10 Windows PNG/DIB/토큰 한 게시·Close 뒤 cache확정·부분실패 미확정", () =>
                {
                    Guid token = Guid.NewGuid();
                    using WindowsClipboard.PreparedImage prepared = WindowsClipboard.Prepare(Image(33), token);
                    Assert(
                        prepared.Formats.Count == 3
                            && prepared.Formats.Select(x => x.Id).Distinct().Count() == 3
                            && EditableClipboardFormat.Decode(NativeBytes(prepared.Formats[2].Handle)) == token,
                        "native 토큰 바이트/이미지 동시 형식 누락"
                    );
                    foreach (bool fail in new[] { false, true })
                    {
                        using MemoryWindowsClipboardApi api = new MemoryWindowsClipboardApi { FailSet = fail ? 2 : -1 };
                        bool committed = false;
                        Task copy = WindowsClipboard.SetImageAsync(
                            Image(35),
                            new IntPtr(123),
                            () => true,
                            api,
                            token,
                            () =>
                            {
                                Assert(api.Closes == 1 && api.Sets == 3, "Close 이전 cache확정");
                                committed = true;
                            }
                        );
                        if (fail)
                        {
                            bool rejected = false;
                            try
                            {
                                copy.GetAwaiter().GetResult();
                            }
                            catch (System.ComponentModel.Win32Exception)
                            {
                                rejected = true;
                            }
                            Assert(rejected, "토큰 부분실패 누락");
                        }
                        else
                            copy.GetAwaiter().GetResult();
                        Assert(
                            committed == !fail && api.Empties == 1 && api.Closes == 1 && api.Sets == 3,
                            "토큰 부분실패를 성공/cache교체로 처리"
                        );
                    }
                });
            if (OperatingSystem.IsWindows())
                Check("Windows 전송 소유권: 각 위치 실패와 성공 뒤 미전달 메모리만 해제", () =>
                {
                    for (int fail = 0; fail <= 2; fail++)
                    {
                        WindowsClipboard.PreparedImage prepared = WindowsClipboard.Prepare(Image(43));
                        IntPtr[] owned = prepared.Formats.Select(x => x.Handle).ToArray();
                        int calls = 0;
                        bool rejected = false;
                        try
                        {
                            try
                            {
                                prepared.Transfer((format, handle) => calls++ == fail ? IntPtr.Zero : handle);
                            }
                            catch (System.ComponentModel.Win32Exception)
                            {
                                rejected = true;
                            }
                            int accepted = Math.Min(fail, 2);
                            Assert(
                                rejected == (fail < 2) && calls == Math.Min(fail + 1, 2),
                                "부분 실패를 성공으로 처리하거나 후속 형식 전달"
                            );
                            Assert(
                                prepared.Formats.Take(accepted).All(x => x.Handle == IntPtr.Zero)
                                    && prepared.Formats.Skip(accepted).All(x => x.Handle != IntPtr.Zero),
                                "성공 전/후 핸들 소유권 오류"
                            );
                            prepared.Dispose();
                            prepared.Dispose();
                            for (int i = 0; i < 2; i++)
                            {
                                bool alive = GlobalFlags(owned[i]) != 0x8000;
                                Assert(alive == (i < accepted), "전달한 핸들을 해제하거나 미전달 핸들 누수");
                            }
                        }
                        finally
                        {
                            prepared.Dispose();
                            for (int i = 0; i < Math.Min(fail, 2); i++)
                                WindowsClipboard.GlobalFree(owned[i]);
                        }
                    }
                });
            if (OperatingSystem.IsWindows())
                Check("Windows 게시 경계: 점유 재시도·상한·Empty/Set/Close 실패·후속 복사 복구", () =>
                {
                    foreach (string scenario in new[] { "busy", "timeout", "empty", "set", "close", "both", "recover" })
                    {
                        using MemoryWindowsClipboardApi api = new MemoryWindowsClipboardApi
                        {
                            Busy =
                                scenario == "busy" ? 2
                                : scenario == "timeout" ? 99
                                : 0,
                            FailEmpty = scenario == "empty" || scenario == "both",
                            FailSet = scenario == "set" ? 1 : -1,
                            FailClose = scenario == "close" || scenario == "both",
                        };
                        Task task = WindowsClipboard.SetImageAsync(Image(47), new IntPtr(123), () => true, api);
                        bool failed = false;
                        try
                        {
                            task.GetAwaiter().GetResult();
                        }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            failed = true;
                        }
                        Assert(
                            failed == (scenario != "busy" && scenario != "recover"),
                            "게시 실패를 성공으로 처리: " + scenario
                        );
                        Assert(
                            api.Closes == (scenario == "timeout" ? 0 : 1)
                                && api.Empties == (scenario == "timeout" ? 0 : 1),
                            "열기·닫기 짝 오류: " + scenario
                        );
                        Assert(
                            api.Sets == (scenario == "timeout" || scenario == "empty" || scenario == "both" ? 0 : 2),
                            "실패 후 추가 전송: " + scenario
                        );
                        if (scenario == "busy" || scenario == "timeout")
                            Assert(
                                api.Opens == (scenario == "busy" ? 3 : 12) && api.Delays == api.Opens - 1,
                                "재시도 횟수/상한 오류"
                            );
                    }
                });
            if (OperatingSystem.IsWindows())
                Check("Windows 공통 복사 직렬화: 대기 순서·닫힌 창의 늦은 덮어쓰기 차단", () =>
                {
                    ManualDispatcher dispatcher = new ManualDispatcher();
                    using MemoryWindowsClipboardApi first = new MemoryWindowsClipboardApi
                    {
                        Busy = 1,
                        DelayBlock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                    };
                    using MemoryWindowsClipboardApi next = new MemoryWindowsClipboardApi();
                    Task a = null,
                        b = null;
                    bool allowed = true;
                    dispatcher.Post(() =>
                        a = WindowsClipboard.SetImageAsync(Image(51), new IntPtr(123), () => true, first)
                    );
                    dispatcher.Until(() => first.Delays == 1);
                    dispatcher.Post(() =>
                        b = WindowsClipboard.SetImageAsync(Image(53), new IntPtr(123), () => allowed, next)
                    );
                    dispatcher.Until(() => b != null);
                    Assert(!a.IsCompleted && !b.IsCompleted && next.Opens == 0, "직접/자동 공통 gate를 우회");
                    allowed = false;
                    first.DelayBlock.SetResult(true);
                    dispatcher.Until(() => a.IsCompleted && b.IsCompleted);
                    a.GetAwaiter().GetResult();
                    Assert(
                        b.IsFaulted
                            && b.Exception.GetBaseException() is InvalidOperationException
                            && next.Opens == 0
                            && first.Sets == 2,
                        "닫힘 뒤 대기 복사 게시 또는 첫 복사 누락"
                    );
                    using MemoryWindowsClipboardApi lost = new MemoryWindowsClipboardApi
                    {
                        Busy = 1,
                        DelayBlock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                    };
                    Task pending = null;
                    dispatcher.Post(() =>
                        pending = WindowsClipboard.SetImageAsync(Image(55), new IntPtr(123), () => true, lost)
                    );
                    dispatcher.Until(() => lost.Delays == 1);
                    lost.Owner = false;
                    lost.DelayBlock.SetResult(true);
                    dispatcher.Until(() => pending.IsCompleted);
                    Assert(
                        pending.IsFaulted && lost.Opens == 1 && lost.Empties == 0 && lost.Closes == 0,
                        "재시도 중 닫힌 HWND에 게시"
                    );
                });
            Check("공통 admission: 메뉴/명시창/해제실패 키 callback 차단·복구", () =>
            {
                bool allowed = true;
                using Fixture f = new Fixture(Path.Combine(scratch, "admission"), requestAllowed: () => allowed);
                Assert(f.Service.RegisterHotkeys().Length == 0, "admission fixture 키 등록 실패");
                Action<CaptureKind> pressed = f.Hotkeys.Pressed;
                f.Hotkeys.FailUnregister = true;
                Assert(
                    f.Service.UnregisterHotkeys().Length > 0 && f.Hotkeys.Registered.Count == 3,
                    "해제실패 fixture가 실제 잔류키를 만들지 않음"
                );
                allowed = false;
                Assert(
                    !f.Service.Request(CaptureKind.Screen)
                        && !f.Service.RequestWindowPick()
                        && !f.Service.RequestWindow(456),
                    "공통 요청 차단 누락"
                );
                pressed(CaptureKind.Screen);
                f.Dispatcher.Flush();
                Assert(
                    f.Service.PendingCount == 0
                        && f.Backend.Requests.Count == 0
                        && f.Backend.ForegroundCalls == 0
                        && f.Completed.Count == 0
                        && f.Failed.Count == 0,
                    "차단중 잔류 키/foreground/큐/이벤트 발생"
                );
                f.Hotkeys.FailUnregister = false;
                allowed = true;
                Assert(
                    f.Service.RegisterHotkeys().Length == 0 && f.Service.Request(CaptureKind.Screen),
                    "admission 복구후 등록/요청 실패"
                );
                f.Done(1);
                Assert(
                    f.Backend.Requests.Count == 1
                        && f.Backend.ForegroundCalls == 1
                        && f.Completed[0].Image.Same(Image(1)),
                    "admission 복구후 캡처 순서/원본 실패"
                );
            });
            string assembly = typeof(IntegrationValidation).Assembly.Location;
            string assemblySHA256 = String.IsNullOrEmpty(assembly)
                ? null
                : Convert
                    .ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(assembly)))
                    .ToLowerInvariant();
            Check("F19 제거된 탭의 오래된 범위 메뉴 입력은 현재 문서를 닫지 않음", () =>
            {
                foreach (string label in new[] { "다른 탭 닫기", "왼쪽 탭 닫기", "오른쪽 탭 닫기", "모든 탭 닫기" })
                {
                    EditorWindow window = new EditorWindow(
                        Path.Combine(scratch, "stale-menu-" + Guid.NewGuid().ToString("N")),
                        false
                    );
                    try
                    {
                        window.PasteRaster(new Raster(13, 11), true);
                        TabEntry target = window.Active;
                        window.PasteRaster(new Raster(15, 12), true);
                        foreach (TabEntry entry in window.Entries)
                            entry.Document.MarkSaved();
                        window.Changed();
                        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        var tabs = (Avalonia.Controls.StackPanel)
                            typeof(EditorWindow).GetField("tabs", flags).GetValue(window);
                        var tile = tabs.Children.Single(x => x.Tag == target);
                        var item = tile
                            .ContextMenu.Items.OfType<Avalonia.Controls.MenuItem>()
                            .Single(x => Equals(x.Header, label));
                        Task<bool> closing = window.CloseEntries(new[] { target });
                        Assert(closing.IsCompletedSuccessfully && closing.Result, "자체 대상 탭 닫기 미완료");
                        Guid[] survivors = window.Entries.Select(x => x.Id).ToArray();
                        item.RaiseEvent(
                            new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent)
                        );
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        Assert(
                            window.Entries.Select(x => x.Id).SequenceEqual(survivors),
                            "제거된 target의 오래된 메뉴가 생존 문서를 닫음: " + label
                        );
                    }
                    finally
                    {
                        foreach (TabEntry entry in window.Entries)
                            entry.Document?.Release();
                        window.Entries.Clear();
                        Document.ExternalRetainedBytes = 0;
                    }
                }
            });
            Check("R04 실제 키 기록 focus 경계·기존 등록 해제/복원·해제실패 admission", () =>
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                EditorWindow window = new EditorWindow(Path.Combine(scratch, "hotkey-recording"), false);
                using Fixture f = new Fixture(Path.Combine(scratch, "hotkey-recording-library"), requestAllowed: () =>
                    !(bool)typeof(EditorWindow).GetField("hotkeyRecording", flags).GetValue(window)
                );
                try
                {
                    typeof(EditorWindow).GetField("capture", flags).SetValue(window, f.Service);
                    Avalonia.Controls.StackPanel panel = new Avalonia.Controls.StackPanel();
                    typeof(EditorWindow)
                        .GetMethod("BuildPlatformSettings", flags)
                        .Invoke(window, new object[] { panel });
                    HotkeyField field = (HotkeyField)
                        typeof(EditorWindow).GetField("regionHotkey", flags).GetValue(window);
                    CaptureHotkey original = f.Service.Settings.RegionHotkey.Snapshot();
                    bool OriginalKey() =>
                        f.Service.Settings.RegionHotkey.VirtualKey == original.VirtualKey
                        && f.Service.Settings.RegionHotkey.Modifiers == original.Modifiers
                        && f.Service.Settings.RegionHotkey.Enabled == original.Enabled;
                    Assert(
                        f.Service.RegisterHotkeys().Length == 0 && f.Hotkeys.Registered.Count == 3,
                        "시작 키 등록 실패"
                    );
                    Action<CaptureKind> oldKey = f.Hotkeys.Pressed;
                    var got = typeof(HotkeyField).GetMethod("OnGotFocus", flags);
                    var lost = typeof(HotkeyField).GetMethod("OnLostFocus", flags);
                    got.Invoke(
                        field,
                        new object[]
                        {
                            new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.GotFocusEvent),
                        }
                    );
                    Assert(
                        field.IsRecording && f.Hotkeys.Registered.Count == 0,
                        "실제 focus 처리에서 기존 키 해제 누락"
                    );
                    oldKey(CaptureKind.Region);
                    f.Dispatcher.Flush();
                    Assert(f.Backend.Requests.Count == 0, "키 기록 중 늦은 기존 키가 캡처를 시작함");
                    field.RaiseEvent(
                        new Avalonia.Input.KeyEventArgs
                        {
                            RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                            Key = Avalonia.Input.Key.F6,
                            KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt,
                        }
                    );
                    Assert(
                        field.Value.VirtualKey == 0x75 && field.Value.Modifiers == 3 && OriginalKey(),
                        "키 인식 또는 저장 전 설정 격리 실패"
                    );
                    lost.Invoke(
                        field,
                        new object[]
                        {
                            new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.LostFocusEvent),
                        }
                    );
                    Assert(
                        !field.IsRecording && f.Hotkeys.Registered.Count == 3 && OriginalKey(),
                        "focus 해제시 원래 등록 복원 실패"
                    );
                    oldKey = f.Hotkeys.Pressed;
                    f.Hotkeys.FailUnregister = true;
                    got.Invoke(
                        field,
                        new object[]
                        {
                            new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.GotFocusEvent),
                        }
                    );
                    oldKey(CaptureKind.Screen);
                    f.Dispatcher.Flush();
                    Assert(
                        f.Hotkeys.Registered.Count == 3 && f.Backend.Requests.Count == 0 && f.Service.PendingCount == 0,
                        "해제 실패 후 기록 중 잔류 키 admission 누락"
                    );
                    f.Hotkeys.FailUnregister = false;
                    lost.Invoke(
                        field,
                        new object[]
                        {
                            new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.LostFocusEvent),
                        }
                    );
                    Assert(f.Hotkeys.Registered.Count == 3, "실패 뒤 키 복원 실패");
                }
                finally
                {
                    typeof(EditorWindow).GetField("capture", flags).SetValue(window, null);
                    foreach (TabEntry entry in window.Entries)
                        entry.Document?.Release();
                    window.Entries.Clear();
                    Document.ExternalRetainedBytes = 0;
                }
            });
            string report = Path.Combine(Path.GetFullPath(root), "integration-checks.json");
            File.WriteAllText(
                report,
                JsonSerializer.Serialize(
                    new
                    {
                        passed = checks.Count - failures - notRun,
                        failed = failures,
                        notRun,
                        createdUtc = DateTime.UtcNow,
                        runtimePlatform = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                        assemblySHA256,
                        scope = "Own Raster, manual dispatcher, isolated files, memory async clipboard, fake registrar and non-visible EditorWindow recovery/stale-menu/hotkey-focus fixtures; Windows FileShare checks are host-specific; no Window.Show/OS capture/general clipboard/global key/native focus/physical pointer or IME",
                        macNamedPasteboard = macBoard,
                        clipboardTimingsMs = clipboardTimings,
                        clipboardTimingScope = "ProcessStart는 기동 호출만, PngPipe는 worker 인코딩+전송 및 helper 기동과 겹칠 수 있음, HelperTail은 EOF 뒤 decode/TIFF/게시/종료 합계; 외부 앱 붙여넣기 성공 시각 아님",
                        checks,
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
            return failures;
        }
    }
}
