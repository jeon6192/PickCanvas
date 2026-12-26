using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Threading;

namespace PickCanvas
{
    public sealed class CaptureServiceConfig
    {
        public string LibraryDirectory { get; set; }
        public CaptureSettings Settings { get; set; }
        public IClipboardSink Clipboard { get; set; }

        // null이면 Avalonia UI 스레드. 검증은 수동 dispatcher를 주입한다.
        public ICaptureDispatcher Dispatcher { get; set; }

        // null이면 AvaloniaSelectionUi.
        public ICaptureSelectionUi SelectionUi { get; set; }

        // 검증용 주입점. null이면 현재 OS의 실제 연결부를 만든다.
        public ICaptureBackend Backend { get; set; }
        public IHotkeyRegistrar Hotkeys { get; set; }
        public Func<bool> RequestAllowed { get; set; }
    }

    public interface ICaptureService : IDisposable
    {
        CaptureSettings Settings { get; }
        CaptureLibrary Library { get; }
        CaptureCapabilities Capabilities { get; }
        int PendingCount { get; }
        event EventHandler<CaptureCompletedEventArgs> Completed;
        event EventHandler<CaptureFailureEventArgs> Failed;
        bool Request(CaptureKind kind);
        bool RequestWindowPick();
        bool RequestWindow(long nativeHandle);
        void UpdateSettings(CaptureSettings settings);
        void CancelPending();
        string[] RegisterHotkeys();
        string[] UnregisterHotkeys();
    }

    public sealed class AvaloniaCaptureDispatcher : ICaptureDispatcher
    {
        public bool CheckAccess()
        {
            return Dispatcher.UIThread.CheckAccess();
        }

        public void Post(Action action)
        {
            Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
        }
    }

    // 단발 캡처 큐. 요청 시점에 설정·전경 창을 고정하고 한 번에 하나씩 순서대로 처리한다.
    // 창 숨김·활성화·포커스 이동을 하지 않으며 자동 복사/저장/결과 활성화는 요청별 옵션으로만 전달한다.
    internal sealed class CapturePipelineTiming
    {
        public CaptureRequestTiming Request { get; internal set; }
        public CaptureKind Kind { get; internal set; }
        public double CopyStartMs { get; internal set; }
        public double CopyReadyMs { get; internal set; }
        public double StoreStartMs { get; internal set; }
        public double StoreDoneMs { get; internal set; }
        public double CompletedMs { get; internal set; }
        public bool AutoCopy { get; internal set; }
        public bool CopySucceeded { get; internal set; }
    }

    public sealed class CaptureService : ICaptureService
    {
        public const int QueueLimit = 32;
        readonly ICaptureDispatcher dispatcher;
        readonly IClipboardSink clipboard;
        readonly ICaptureBackend backend;
        readonly IHotkeyRegistrar hotkeys;
        readonly ICaptureSelectionUi ui;
        readonly Func<bool> requestAllowed;
        readonly Queue<CaptureRequest> queue = new Queue<CaptureRequest>();
        CaptureSettings settings;
        bool active,
            drainScheduled,
            hotkeysRegistered;
        volatile bool disposed;
        CaptureRequest activeRequest;
        public CaptureLibrary Library { get; private set; }
        public CaptureCapabilities Capabilities
        {
            get { return backend.Capabilities; }
        }
        public int PendingCount
        {
            get { return queue.Count + (active ? 1 : 0); }
        }
        public CaptureSettings Settings
        {
            get { return settings.Snapshot(); }
        }
        public event EventHandler<CaptureCompletedEventArgs> Completed;
        public event EventHandler<CaptureFailureEventArgs> Failed;
        internal CapturePipelineTiming LastTiming { get; private set; }

        public CaptureService(CaptureServiceConfig config)
        {
            if (config == null)
                throw new ArgumentNullException("config");
            dispatcher = config.Dispatcher ?? new AvaloniaCaptureDispatcher();
            backend = config.Backend ?? PlatformServices.CreateBackend(dispatcher);
            hotkeys = config.Hotkeys ?? PlatformServices.CreateHotkeyRegistrar(backend);
            ui = config.SelectionUi ?? new AvaloniaSelectionUi();
            clipboard = config.Clipboard;
            requestAllowed = config.RequestAllowed;
            settings = (config.Settings ?? new CaptureSettings()).Snapshot();
            Library = new CaptureLibrary(config.LibraryDirectory);
        }

        void Verify()
        {
            if (!dispatcher.CheckAccess())
                throw new InvalidOperationException("캡처 서비스는 UI 스레드에서만 호출할 수 있습니다.");
        }

        public void UpdateSettings(CaptureSettings value)
        {
            Verify();
            if (value == null)
                throw new ArgumentNullException("value");
            settings = value.Snapshot();
        }

        public bool Request(CaptureKind kind)
        {
            return Enqueue(kind, false, 0, false);
        }

        public bool RequestWindowPick()
        {
            return Enqueue(CaptureKind.Window, true, 0, false);
        }

        public bool RequestWindow(long nativeHandle)
        {
            return Enqueue(CaptureKind.Window, false, nativeHandle, true);
        }

        bool Enqueue(CaptureKind kind, bool pickWindow, long target, bool hasTarget, ulong? hotkeyAccepted = null)
        {
            Verify();
            if (disposed || (requestAllowed != null && !requestAllowed()))
                return false;
            if (!Enum.IsDefined(typeof(CaptureKind), kind))
                throw new ArgumentOutOfRangeException("kind");
            if (!backend.Capabilities.Supports(kind))
            {
                Fail(
                    kind,
                    backend.Capabilities.UnsupportedReason ?? "이 환경에서는 해당 캡처를 지원하지 않습니다.",
                    false,
                    true
                );
                return false;
            }
            if (PendingCount >= QueueLimit)
            {
                Fail(kind, "캡처 대기열이 가득 찼습니다. 최대 32개까지 처리할 수 있습니다.", false, false);
                return false;
            }
            // 요청 시점 고정. 창 활성화·숨김·최소화·자체 창 제외를 하지 않는다.
            CaptureRequest request = new CaptureRequest
            {
                Kind = kind,
                Foreground = hasTarget ? target : backend.GetForeground(),
                Settings = settings.Snapshot(),
                PickWindow = pickWindow,
                ExplicitTarget = hasTarget,
            };
            request.Timing.RequestId = request.RequestId.ToString("D");
            request.Timing.HotkeyAccepted = hotkeyAccepted;
            request.Timing.Enqueued = CaptureClock.Now();
            queue.Enqueue(request);
            Schedule();
            return true;
        }

        void Schedule()
        {
            if (disposed || active || drainScheduled || queue.Count == 0)
                return;
            drainScheduled = true;
            Post(
                delegate
                {
                    drainScheduled = false;
                    Drain();
                }
            );
        }

        void Post(Action action)
        {
            // 종료 중 작업 스레드 완료가 겹쳐도 예외를 전파하지 않는다.
            try
            {
                dispatcher.Post(action);
            }
            catch (InvalidOperationException)
            {
                if (!disposed)
                    throw;
            }
        }

        void Drain()
        {
            if (disposed || active || queue.Count == 0)
                return;
            CaptureRequest request = queue.Dequeue();
            active = true;
            activeRequest = request;
            request.Timing.BackendBegin = CaptureClock.Now();
            int received = 0;
            Action<Raster, Exception, bool> finish = delegate(Raster image, Exception error, bool cancelled)
            {
                if (Interlocked.Exchange(ref received, 1) != 0)
                    return;
                request.Timing.BackendReady = CaptureClock.Now();
                if (!request.SetBackendResult(image, error, cancelled))
                    return;
                try
                {
                    Post(() => ReceiveBackend(request));
                }
                catch
                {
                    request.ReleaseResources();
                    throw;
                }
            };
            try
            {
                backend.Begin(request, ui, finish);
            }
            catch (Exception e)
            {
                finish(null, e, false);
            }
        }

        void ReceiveBackend(CaptureRequest request)
        {
            if (disposed || !request.TakeBackendResult(out Raster image, out Exception error, out bool cancelled))
            {
                request.ReleaseResources();
                active = false;
                return;
            }
            Verify();
            if (cancelled || error != null || image == null)
            {
                active = false;
                try
                {
                    Fail(
                        request.Kind,
                        cancelled ? "캡처가 취소되었습니다."
                            : error == null ? "캡처 이미지를 가져오지 못했습니다."
                            : error.Message,
                        cancelled,
                        error is UnsupportedCaptureException
                    );
                }
                finally
                {
                    EndRequest(request);
                    Schedule();
                }
                return;
            }
            try
            {
                CaptureLibrary.ValidateDimensions(image.W, image.H);
            }
            catch (Exception failure)
            {
                active = false;
                try
                {
                    Fail(request.Kind, failure.Message, false, false);
                }
                finally
                {
                    EndRequest(request);
                    Schedule();
                }
                return;
            }
            // 복사 continuation은 worker일 수 있다. UI에서 한 번 입장시켜 복사/보관 작업의 참조로 넘긴다.
            // 이 예약을 복사보다 먼저 확보해야 Dispose 뒤에도 증액/재입장 없이 이미 얻은 원본을 보관할 수 있다.
            try
            {
                if (!request.ReserveStore(image.Data.LongLength, CaptureLibrary.StoreWorkingBytes(image)))
                {
                    active = false;
                    EndRequest(request);
                    return;
                }
            }
            catch (InvalidDataException denied) when (ImageLimits.IsWorkspaceLimit(denied))
            {
                request.StoreAdmissionWarning = "PNG 보관 작업의 메모리를 예약하지 못했습니다. " + denied.Message;
            }
            Stopwatch watch = Stopwatch.StartNew();
            CapturePipelineTiming timing = new CapturePipelineTiming
            {
                Kind = request.Kind,
                AutoCopy = request.Settings.AutoCopy,
                Request = request.Timing,
            };
            IDisposable processing = request.HoldResources();
            try
            {
                if (request.Settings.AutoCopy)
                    CopyThenStore(image, request, timing, watch, processing);
                else
                    StoreThenDeliver(image, request, null, timing, watch, processing);
            }
            catch
            {
                processing?.Dispose();
                EndRequest(request);
                throw;
            }
        }

        void EndRequest(CaptureRequest request)
        {
            request.ReleaseResources();
            if (Object.ReferenceEquals(activeRequest, request))
                activeRequest = null;
        }

        void StoreThenDeliver(
            Raster image,
            CaptureRequest request,
            string copyWarning,
            CapturePipelineTiming timing,
            Stopwatch watch,
            IDisposable processing
        )
        {
            // 복사 중 Dispose가 와도 이미 얻은 캡처의 보관은 끝내고, 이벤트/다음 요청은 재개하지 않는다.
            ThreadPool.QueueUserWorkItem(
                delegate
                {
                    try
                    {
                        CaptureCompletedEventArgs result = null;
                        Exception failure = null;
                        timing.StoreStartMs = watch.Elapsed.TotalMilliseconds;
                        request.Timing.StoreStart = CaptureClock.Now();
                        try
                        {
                            result = Library.Store(
                                image,
                                request.Kind,
                                request.Settings,
                                request.StoreAdmissionWarning
                            );
                        }
                        catch (Exception error)
                        {
                            failure = error;
                        }
                        timing.StoreDoneMs = watch.Elapsed.TotalMilliseconds;
                        request.Timing.StoreDone = CaptureClock.Now();
                        if (result != null)
                        {
                            result.RequestTiming = request.Timing;
                            if (request.SourceWarning != null)
                                result.Warnings = result.Warnings.Concat(new[] { request.SourceWarning }).ToArray();
                            if (copyWarning != null)
                                result.Warnings = result.Warnings.Concat(new[] { copyWarning }).ToArray();
                        }
                        request.FinishStore();
                        if (!request.SetStoredResult(result, failure))
                            return;
                        Post(
                            delegate
                            {
                                try
                                {
                                    if (
                                        disposed
                                        || !request.TakeStoredResult(
                                            out CaptureCompletedEventArgs stored,
                                            out Exception error
                                        )
                                    )
                                    {
                                        active = false;
                                        return;
                                    }
                                    if (error != null)
                                    {
                                        active = false;
                                        try
                                        {
                                            Fail(request.Kind, "캡처 처리 실패: " + error.Message, false, false);
                                        }
                                        finally
                                        {
                                            Schedule();
                                        }
                                        return;
                                    }
                                    timing.CompletedMs = watch.Elapsed.TotalMilliseconds;
                                    LastTiming = timing;
                                    request.Timing.UiDeliverStart = CaptureClock.Now();
                                    try
                                    {
                                        Deliver(stored);
                                    }
                                    finally
                                    {
                                        request.Timing.UiDeliverEnd = CaptureClock.Now();
                                    }
                                }
                                finally
                                {
                                    EndRequest(request);
                                }
                            }
                        );
                    }
                    finally
                    {
                        try
                        {
                            request.FinishStore();
                        }
                        finally
                        {
                            processing?.Dispose();
                        }
                    }
                }
            );
        }

        // UI에서 복사를 시작하고 성공/실패/취소의 실제 완료 뒤에 보관한다. 다음 캡처는 둘 다 끝난 뒤 시작한다.
        void CopyThenStore(
            Raster image,
            CaptureRequest request,
            CapturePipelineTiming timing,
            Stopwatch watch,
            IDisposable processing
        )
        {
            System.Threading.Tasks.Task copy = null;
            string failure = null;
            timing.CopyStartMs = watch.Elapsed.TotalMilliseconds;
            try
            {
                if (clipboard == null)
                    throw new InvalidOperationException("클립보드 대상이 연결되지 않았습니다.");
                copy = clipboard.SetImageAsync(image);
                if (copy == null)
                    throw new InvalidOperationException("클립보드 작업이 시작되지 않았습니다.");
            }
            catch (Exception error)
            {
                failure = error.Message;
            }
            if (failure != null)
            {
                timing.CopyReadyMs = watch.Elapsed.TotalMilliseconds;
                request.Timing.CopyAck = CaptureClock.Now();
                StoreThenDeliver(image, request, "자동 복사 실패: " + failure, timing, watch, processing);
                return;
            }
            copy.ContinueWith(
                done =>
                {
                    string warning = null;
                    if (done.IsFaulted)
                        warning = "자동 복사 실패: " + done.Exception.GetBaseException().Message;
                    else if (done.IsCanceled)
                        warning = "자동 복사 실패: 클립보드 복사가 취소되었습니다.";
                    timing.CopyReadyMs = watch.Elapsed.TotalMilliseconds;
                    timing.CopySucceeded = done.IsCompletedSuccessfully;
                    request.Timing.CopyAck = CaptureClock.Now();
                    if (timing.CopyReadyMs - timing.CopyStartMs >= 5000)
                        warning = (warning == null ? "" : warning + " · ") + "클립보드 응답이 5초 넘게 지연되었습니다.";
                    StoreThenDeliver(image, request, warning, timing, watch, processing);
                },
                System.Threading.Tasks.TaskScheduler.Default
            );
        }

        void Deliver(CaptureCompletedEventArgs result)
        {
            active = false;
            try
            {
                EventHandler<CaptureCompletedEventArgs> handler = Completed;
                if (handler != null)
                    handler(this, result);
            }
            finally
            {
                Schedule();
            }
        }

        void Fail(CaptureKind kind, string message, bool cancelled, bool unsupported)
        {
            EventHandler<CaptureFailureEventArgs> handler = Failed;
            if (handler != null)
                handler(
                    this,
                    new CaptureFailureEventArgs
                    {
                        Kind = kind,
                        Message = message,
                        Cancelled = cancelled,
                        Unsupported = unsupported,
                    }
                );
        }

        public void CancelPending()
        {
            Verify();
            while (queue.Count > 0)
                queue.Dequeue().ReleaseResources();
            backend.Cancel();
            ui.Cancel();
        }

        public string[] RegisterHotkeys()
        {
            Verify();
            if (disposed)
                throw new ObjectDisposedException("CaptureService");
            if (!backend.Capabilities.HotkeysSupported || hotkeys == null)
                return new[]
                {
                    backend.Capabilities.UnsupportedReason ?? "이 환경에서는 전역 단축키를 지원하지 않습니다.",
                };
            string[] prior = UnregisterHotkeys();
            if (prior.Length != 0)
                return prior;
            string[] invalid = settings.ValidateHotkeys(backend.Capabilities.Platform);
            if (invalid.Length != 0)
                return invalid;
            List<KeyValuePair<CaptureKind, CaptureHotkey>> list = new List<KeyValuePair<CaptureKind, CaptureHotkey>>();
            foreach (CaptureKind kind in new[] { CaptureKind.Screen, CaptureKind.Window, CaptureKind.Region })
            {
                CaptureHotkey spec = settings.HotkeyFor(kind);
                if (spec != null && spec.Enabled)
                    list.Add(new KeyValuePair<CaptureKind, CaptureHotkey>(kind, spec.Snapshot()));
            }
            if (list.Count == 0)
                return new string[0];
            string[] errors = hotkeys.Register(
                list,
                delegate(CaptureKind kind)
                {
                    ulong accepted = CaptureClock.Now();
                    Post(
                        delegate
                        {
                            if (!disposed && hotkeysRegistered)
                                Enqueue(kind, false, 0, false, accepted);
                        }
                    );
                }
            );
            hotkeysRegistered = errors.Length == 0;
            return errors;
        }

        public string[] UnregisterHotkeys()
        {
            Verify();
            if (hotkeys == null)
                return new string[0];
            string[] warnings = hotkeys.Unregister();
            if (warnings.Length == 0)
                hotkeysRegistered = false;
            return warnings;
        }

        public void Dispose()
        {
            Verify();
            if (disposed)
                return;
            disposed = true;
            // 취소 콜백을 내지 않는 backend라도 PendingCount가 남지 않게 즉시 비운다. 늦게 오는 완료는 disposed로 버린다.
            while (queue.Count > 0)
                queue.Dequeue().ReleaseResources();
            activeRequest?.ReleaseResources();
            activeRequest = null;
            active = false;
            backend.Cancel();
            ui.Cancel();
            string[] cleanup = hotkeys == null ? new string[0] : hotkeys.Unregister();
            hotkeysRegistered = false;
            if (hotkeys != null)
                hotkeys.Dispose();
            backend.Dispose();
            foreach (string warning in cleanup)
                Fail(CaptureKind.Screen, warning, false, false);
        }
    }
}
