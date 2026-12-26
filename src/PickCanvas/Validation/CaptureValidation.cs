using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace PickCanvas
{
    // 플랫폼 서비스 자체 검증. 자체 fixture backend, 메모리 클립보드, 지정한 격리 폴더만 사용한다.
    // 실제 화면 캡처, 전역 키 등록, 일반 클립보드, 창 표시는 하지 않는다.
    public static class CaptureValidation
    {
        sealed class Results
        {
            internal List<Dictionary<string, object>> Checks = new List<Dictionary<string, object>>();

            internal void Check(string name, Action action)
            {
                Stopwatch watch = Stopwatch.StartNew();
                try
                {
                    action();
                    Checks.Add(
                        new Dictionary<string, object>
                        {
                            { "name", name },
                            { "status", "pass" },
                            { "elapsedMs", watch.ElapsedMilliseconds },
                        }
                    );
                }
                catch (Exception ex)
                {
                    Checks.Add(
                        new Dictionary<string, object>
                        {
                            { "name", name },
                            { "status", "fail" },
                            { "error", ex.GetType().Name + ": " + ex.Message },
                            { "elapsedMs", watch.ElapsedMilliseconds },
                        }
                    );
                }
            }

            internal void NotRun(string name, string reason)
            {
                Checks.Add(
                    new Dictionary<string, object>
                    {
                        { "name", name },
                        { "status", "not-run" },
                        { "reason", reason },
                    }
                );
            }
        }

        static void Assert(bool value, string message)
        {
            if (!value)
                throw new InvalidOperationException(message);
        }

        sealed class ManualDispatcher : ICaptureDispatcher
        {
            readonly int owner = Environment.CurrentManagedThreadId;
            readonly ConcurrentQueue<Action> actions = new ConcurrentQueue<Action>();
            internal int Pending => actions.Count;

            internal bool PumpOne()
            {
                if (!actions.TryDequeue(out Action action))
                    return false;
                action();
                return true;
            }

            public bool CheckAccess()
            {
                return Environment.CurrentManagedThreadId == owner;
            }

            public void Post(Action action)
            {
                actions.Enqueue(action);
            }

            public bool Pump(Func<bool> done, int timeoutMs)
            {
                Stopwatch watch = Stopwatch.StartNew();
                while (true)
                {
                    Action action;
                    while (actions.TryDequeue(out action))
                        action();
                    if (done())
                        return true;
                    if (watch.ElapsedMilliseconds > timeoutMs)
                        return false;
                    Thread.Sleep(2);
                }
            }
        }

        sealed class MemoryBoard : IClipboardSink
        {
            internal readonly List<Raster> Sets = new List<Raster>();
            internal bool Throw,
                ThrowAsync,
                CancelAsync;
            internal Action OnStart;
            internal ManualResetEventSlim Hold;
            internal int DelayMs;
            internal int Concurrent,
                MaxConcurrent;

            public System.Threading.Tasks.Task SetImageAsync(Raster image)
            {
                OnStart?.Invoke();
                if (CancelAsync)
                    return System.Threading.Tasks.Task.FromCanceled(new CancellationToken(true));
                if (Throw)
                    throw new IOException("클립보드 잠김(fixture)");
                int delay = DelayMs;
                return System.Threading.Tasks.Task.Run(
                    delegate
                    {
                        int now = Interlocked.Increment(ref Concurrent);
                        lock (Sets)
                            MaxConcurrent = Math.Max(MaxConcurrent, now);
                        try
                        {
                            if (Hold != null && !Hold.Wait(10000))
                                throw new TimeoutException("자체 복사 fixture 해제 대기 초과");
                            if (delay > 0)
                                Thread.Sleep(delay);
                            if (ThrowAsync)
                                throw new IOException("클립보드 잠김 비동기(fixture)");
                            lock (Sets)
                                Sets.Add(image);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref Concurrent);
                        }
                    }
                );
            }
        }

        sealed class FixtureBackend : ICaptureBackend
        {
            internal int Counter,
                ActivateCalls,
                ForegroundCalls;
            internal volatile bool Block;
            internal Func<int, Exception> FailWhen;
            internal bool CancelNext,
                DuplicateCallback;
            internal long ReservationBytes;
            internal Raster OverrideImage;
            internal readonly List<CaptureRequest> Seen = new List<CaptureRequest>();
            readonly CaptureCapabilities capabilities = new CaptureCapabilities
            {
                Platform = PlatformKind.Windows,
                ScreenSupported = true,
                WindowSupported = true,
                RegionSupported = true,
                HotkeysSupported = true,
            };
            public CaptureCapabilities Capabilities
            {
                get { return capabilities; }
            }

            public long GetForeground()
            {
                ForegroundCalls++;
                return 4242;
            }

            public IReadOnlyList<CaptureWindowInfo> EnumerateWindows()
            {
                return new CaptureWindowInfo[0];
            }

            public ScreenRect VirtualBounds()
            {
                return new ScreenRect(-100, 0, 400, 300);
            }

            internal static Raster Image(int n)
            {
                byte[] data = new byte[4 * 3 * 4];
                for (int i = 0; i < data.Length; i += 4)
                {
                    data[i] = (byte)(n * 7 + i);
                    data[i + 1] = (byte)(n * 13);
                    data[i + 2] = (byte)i;
                    data[i + 3] = 255;
                }
                return new Raster(4, 3, data);
            }

            public void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete)
            {
                int number = Interlocked.Increment(ref Counter);
                lock (Seen)
                    Seen.Add(request);
                IDisposable backendHold = null;
                if (ReservationBytes > 0)
                    Assert(request.TryReserve(ReservationBytes, out backendHold), "fixture 예약 입장");
                ThreadPool.QueueUserWorkItem(
                    delegate
                    {
                        try
                        {
                            while (Block)
                                Thread.Sleep(2);
                            if (CancelNext)
                            {
                                CancelNext = false;
                                complete(null, null, true);
                                return;
                            }
                            Exception failure = FailWhen == null ? null : FailWhen(number);
                            if (failure != null)
                            {
                                complete(null, failure, false);
                                return;
                            }
                            Raster image = OverrideImage ?? Image(number);
                            if (ReservationBytes > 0)
                                request.ResizeReservation(image.Data.LongLength);
                            complete(image, null, false);
                            if (DuplicateCallback)
                                complete(image, null, false);
                        }
                        finally
                        {
                            backendHold?.Dispose();
                        }
                    }
                );
            }

            public void Cancel() { }

            public void Dispose() { }
        }

        sealed class FixtureHotkeys : IHotkeyRegistrar
        {
            internal readonly List<CaptureKind> Active = new List<CaptureKind>();
            internal CaptureKind? FailOn;
            internal Action<CaptureKind> Pressed;
            internal int Disposed;

            public string[] Register(IList<KeyValuePair<CaptureKind, CaptureHotkey>> list, Action<CaptureKind> callback)
            {
                foreach (KeyValuePair<CaptureKind, CaptureHotkey> pair in list)
                {
                    if (FailOn.HasValue && FailOn.Value == pair.Key)
                    {
                        Active.Clear();
                        return new[] { "등록 실패(fixture): " + pair.Key };
                    }
                    Active.Add(pair.Key);
                }
                Pressed = callback;
                return new string[0];
            }

            public string[] Unregister()
            {
                Active.Clear();
                return new string[0];
            }

            public void Dispose()
            {
                Disposed++;
            }
        }

        sealed class FakeHotkeyApi : IWindowsHotkeyApi
        {
            internal readonly HashSet<int> Active = new HashSet<int>();
            internal int FailId = -1,
                FailUnregisterId = -1;
            internal uint LastModifiers,
                LastKey;

            public bool Register(int id, uint modifiers, uint key, out int error)
            {
                error = 0;
                if (id == FailId)
                {
                    error = 1409;
                    return false;
                }
                Active.Add(id);
                LastModifiers = modifiers;
                LastKey = key;
                return true;
            }

            public bool Unregister(int id)
            {
                if (id == FailUnregisterId)
                    return false;
                Active.Remove(id);
                return true;
            }
        }

        sealed class FixedRegionUi : ICaptureSelectionUi
        {
            readonly ScreenRect rect;

            internal FixedRegionUi(ScreenRect rect)
            {
                this.rect = rect;
            }

            public void SelectRegion(ScreenRect b, Action<ScreenRect?, Exception> c)
            {
                c(rect, null);
            }

            public void PickWindow(IReadOnlyList<CaptureWindowInfo> w, Action<long?> c)
            {
                c(null);
            }

            public void Cancel() { }
        }

        sealed class Rig : IDisposable
        {
            internal ManualDispatcher Dispatcher = new ManualDispatcher();
            internal FixtureBackend Backend = new FixtureBackend();
            internal FixtureHotkeys Hotkeys = new FixtureHotkeys();
            internal MemoryBoard Board = new MemoryBoard();
            internal CaptureService Service;
            internal List<CaptureCompletedEventArgs> Done = new List<CaptureCompletedEventArgs>();
            internal List<CaptureFailureEventArgs> Failures = new List<CaptureFailureEventArgs>();
            internal string Root;

            internal Rig(
                string root,
                CaptureSettings settings,
                ICaptureBackend backend = null,
                ManualDispatcher dispatcher = null
            )
            {
                if (dispatcher != null)
                    Dispatcher = dispatcher;
                Root = root;
                Directory.CreateDirectory(root);
                Service = new CaptureService(
                    new CaptureServiceConfig
                    {
                        LibraryDirectory = Path.Combine(root, "library"),
                        Settings = settings,
                        Clipboard = Board,
                        Dispatcher = Dispatcher,
                        SelectionUi = new NoUi(),
                        Backend = backend ?? Backend,
                        Hotkeys = Hotkeys,
                    }
                );
                Service.Completed += delegate(object s, CaptureCompletedEventArgs e)
                {
                    Done.Add(e);
                };
                Service.Failed += delegate(object s, CaptureFailureEventArgs e)
                {
                    Failures.Add(e);
                };
            }

            internal bool Wait(int doneCount, int failCount = 0)
            {
                return Dispatcher.Pump(
                    delegate
                    {
                        return Done.Count >= doneCount && Failures.Count >= failCount && Service.PendingCount == 0;
                    },
                    10000
                );
            }

            public void Dispose()
            {
                Service.Dispose();
            }
        }

        sealed class NoUi : ICaptureSelectionUi
        {
            internal int Calls;

            public void SelectRegion(ScreenRect b, Action<ScreenRect?, Exception> c)
            {
                Calls++;
                c(null, null);
            }

            public void PickWindow(IReadOnlyList<CaptureWindowInfo> w, Action<long?> c)
            {
                Calls++;
                c(null);
            }

            public void Cancel() { }
        }

        // 실제 화면 대신 명령/파이프/파일 경계만 대체한다. 구 경로는 선택 뒤 B, 새 경로는 고정한 A를 돌려준다.
        static (string helper, string runtime, string log) RegionHelper(string root, string mode = "ok")
        {
            if (!OperatingSystem.IsMacOS())
                throw new PlatformNotSupportedException();
            Directory.CreateDirectory(root);
            string runtime = Path.Combine(root, "runtime"),
                helper = Path.Combine(root, "region-helper"),
                log = Path.Combine(root, "calls");
            Directory.CreateDirectory(runtime);
            File.WriteAllText(
                helper,
                """
#!/usr/bin/python3
import sys,json,os,struct,uuid,time
args=sys.argv[1:];command=args[0];root=os.path.dirname(__file__);mode=@@MODE@@
with open(os.path.join(root,'calls'),'a') as f:f.write(command+'\n')
def opt(k):return args[args.index(k)+1]
def mark(name,value='yes'):
 with open(os.path.join(root,name),'w') as f:f.write(value)
def raw(path,value):
 with open(path,'wb') as f:f.write(struct.pack('<ii',4,3)+bytes([value,0,0,255])*12)
 os.chmod(path,0o600)
if command=='select-region':print(json.dumps(dict(x=0,y=0,w=4,h=3)));sys.exit(0)
if command=='capture':raw(opt('--out'),222);sys.exit(0)
assert command=='region-capture'
nonce=opt('--nonce');sid=str(uuid.uuid4());base=dict(schema=1,nonce=nonce,snapshotId=sid)
mark('outpath',opt('--out'))
if mode in ('cancel-early','permission-early'):
 os.close(1);time.sleep(.1);sys.exit(13 if mode=='cancel-early' else 10)
def send(**kw):print(json.dumps(dict(base,**kw)),flush=True)
plan=dict(status='plan',snapshotBytes=48,reservationBytes=8388752,screens=[dict(displayId=1,frame=dict(x=0,y=0,w=4,h=3),width=4,height=3,scale=1)])
if mode=='bad-nonce':base['nonce']=str(uuid.uuid4())
if mode=='bad-schema':base['schema']=2
if mode=='bad-reservation':plan['reservationBytes']=1
if mode=='huge-screen':plan['screens'][0]['width']=12001
if mode=='bad-scale':plan['screens'][0]['scale']=0
if mode=='bad-pixel-scale':plan['screens'][0]['scale']=2
if mode=='bad-frame':plan['screens'][0]['frame']['w']=-1
if mode=='retina-negative':plan['screens'][0].update(frame=dict(x=-120,y=-40,w=2,h=1.5),scale=2)
if mode=='screen-count':plan['screens']*=17
if mode=='duplicate-display':plan['screens']*=2
if mode=='overflow':plan['snapshotBytes']=9223372036854775807
if mode=='huge-line':print('x'*65537,flush=True);sys.exit(0)
if mode=='duplicate-field':print(json.dumps(dict(base,**plan))[:-1]+',"nonce":"different"}',flush=True);sys.exit(0)
if mode=='unterminated':sys.stdout.write(json.dumps(dict(base,**plan)));sys.stdout.flush();sys.exit(0)
send(**plan);mark('plan-sent')
if mode=='exit-plan':sys.exit(12)
ack=json.loads(sys.stdin.readline());assert ack==dict(base,status='admitted',reservationBytes=8388752)
mark('admitted')
if mode=='hold':
 while not os.path.exists(os.path.join(root,'proceed')):time.sleep(.01)
clock='mach_continuous_time'
if mode=='bad-snapshot':base['snapshotId']=str(uuid.uuid4())
send(status='frozen',clockDomain=clock,timings=dict(snapshotReadyTicks=10,timebaseNumer=@@NUMER@@,timebaseDenom=@@DENOM@@))
if mode=='duplicate-frozen':send(status='frozen',clockDomain=clock,timings={})
path=opt('--out');raw(path,17)
if mode=='partial':
 with open(path,'wb') as f:f.write(b'abcd')
if mode=='trailing':
 with open(path,'ab') as f:f.write(b'X')
if mode=='wrong-header':
 with open(path,'r+b') as f:f.write(struct.pack('<ii',3,4))
if mode=='bad-permissions':os.chmod(path,0o644)
if mode=='residue':
 with open(os.path.join(os.path.dirname(path),'.partial'),'w') as f:f.write('partial')
if mode=='symlink':
 os.unlink(path);os.symlink(os.path.join(root,'sentinel'),path)
if mode=='fifo':
 os.unlink(path);os.mkfifo(path,0o600)
result=dict(status='pass',drawnSnapshotId=sid,width=4,height=3,rawBytes=56,selectedDisplayId=1,sourceRectPixels=dict(x=0,y=0,w=4,h=3),clockDomain=clock,timings=dict(mouseUpHandledTicks=20,cropReadyTicks=21,timebaseNumer=@@NUMER@@,timebaseDenom=@@DENOM@@))
if mode=='wrong-drawn':result['drawnSnapshotId']=str(uuid.uuid4())
if mode=='bad-display':result['selectedDisplayId']=2
if mode=='bad-crop':result['sourceRectPixels']['x']=1
if mode=='bad-rawbytes':result['rawBytes']=55
if mode=='bad-clock':result['clockDomain']='uptime'
send(**result)
if mode=='extra-line':send(**result)
if mode=='exit-pass':sys.exit(12)
""".Replace("@@MODE@@", JsonSerializer.Serialize(mode)).Replace(
                    "@@NUMER@@",
                    CaptureClock.Numer.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ).Replace("@@DENOM@@", CaptureClock.Denom.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    + "\n"
            );
            File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(root, "sentinel"), "own sentinel remains unchanged");
            string hash;
            using (FileStream input = File.OpenRead(helper))
                hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)).ToLowerInvariant();
            File.WriteAllText(
                Path.Combine(root, "capture-cursor-contract.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        schema = 1,
                        status = "pass",
                        contract = "mac-region-cursor-v2",
                        frozenRegionContract = "mac-region-freeze-v1",
                        helperSHA256 = hash,
                    }
                )
            );
            return (helper, runtime, log);
        }

        public static string Run(string isolatedRoot)
        {
            if (String.IsNullOrWhiteSpace(isolatedRoot))
                throw new ArgumentException("격리 검증 폴더가 필요합니다.");
            string root = Path.GetFullPath(isolatedRoot);
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new IOException("검증 폴더는 비어 있어야 합니다: " + root);
            Directory.CreateDirectory(root);
            Results r = new Results();
            int case_ = 0;
            List<CapturePipelineTiming> pipelineTimings = new List<CapturePipelineTiming>();
            List<CaptureRequestTiming> frozenTimings = new List<CaptureRequestTiming>();
            Func<string> dir = delegate
            {
                return Path.Combine(root, "case" + (++case_));
            };

            r.Check(
                "P1 보관 PNG: 고엔트로피 작업 중 병행 UI 예약 거절·Dispose까지 버퍼 예약 유지",
                delegate
                {
                    // 2MiB 실제 fixture와 큰 논리 카운터만 사용한다. 수백 MiB 문서/경쟁 배열을 만들지 않는다.
                    const long n = 2 * 1024 * 1024;
                    byte[] pixels = new byte[n];
                    uint state = 0x91a2b3c4;
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        state ^= state << 13;
                        state ^= state >> 17;
                        state ^= state << 5;
                        pixels[i] = (byte)state;
                        pixels[i + 1] = (byte)(state >> 8);
                        pixels[i + 2] = (byte)(state >> 16);
                        pixels[i + 3] = 255;
                    }
                    Raster image = Raster.Own(1024, 512, pixels);
                    foreach (string mode in new[] { "success", "failure", "dispose" })
                    {
                        long before = Document.WorkspaceBytes,
                            external = Document.ExternalRetainedBytes;
                        string own = dir();
                        FixtureBackend backend = new FixtureBackend { ReservationBytes = n, OverrideImage = image };
                        using Rig rig = new Rig(own, new CaptureSettings(), backend);
                        object storeGate = typeof(CaptureLibrary)
                            .GetField(
                                "gate",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                            )
                            .GetValue(rig.Service.Library);
                        if (mode == "failure")
                            File.WriteAllText(Path.Combine(own, "library"), "own denied archive");
                        bool competitorAdmitted = false;
                        long workingObserved = 0,
                            afterDispose = 0;
                        bool entered = false;
                        try
                        {
                            Document.ExternalRetainedBytes =
                                ImageLimits.MaxWorkspaceBytes - (before - external) - n - 8 * 1024 * 1024;
                            Monitor.Enter(storeGate);
                            entered = true;
                            rig.Service.Request(CaptureKind.Region);
                            Assert(
                                rig.Dispatcher.Pump(
                                    () => backend.Seen.Count == 1 && backend.Seen[0].Timing.StoreStart != 0,
                                    10000
                                ),
                                "보관 인코딩/파일 작업 대기"
                            );
                            workingObserved =
                                Document.WorkspaceBytes - Document.ExternalRetainedBytes - (before - external);
                            try
                            {
                                Document.AcquireTransient(4 * 1024 * 1024);
                                competitorAdmitted = true;
                            }
                            catch (InvalidDataException error) when (ImageLimits.IsWorkspaceLimit(error)) { }
                            finally
                            {
                                if (competitorAdmitted)
                                    Document.ReleaseTransient(4 * 1024 * 1024);
                            }
                            if (mode == "dispose")
                            {
                                rig.Service.Dispose();
                                afterDispose =
                                    Document.WorkspaceBytes - Document.ExternalRetainedBytes - (before - external);
                            }
                            Monitor.Exit(storeGate);
                            entered = false;
                            Assert(
                                rig.Dispatcher.Pump(
                                    () => backend.Seen[0].ReservedBytes == 0 && rig.Service.PendingCount == 0,
                                    10000
                                ),
                                "보관/원본 예약 최종 반환"
                            );
                            Assert(
                                !competitorAdmitted && workingObserved >= 3 * n,
                                "PNG 버퍼가 계상되지 않아 병행 UI 4MiB를 잘못 허용함: " + workingObserved
                            );
                            if (mode == "dispose")
                                Assert(
                                    afterDispose == workingObserved
                                        && rig.Done.Count == 0
                                        && Directory.GetFiles(Path.Combine(own, "library"), "*.png").Length == 1,
                                    "Dispose 중 조기 반환 또는 이미 얻은 원본 보관 누락"
                                );
                            else if (mode == "failure")
                                Assert(
                                    rig.Done.Count == 1
                                        && !rig.Done[0].LibraryIndexed
                                        && rig.Done[0].Image.Same(image)
                                        && rig.Done[0].Warnings.Length > 0,
                                    "보관 실패 원본/경고 누락"
                                );
                            else
                            {
                                string png = Directory.GetFiles(Path.Combine(own, "library"), "*.png").Single();
                                Assert(
                                    new FileInfo(png).Length > n / 2
                                        && PngCodec.Decode(File.ReadAllBytes(png)).Same(image),
                                    "고엔트로피 PNG 원픽셀 왕복"
                                );
                            }
                        }
                        finally
                        {
                            if (entered)
                                Monitor.Exit(storeGate);
                            Document.ExternalRetainedBytes = external;
                        }
                        Assert(Document.WorkspaceBytes == before, "작업/원본 예약 누수: " + mode);
                    }
                }
            );
            r.Check(
                "P1 보관 입장 거절: 무예약 PNG fallback 없이 원본·경고·탭 복구 전달",
                delegate
                {
                    long before = Document.WorkspaceBytes,
                        external = Document.ExternalRetainedBytes;
                    FixtureBackend backend = new FixtureBackend { ReservationBytes = 48 };
                    using Rig rig = new Rig(dir(), new CaptureSettings { AutoCopy = true }, backend);
                    try
                    {
                        Document.ExternalRetainedBytes =
                            ImageLimits.MaxWorkspaceBytes - (before - external) - 48 - 4096;
                        rig.Service.Request(CaptureKind.Region);
                        Assert(rig.Wait(1), "거절 뒤 원본 결과 대기");
                        Assert(
                            !rig.Done[0].LibraryIndexed
                                && rig.Done[0].RecoveryPath == null
                                && rig.Done[0].Image.Same(FixtureBackend.Image(1))
                                && rig.Done[0].Warnings.Any(x => x.Contains("메모리")),
                            "PNG 예약 거절을 무예약 보관/원본 누락으로 처리함"
                        );
                        Assert(!Directory.Exists(Path.Combine(rig.Root, "library")), "예약 없이 PNG/목록을 씀");
                        Assert(backend.Seen[0].ReservedBytes == 0, "거절 뒤 출력 예약 누수");
                    }
                    finally
                    {
                        Document.ExternalRetainedBytes = external;
                    }
                    Assert(Document.WorkspaceBytes == before, "거절 뒤 논리 예약 누수");
                }
            );
            r.Check(
                "P1 지연 UI 입장 전 Dispose: PNG 증액·재입장·worker 보관 없음",
                delegate
                {
                    long before = Document.WorkspaceBytes;
                    FixtureBackend backend = new FixtureBackend { ReservationBytes = 48 };
                    using Rig rig = new Rig(dir(), new CaptureSettings(), backend);
                    rig.Service.Request(CaptureKind.Region);
                    Assert(rig.Dispatcher.PumpOne(), "backend 진입");
                    Assert(SpinWait.SpinUntil(() => rig.Dispatcher.Pending > 0, 10000), "이미지 완료 뒤 UI 입장 보류");
                    CaptureRequest request = backend.Seen.Single();
                    Assert(request.Timing.StoreAdmission == 0, "UI 처리 전 보관 예약");
                    rig.Service.Dispose();
                    Assert(SpinWait.SpinUntil(() => request.ReservedBytes == 0, 10000), "마지막 backend 참조 반환");
                    rig.Dispatcher.Pump(() => true, 1000);
                    Assert(
                        Document.WorkspaceBytes == before
                            && request.Timing.StoreAdmission == 0
                            && request.Timing.StoreStart == 0
                            && rig.Done.Count == 0
                            && !Directory.Exists(Path.Combine(rig.Root, "library")),
                        "Dispose 뒤 늦은 예약/저장/결과 게시"
                    );
                }
            );

            if (OperatingSystem.IsMacOS())
                foreach (string mode in new[] { "ok", "retina-negative" })
                    r.Check(
                        "Mac 고정 영역: 선택 뒤 B로 바뀌어도 A 원본·단일 요청 helper " + mode,
                        delegate
                        {
                            var fixture = RegionHelper(dir(), mode);
                            ManualDispatcher dispatcher = new ManualDispatcher();
                            using MacCaptureBackend backend = new MacCaptureBackend(
                                dispatcher,
                                fixture.helper,
                                fixture.runtime
                            );
                            Raster image = null;
                            Exception failure = null;
                            bool done = false,
                                cancelled = false;
                            CaptureRequest request = new CaptureRequest
                            {
                                Kind = CaptureKind.Region,
                                Settings = new CaptureSettings(),
                            };
                            try
                            {
                                backend.Begin(request, new NoUi(), (i, e, c) =>
                                {
                                    image = i;
                                    failure = e;
                                    cancelled = c;
                                    done = true;
                                });
                                Assert(dispatcher.Pump(() => Volatile.Read(ref done), 10000), "고정 영역 완료 대기");
                                Assert(failure == null && !cancelled && image != null, "고정 영역 실패: " + failure);
                                Assert(
                                    image.W == 4 && image.H == 3 && image.Data[0] == 17,
                                    "선택 당시 A(17)가 아니라 선택 뒤 B(222)를 받음: " + image.Data[0]
                                );
                                Assert(
                                    File.ReadAllLines(fixture.log).SequenceEqual(new[] { "region-capture" }),
                                    "영역 선택 뒤 새 capture를 호출함"
                                );
                                Assert(request.ReservedBytes == 48, "native 종료 뒤 출력 바이트로 예약 축소 누락");
                                frozenTimings.Add(request.Timing);
                            }
                            finally
                            {
                                request.ReleaseResources();
                            }
                            Assert(request.ReservedBytes == 0, "요청 예약 반환 누락");
                        }
                    );
            if (OperatingSystem.IsMacOS())
                foreach (
                    string mode in new[]
                    {
                        "bad-nonce",
                        "bad-schema",
                        "bad-reservation",
                        "huge-screen",
                        "bad-scale",
                        "bad-pixel-scale",
                        "bad-frame",
                        "screen-count",
                        "duplicate-display",
                        "overflow",
                        "huge-line",
                        "duplicate-field",
                        "unterminated",
                        "bad-snapshot",
                        "duplicate-frozen",
                        "partial",
                        "trailing",
                        "wrong-header",
                        "bad-permissions",
                        "residue",
                        "symlink",
                        "fifo",
                        "wrong-drawn",
                        "bad-display",
                        "bad-crop",
                        "bad-rawbytes",
                        "bad-clock",
                        "extra-line",
                        "exit-pass",
                    }
                )
                    r.Check(
                        "Mac 고정 영역 잘못된 응답 거절·예약/파일 회수: " + mode,
                        delegate
                        {
                            string own = dir();
                            var fixture = RegionHelper(own, mode);
                            ManualDispatcher dispatcher = new ManualDispatcher();
                            using MacCaptureBackend backend = new MacCaptureBackend(
                                dispatcher,
                                fixture.helper,
                                fixture.runtime
                            );
                            CaptureRequest request = new CaptureRequest
                            {
                                Kind = CaptureKind.Region,
                                Settings = new CaptureSettings(),
                            };
                            long before = Document.WorkspaceBytes;
                            Raster image = null;
                            Exception failure = null;
                            int callbacks = 0;
                            try
                            {
                                backend.Begin(request, new NoUi(), (i, e, c) =>
                                {
                                    image = i;
                                    failure = e;
                                    Interlocked.Increment(ref callbacks);
                                });
                                Assert(
                                    dispatcher.Pump(() => Volatile.Read(ref callbacks) > 0, 10000),
                                    "잘못된 응답 대기"
                                );
                                Assert(
                                    callbacks == 1 && image == null && failure != null,
                                    "잘못된 응답을 성공으로 허용함: " + mode
                                );
                                string output = File.ReadAllText(Path.Combine(own, "outpath"));
                                Assert(!Directory.Exists(Path.GetDirectoryName(output)), "private 임시 폴더 잔재");
                                Assert(
                                    File.ReadAllText(Path.Combine(own, "sentinel")) == "own sentinel remains unchanged",
                                    "symlink 외부 대상 변경"
                                );
                                Assert(
                                    File.ReadAllLines(fixture.log).SequenceEqual(new[] { "region-capture" }),
                                    "오류 뒤 늦은 재촬영 fallback"
                                );
                            }
                            finally
                            {
                                request.ReleaseResources();
                            }
                            Assert(
                                request.ReservedBytes == 0 && Document.WorkspaceBytes == before,
                                "실패 뒤 예약 누수"
                            );
                        }
                    );
            r.Check(
                "캡처 예약 수명: owner 폐기·native/encoder 참조·출력 축소·중복 반환",
                delegate
                {
                    long before = Document.WorkspaceBytes;
                    CaptureRequest request = new CaptureRequest();
                    Assert(request.TryReserve(8388752, out IDisposable native), "입장 실패");
                    IDisposable encoder = request.HoldResources();
                    request.ReleaseResources();
                    request.ReleaseResources();
                    Assert(Document.WorkspaceBytes == before + 8388752, "작업 중 owner 폐기로 조기 반환");
                    request.ResizeReservation(48);
                    Assert(Document.WorkspaceBytes == before + 48, "native 종료 뒤 출력 축소");
                    native.Dispose();
                    native.Dispose();
                    Assert(Document.WorkspaceBytes == before + 48, "인코더 완료 전 조기 반환");
                    encoder.Dispose();
                    encoder.Dispose();
                    Assert(Document.WorkspaceBytes == before, "마지막 작업 참조 반환 누락");
                    Assert(!request.TryReserve(1024, out _), "폐기 뒤 늦은 예약 허용");
                }
            );
            r.Check(
                "캡처 예약 서비스 수명: 중복 callback·Store 실패·Deliver 예외에도 한 번 반환",
                delegate
                {
                    foreach (
                        string mode in new[]
                        {
                            "duplicate",
                            "store-fail",
                            "deliver-throw",
                            "backend-fail",
                            "backend-cancel",
                        }
                    )
                    {
                        string own = dir();
                        long before = Document.WorkspaceBytes;
                        FixtureBackend backend = new FixtureBackend
                        {
                            ReservationBytes = 1024,
                            DuplicateCallback = mode == "duplicate",
                            CancelNext = mode == "backend-cancel",
                        };
                        if (mode == "backend-fail")
                            backend.FailWhen = _ => new IOException("own backend failure");
                        using Rig rig = new Rig(own, new CaptureSettings(), backend);
                        if (mode == "store-fail")
                            File.WriteAllText(Path.Combine(own, "library"), "own store denial");
                        if (mode == "deliver-throw")
                            rig.Service.Completed += (_, _) =>
                                throw new InvalidOperationException("own deliver failure");
                        rig.Service.Request(CaptureKind.Region);
                        bool threw = false;
                        try
                        {
                            Assert(
                                rig.Wait(
                                    mode.StartsWith("backend-", StringComparison.Ordinal) ? 0 : 1,
                                    mode.StartsWith("backend-", StringComparison.Ordinal) ? 1 : 0
                                ),
                                "서비스 수명 대기: " + mode
                            );
                        }
                        catch (InvalidOperationException error) when (error.Message == "own deliver failure")
                        {
                            threw = true;
                        }
                        Assert(threw == (mode == "deliver-throw"), "이벤트 실패 경로");
                        Assert(
                            rig.Dispatcher.Pump(() => Document.WorkspaceBytes == before, 10000),
                            "native/처리 참조 반환 대기"
                        );
                        Assert(
                            backend.Seen[0].ReservedBytes == 0 && rig.Service.PendingCount == 0,
                            "실패/중복 뒤 예약 또는 active 누수: " + mode
                        );
                        if (mode == "duplicate")
                            Assert(rig.Done.Count == 1 && rig.Service.Library.Records.Length == 1, "중복 결과 게시");
                        if (mode == "store-fail")
                            Assert(
                                !rig.Done[0].LibraryIndexed
                                    && rig.Done[0].Image != null
                                    && rig.Done[0].Warnings.Length > 0,
                                "보관 실패 원본/경고 누락"
                            );
                        if (rig.Done.Count > 0)
                            Assert(
                                rig.Done[0].RequestTiming != null
                                    && rig.Done[0].RequestTiming.BackendBegin >= rig.Done[0].RequestTiming.Enqueued
                                    && rig.Done[0].RequestTiming.UiDeliverEnd
                                        >= rig.Done[0].RequestTiming.UiDeliverStart,
                                "요청 계측 누락"
                            );
                    }
                }
            );
            if (OperatingSystem.IsMacOS())
                r.Check(
                    "Mac 고정 영역 입장 거절: 전역 논리 예산과 ACK 이전 종료",
                    delegate
                    {
                        string own = dir();
                        var fixture = RegionHelper(own);
                        ManualDispatcher dispatcher = new ManualDispatcher();
                        using MacCaptureBackend backend = new MacCaptureBackend(
                            dispatcher,
                            fixture.helper,
                            fixture.runtime
                        );
                        CaptureRequest request = new CaptureRequest
                        {
                            Kind = CaptureKind.Region,
                            Settings = new CaptureSettings(),
                        };
                        long external = Document.ExternalRetainedBytes;
                        bool done = false;
                        Exception failure = null;
                        try
                        {
                            Document.ExternalRetainedBytes =
                                ImageLimits.MaxWorkspaceBytes - (Document.WorkspaceBytes - external) - 4096;
                            backend.Begin(request, new NoUi(), (i, e, c) =>
                            {
                                failure = e;
                                done = true;
                            });
                            Assert(dispatcher.Pump(() => Volatile.Read(ref done), 10000), "입장 거절 완료");
                            Assert(
                                failure is InvalidDataException
                                    && request.ReservedBytes == 0
                                    && !File.Exists(Path.Combine(own, "admitted")),
                                "메모리 부족인데 SCK 입장 ACK 전달"
                            );
                        }
                        finally
                        {
                            request.ReleaseResources();
                            Document.ExternalRetainedBytes = external;
                        }
                    }
                );
            if (OperatingSystem.IsMacOS())
                foreach (string mode in new[] { "cancel-early", "permission-early" })
                    r.Check(
                        "Mac helper EOF 뒤 종료 코드 분류: " + mode,
                        delegate
                        {
                            string own = dir();
                            var fixture = RegionHelper(own, mode);
                            ManualDispatcher dispatcher = new ManualDispatcher();
                            using MacCaptureBackend backend = new MacCaptureBackend(
                                dispatcher,
                                fixture.helper,
                                fixture.runtime
                            );
                            CaptureRequest request = new CaptureRequest
                            {
                                Kind = CaptureKind.Region,
                                Settings = new CaptureSettings(),
                            };
                            bool done = false,
                                cancelled = false;
                            Exception failure = null;
                            try
                            {
                                backend.Begin(request, new NoUi(), (i, e, c) =>
                                {
                                    failure = e;
                                    cancelled = c;
                                    done = true;
                                });
                                Assert(dispatcher.Pump(() => Volatile.Read(ref done), 10000), "종료 코드 완료 대기");
                                Assert(
                                    mode == "cancel-early"
                                        ? cancelled && failure == null
                                        : !cancelled
                                            && failure is InvalidOperationException
                                            && failure.Message.Contains("권한"),
                                    "EOF를 취소/권한 종료 코드 대신 일반 프로토콜 오류로 표시함: " + failure
                                );
                            }
                            finally
                            {
                                request.ReleaseResources();
                            }
                        }
                    );
            if (OperatingSystem.IsMacOS())
                foreach (bool exitBeforeAdmission in new[] { false, true })
                    r.Check(
                        "Mac 늦은 UI 입장: "
                            + (exitBeforeAdmission ? "helper 선종료" : "Cancel/Dispose")
                            + " 뒤 예약·이력 변경 없음",
                        delegate
                        {
                            string own = dir();
                            var fixture = RegionHelper(own, exitBeforeAdmission ? "exit-plan" : "ok");
                            ManualDispatcher dispatcher = new ManualDispatcher();
                            using MacCaptureBackend backend = new MacCaptureBackend(
                                dispatcher,
                                fixture.helper,
                                fixture.runtime
                            );
                            CaptureRequest request = new CaptureRequest
                            {
                                Kind = CaptureKind.Region,
                                Settings = new CaptureSettings(),
                            };
                            long before = Document.WorkspaceBytes;
                            int callbacks = 0;
                            bool cancelled = false;
                            Exception failure = null;
                            backend.Begin(request, new NoUi(), (i, e, c) =>
                            {
                                failure = e;
                                cancelled = c;
                                Interlocked.Increment(ref callbacks);
                            });
                            Assert(
                                SpinWait.SpinUntil(
                                    () => dispatcher.Pending > 0 || Volatile.Read(ref callbacks) > 0,
                                    10000
                                ),
                                "UI 입장 대기까지 도착"
                            );
                            if (!exitBeforeAdmission)
                            {
                                backend.Cancel();
                                backend.Dispose();
                                request.ReleaseResources();
                            }
                            Assert(
                                SpinWait.SpinUntil(() => Volatile.Read(ref callbacks) > 0, 10000),
                                "UI 펌프 없이 종료 통지"
                            );
                            Assert(exitBeforeAdmission ? failure != null : cancelled, "취소 또는 helper 실패 누락");
                            dispatcher.Pump(() => true, 1000);
                            request.ReleaseResources();
                            Assert(
                                request.ReservedBytes == 0
                                    && Document.WorkspaceBytes == before
                                    && !File.Exists(Path.Combine(own, "admitted")),
                                "late admission으로 새 예약/ACK 생성"
                            );
                        }
                    );
            if (OperatingSystem.IsMacOS())
                r.Check(
                    "Mac native 실행 중 취소: 종료 확인 후 마지막 native 예약 반환",
                    delegate
                    {
                        string own = dir();
                        var fixture = RegionHelper(own, "hold");
                        ManualDispatcher dispatcher = new ManualDispatcher();
                        using MacCaptureBackend backend = new MacCaptureBackend(
                            dispatcher,
                            fixture.helper,
                            fixture.runtime
                        );
                        CaptureRequest request = new CaptureRequest
                        {
                            Kind = CaptureKind.Region,
                            Settings = new CaptureSettings(),
                        };
                        long before = Document.WorkspaceBytes;
                        int callbacks = 0;
                        bool cancelled = false;
                        backend.Begin(request, new NoUi(), (i, e, c) =>
                        {
                            cancelled = c;
                            Interlocked.Increment(ref callbacks);
                        });
                        Assert(
                            dispatcher.Pump(() => File.Exists(Path.Combine(own, "admitted")), 10000),
                            "native 입장 대기"
                        );
                        request.ReleaseResources();
                        Assert(Document.WorkspaceBytes == before + 8388752, "native 생존 중 owner 반환으로 조기 해제");
                        backend.Cancel();
                        Assert(
                            SpinWait.SpinUntil(() => Volatile.Read(ref callbacks) > 0, 10000) && cancelled,
                            "취소 완료 통지"
                        );
                        Assert(
                            Document.WorkspaceBytes == before && request.ReservedBytes == 0,
                            "native 종료 뒤 예약 누수"
                        );
                    }
                );
            if (OperatingSystem.IsMacOS())
                r.Check(
                    "Mac 고정 영역 서비스: 복사 중 Dispose에도 원본 보관·작업 lease 유지",
                    delegate
                    {
                        string own = dir();
                        var fixture = RegionHelper(Path.Combine(own, "helper"));
                        ManualDispatcher dispatcher = new ManualDispatcher();
                        using MacCaptureBackend backend = new MacCaptureBackend(
                            dispatcher,
                            fixture.helper,
                            fixture.runtime
                        );
                        long before = Document.WorkspaceBytes;
                        using Rig rig = new Rig(own, new CaptureSettings { AutoCopy = true }, backend, dispatcher);
                        using ManualResetEventSlim hold = new ManualResetEventSlim();
                        rig.Board.Hold = hold;
                        rig.Service.Request(CaptureKind.Region);
                        Assert(dispatcher.Pump(() => rig.Board.Concurrent == 1, 10000), "실제 관리 경로 복사 시작");
                        long reserved = Document.WorkspaceBytes;
                        Assert(reserved > before + 48, "출력/PNG 작업 lease 누락");
                        rig.Service.Dispose();
                        Assert(Document.WorkspaceBytes == reserved, "복사 실행 중 Dispose 조기 반환");
                        hold.Set();
                        Assert(
                            dispatcher.Pump(
                                () =>
                                    Document.WorkspaceBytes == before
                                    && Directory.Exists(Path.Combine(own, "library"))
                                    && Directory.GetFiles(Path.Combine(own, "library"), "*.png").Length == 1,
                                10000
                            ),
                            "복사/Store 완료 뒤 작업 예약 회수"
                        );
                        Assert(rig.Done.Count == 0 && rig.Service.PendingCount == 0, "폐기 뒤 UI 또는 다음 요청 재개");
                        Assert(
                            PngCodec
                                .Decode(File.ReadAllBytes(Directory.GetFiles(Path.Combine(own, "library"), "*.png")[0]))
                                .Data[0] == 17,
                            "폐기 중 고정 원본 보관 실패"
                        );
                    }
                );
            if (OperatingSystem.IsMacOS())
                r.Check(
                    "Mac 완료 UI 대기 중 Dispose: 큐에 남긴 Raster·예약 반환",
                    delegate
                    {
                        string own = dir();
                        var fixture = RegionHelper(Path.Combine(own, "helper"));
                        ManualDispatcher dispatcher = new ManualDispatcher();
                        using MacCaptureBackend backend = new MacCaptureBackend(
                            dispatcher,
                            fixture.helper,
                            fixture.runtime
                        );
                        long before = Document.WorkspaceBytes;
                        using Rig rig = new Rig(own, new CaptureSettings(), backend, dispatcher);
                        rig.Service.Request(CaptureKind.Region);
                        Assert(dispatcher.PumpOne(), "backend 시작");
                        Assert(SpinWait.SpinUntil(() => dispatcher.Pending > 0, 10000), "admission UI 대기");
                        dispatcher.PumpOne();
                        Assert(SpinWait.SpinUntil(() => dispatcher.Pending > 0, 10000), "결과 UI 대기");
                        rig.Service.Dispose();
                        Assert(Document.WorkspaceBytes == before, "UI 큐 drop 시 owner 예약 누수");
                        dispatcher.Pump(() => true, 1000);
                        Assert(rig.Done.Count == 0, "폐기 뒤 늦은 UI 전달");
                    }
                );

            r.Check(
                "hotkey 문자열 왕복과 거절",
                delegate
                {
                    CaptureHotkey h;
                    Assert(
                        CaptureHotkey.TryParse("Ctrl+Alt+F7", out h) && h.Modifiers == 3 && h.VirtualKey == 0x76,
                        "Ctrl+Alt+F7"
                    );
                    Assert(h.ToString(PlatformKind.Windows) == "Ctrl+Alt+F7", "표기 왕복");
                    Assert(
                        CaptureHotkey.TryParse("Command+Option+Shift+6", out h)
                            && h.Modifiers == 13
                            && h.VirtualKey == 0x36,
                        "mac 표기"
                    );
                    Assert(
                        h.ToString(PlatformKind.MacOS) == "Option+Shift+Command+6",
                        "mac 출력 " + h.ToString(PlatformKind.MacOS)
                    );
                    Assert(CaptureHotkey.TryParse("사용 안 함", out h) && !h.Enabled, "사용 안 함");
                    foreach (
                        string bad in new[]
                        {
                            "F7",
                            "Ctrl",
                            "Ctrl+Alt+",
                            "Ctrl+A+B",
                            "Ctrl+Esc",
                            "Ctrl+Alt+F13",
                            "",
                            "Ctrl++",
                        }
                    )
                        Assert(!CaptureHotkey.TryParse(bad, out h), "거절해야 함: " + bad);
                }
            );
            r.Check(
                "hotkey 검증: 중복·비어 있는 키·macOS 시스템 조합",
                delegate
                {
                    CaptureSettings s = new CaptureSettings();
                    Assert(s.ValidateHotkeys(PlatformKind.Windows).Length == 0, "기본값은 유효");
                    if (PlatformServices.Current == PlatformKind.MacOS)
                        Assert(
                            s.RegionHotkey.Modifiers == (HotkeyModifiers.Meta | HotkeyModifiers.Shift)
                                && s.RegionHotkey.VirtualKey == 0x32
                                && s.ValidateHotkeys(PlatformKind.MacOS).Length == 0,
                            "Mac 기본 영역 선택 Shift+Command+2"
                        );
                    s.WindowHotkey = s.ScreenHotkey.Snapshot();
                    Assert(s.ValidateHotkeys(PlatformKind.Windows).Length == 1, "중복");
                    s = new CaptureSettings();
                    s.RegionHotkey = new CaptureHotkey(0, 0x78);
                    Assert(s.ValidateHotkeys(PlatformKind.Windows).Length == 1, "보조 키 없음");
                    s = new CaptureSettings();
                    s.RegionHotkey = new CaptureHotkey(HotkeyModifiers.Meta | HotkeyModifiers.Shift, 0x34);
                    Assert(s.ValidateHotkeys(PlatformKind.MacOS).Length == 1, "macOS Cmd+Shift+4 거절");
                    s.RegionHotkey = new CaptureHotkey(HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x41);
                    Assert(s.ValidateHotkeys(PlatformKind.MacOS).Length == 1, "macOS 문자 키는 Cmd/Ctrl 필요");
                    s.RegionHotkey.Enabled = false;
                    Assert(s.ValidateHotkeys(PlatformKind.MacOS).Length == 0, "사용 안 함은 검사하지 않음");
                }
            );
            r.Check(
                "설정 저장소: 기존 Windows JSON 호환·손상 파일 보존",
                delegate
                {
                    string d = dir();
                    Directory.CreateDirectory(d);
                    File.WriteAllText(
                        Path.Combine(d, CaptureSettingsStore.FileName),
                        "{\"AutoCopy\":true,\"ActivateAfterCapture\":false,\"AutoSave\":true,\"AutoSaveDirectory\":\"C:\\\\x\",\"ScreenHotkey\":{\"Enabled\":true,\"Modifiers\":3,\"VirtualKey\":118},\"WindowHotkey\":{\"Enabled\":false,\"Modifiers\":0,\"VirtualKey\":0},\"RegionHotkey\":null}"
                    );
                    CaptureSettings s = CaptureSettingsStore.Load(d);
                    Assert(
                        s.AutoCopy && !s.ActivateAfterCapture && s.AutoSave && s.AutoSaveDirectory == "C:\\x",
                        "옵션이 독립적으로 읽힘"
                    );
                    Assert(
                        s.ScreenHotkey.VirtualKey == 0x76 && !s.WindowHotkey.Enabled && s.RegionHotkey != null,
                        "키 읽기와 null 보정"
                    );
                    CaptureSettingsStore.Save(d, s);
                    CaptureSettings again = CaptureSettingsStore.Load(d);
                    Assert(again.AutoCopy && again.AutoSave && again.ScreenHotkey.VirtualKey == 0x76, "왕복");
                    byte[] corrupt = Encoding.UTF8.GetBytes("{broken");
                    File.WriteAllBytes(Path.Combine(d, CaptureSettingsStore.FileName), corrupt);
                    bool threw = false;
                    try
                    {
                        CaptureSettingsStore.Load(d);
                    }
                    catch (InvalidDataException)
                    {
                        threw = true;
                    }
                    Assert(threw, "손상 파일은 예외");
                    Assert(
                        File.ReadAllBytes(Path.Combine(d, CaptureSettingsStore.FileName)).SequenceEqual(corrupt),
                        "손상 파일은 덮어쓰지 않음"
                    );
                    Assert(!Directory.EnumerateFiles(d, ".pickcanvas-*").Any(), "임시 파일 정리");
                }
            );
            r.Check(
                "PNG 코덱: 불투명·반투명 왕복, 쓰레기 입력 거절",
                delegate
                {
                    Raster opaque = FixtureBackend.Image(5);
                    Assert(PngCodec.Decode(PngCodec.Encode(opaque)).Same(opaque), "불투명 왕복");
                    byte[] alpha =
                    {
                        255,
                        0,
                        0,
                        255,
                        0,
                        128,
                        0,
                        128,
                        0,
                        0,
                        64,
                        64,
                        9,
                        17,
                        31,
                        255,
                        0,
                        0,
                        0,
                        0,
                        11,
                        22,
                        33,
                        80,
                    };
                    Raster translucent = new Raster(2, 3, alpha);
                    Raster back = PngCodec.Decode(PngCodec.Encode(translucent));
                    for (int i = 0; i < alpha.Length; i++)
                        Assert(
                            Math.Abs(back.Data[i] - alpha[i]) <= 2
                                || (i / 4 == 4 && i % 4 < 3 && alpha[i + (3 - i % 4)] == 0),
                            "반투명 픽셀 " + i
                        );
                    bool threw = false;
                    try
                    {
                        PngCodec.Decode(new byte[] { 1, 2, 3 });
                    }
                    catch (InvalidDataException)
                    {
                        threw = true;
                    }
                    Assert(threw, "쓰레기 거절");
                    byte[] truncated = PngCodec.Encode(opaque);
                    Array.Resize(ref truncated, truncated.Length / 2);
                    threw = false;
                    try
                    {
                        PngCodec.Decode(truncated);
                    }
                    catch (Exception)
                    {
                        threw = true;
                    }
                    Assert(threw, "잘린 PNG 거절");
                }
            );
            r.Check(
                "보관소: 기존 Windows index.json 로드·이름 변경·삭제",
                delegate
                {
                    string d = dir();
                    Directory.CreateDirectory(d);
                    string id = Guid.NewGuid().ToString("D"),
                        id2 = Guid.NewGuid().ToString("D");
                    Raster image = FixtureBackend.Image(2);
                    File.WriteAllBytes(Path.Combine(d, id + ".png"), PngCodec.Encode(image));
                    File.WriteAllBytes(Path.Combine(d, id2 + ".png"), PngCodec.Encode(FixtureBackend.Image(3)));
                    File.WriteAllText(
                        Path.Combine(d, "index.json"),
                        "[{\"CreatedUtc\":\"2026-10-16T00:00:00.0000000Z\",\"Height\":3,\"Id\":\""
                            + id
                            + "\",\"SavedPath\":null,\"Title\":\"예전 캡처\",\"Width\":4},{\"CreatedUtc\":\"2026-10-16T00:00:01.0000000Z\",\"Height\":3,\"Id\":\""
                            + id2
                            + "\",\"SavedPath\":null,\"Title\":\"둘째\",\"Width\":4}]"
                    );
                    CaptureLibrary library = new CaptureLibrary(d);
                    Assert(library.Records.Length == 2 && library.Records[0].Title == "예전 캡처", "기존 index");
                    Assert(library.LoadImage(library.Records[0]).Same(image), "이미지 로드");
                    library.Rename(id, "새 이름");
                    Assert(new CaptureLibrary(d).Records[0].Title == "새 이름", "이름 변경 유지");
                    bool threw = false;
                    try
                    {
                        library.RemoveMany(new[] { "../x" });
                    }
                    catch (ArgumentException)
                    {
                        threw = true;
                    }
                    Assert(threw, "UUID 아닌 ID 거절");
                    Assert(
                        library.RemoveMany(new[] { id }).Length == 0
                            && !File.Exists(Path.Combine(d, id + ".png"))
                            && File.Exists(Path.Combine(d, id2 + ".png")),
                        "삭제는 대상만"
                    );
                    Assert(new CaptureLibrary(d).Records.Length == 1, "삭제 유지");
                }
            );
            r.Check(
                "보관소: 손상된 index는 덮어쓰지 않고 새 PNG는 보존",
                delegate
                {
                    string d = dir();
                    Directory.CreateDirectory(Path.Combine(d, "library"));
                    byte[] bad = Encoding.UTF8.GetBytes("[not json");
                    File.WriteAllBytes(Path.Combine(d, "library", "index.json"), bad);
                    using (Rig rig = new Rig(d, new CaptureSettings()))
                    {
                        Assert(rig.Service.Request(CaptureKind.Screen), "요청");
                        Assert(rig.Wait(1), "완료");
                        CaptureCompletedEventArgs e = rig.Done[0];
                        Assert(
                            !e.LibraryIndexed && e.Warnings.Any(w => w.Contains("캡처 보관 실패")),
                            "보관 실패 경고"
                        );
                        Assert(
                            e.RecoveryPath != null
                                && File.Exists(e.RecoveryPath)
                                && PngCodec.Decode(File.ReadAllBytes(e.RecoveryPath)).Same(e.Image),
                            "PNG는 보존"
                        );
                        Assert(
                            File.ReadAllBytes(Path.Combine(d, "library", "index.json")).SequenceEqual(bad),
                            "손상 index 불변"
                        );
                    }
                }
            );
            r.Check(
                "옵션 독립: 복사·저장·활성화 각각",
                delegate
                {
                    foreach (int mask in new[] { 0, 1, 2, 4, 3, 5, 6, 7 })
                    {
                        string d = dir();
                        string save = Path.Combine(d, "save");
                        Directory.CreateDirectory(save);
                        CaptureSettings s = new CaptureSettings
                        {
                            AutoCopy = (mask & 1) != 0,
                            AutoSave = (mask & 2) != 0,
                            ActivateAfterCapture = (mask & 4) != 0,
                            AutoSaveDirectory = save,
                        };
                        using (Rig rig = new Rig(d, s))
                        {
                            rig.Service.Request(CaptureKind.Screen);
                            Assert(rig.Wait(1), "완료 mask " + mask);
                            CaptureCompletedEventArgs e = rig.Done[0];
                            Assert((rig.Board.Sets.Count == 1) == ((mask & 1) != 0), "복사 mask " + mask);
                            Assert(
                                Directory.GetFiles(save, "*.png").Length == ((mask & 2) != 0 ? 1 : 0),
                                "자동 저장 mask " + mask
                            );
                            Assert(e.ActivateRequested == ((mask & 4) != 0), "활성화 요청 mask " + mask);
                            Assert(
                                e.LibraryIndexed && rig.Service.Library.Records.Length == 1,
                                "보관은 항상 수행 mask " + mask
                            );
                            Assert(rig.Backend.ActivateCalls == 0, "서비스는 창을 활성화하지 않음");
                        }
                    }
                }
            );
            r.Check(
                "붙여넣기 우선: 복사 실제 완료 전 보관 미시작·취소/실패 뒤 보존",
                delegate
                {
                    using ManualResetEventSlim release = new ManualResetEventSlim(false);
                    string own = dir(),
                        save = Path.Combine(own, "auto");
                    Directory.CreateDirectory(save);
                    using Rig rig = new Rig(
                        own,
                        new CaptureSettings
                        {
                            AutoCopy = true,
                            AutoSave = true,
                            AutoSaveDirectory = save,
                        }
                    );
                    rig.Board.Hold = release;
                    int starts = 0;
                    rig.Board.OnStart = () =>
                    {
                        starts++;
                        Assert(
                            !Directory.Exists(Path.Combine(own, "library")) && !Directory.EnumerateFiles(save).Any(),
                            "보관/자동 저장이 복사 시작보다 앞섰습니다."
                        );
                    };
                    try
                    {
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(rig.Dispatcher.Pump(() => rig.Board.Concurrent == 1, 5000), "자체 복사 시작 대기");
                        Assert(
                            starts == 1 && rig.Done.Count == 0 && !Directory.Exists(Path.Combine(own, "library")),
                            "복사 대기 중 저장/완료가 시작됐습니다."
                        );
                        rig.Service.CancelPending();
                        Assert(rig.Service.PendingCount == 1, "진행 중 복사는 유지하고 대기 요청만 취소해야 합니다.");
                    }
                    finally
                    {
                        release.Set();
                    }
                    Assert(
                        rig.Wait(1) && rig.Backend.Counter == 1 && rig.Board.Sets.Count == 1,
                        "취소 뒤 활성 요청 완료/다음 요청 차단 실패"
                    );
                    CapturePipelineTiming timing = rig.Service.LastTiming;
                    pipelineTimings.Add(timing);
                    Assert(
                        timing.CopySucceeded
                            && timing.CopyReadyMs >= timing.CopyStartMs
                            && timing.StoreStartMs >= timing.CopyReadyMs
                            && timing.StoreDoneMs >= timing.StoreStartMs
                            && timing.CompletedMs >= timing.StoreDoneMs,
                        "복사/보관/완료 시각 순서가 다릅니다."
                    );
                    rig.Board.Hold = null;
                    rig.Board.OnStart = null;
                    rig.Board.CancelAsync = true;
                    rig.Service.Request(CaptureKind.Screen);
                    Assert(rig.Wait(2), "취소된 복사 후 보관 대기");
                    Assert(
                        rig.Done[1].LibraryIndexed
                            && rig.Done[1].Warnings.Any(x => x.Contains("자동 복사 실패"))
                            && !rig.Service.LastTiming.CopySucceeded,
                        "복사 취소가 캡처 보존/경고를 잃었습니다."
                    );
                    rig.Board.CancelAsync = false;
                    rig.Service.Request(CaptureKind.Screen);
                    Assert(
                        rig.Wait(3) && rig.Done[2].Warnings.Length == 0,
                        "취소 이후 다음 복사가 복구되지 않았습니다."
                    );
                }
            );
            r.Check(
                "연속 10장: 복사ON·활성화OFF·자동저장ON, 순서·보관·클립보드 마지막 결과",
                delegate
                {
                    string d = dir();
                    string save = Path.Combine(d, "save");
                    Directory.CreateDirectory(save);
                    using (
                        Rig rig = new Rig(
                            d,
                            new CaptureSettings
                            {
                                AutoCopy = true,
                                AutoSave = true,
                                ActivateAfterCapture = false,
                                AutoSaveDirectory = save,
                            }
                        )
                    )
                    {
                        rig.Service.Completed += (_, __) =>
                        {
                            CapturePipelineTiming timing = rig.Service.LastTiming;
                            pipelineTimings.Add(timing);
                            Assert(
                                timing.CopySucceeded && timing.StoreStartMs >= timing.CopyReadyMs,
                                "10연속 복사가 저장 뒤로 밀렸습니다."
                            );
                        };
                        for (int i = 0; i < 10; i++)
                            Assert(rig.Service.Request(CaptureKind.Screen), "요청 " + i);
                        Assert(rig.Wait(10), "10장 완료 " + rig.Done.Count);
                        Assert(rig.Failures.Count == 0, "실패 없음");
                        for (int i = 0; i < 10; i++)
                            Assert(rig.Done[i].Image.Same(FixtureBackend.Image(i + 1)), "처리 순서 " + i);
                        Assert(Directory.GetFiles(save, "*.png").Length == 10, "PNG 10개");
                        Assert(
                            rig.Service.Library.Records.Length == 10
                                && rig.Done.All(x => x.LibraryIndexed && !x.ActivateRequested),
                            "보관 10개·활성화 없음"
                        );
                        Assert(
                            rig.Board.Sets.Count == 10 && rig.Board.Sets[9].Same(FixtureBackend.Image(10)),
                            "클립보드 마지막 결과"
                        );
                        Assert(rig.Backend.ForegroundCalls == 10, "요청 시점 전경 창 고정");
                        Assert(
                            new CaptureLibrary(Path.Combine(d, "library")).Records.Length == 10,
                            "재시작 후 목록 유지"
                        );
                    }
                }
            );
            r.Check(
                "요청 시점 설정 고정: 대기 중 UpdateSettings가 이미 받은 요청에 영향 없음",
                delegate
                {
                    string d = dir();
                    string save = Path.Combine(d, "save");
                    Directory.CreateDirectory(save);
                    using (Rig rig = new Rig(d, new CaptureSettings { AutoSave = true, AutoSaveDirectory = save }))
                    {
                        rig.Backend.Block = true;
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Service.UpdateSettings(new CaptureSettings { AutoSave = false, AutoCopy = true });
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Backend.Block = false;
                        Assert(rig.Wait(3), "완료");
                        Assert(Directory.GetFiles(save, "*.png").Length == 2, "앞 두 요청만 자동 저장");
                        Assert(rig.Board.Sets.Count == 1, "마지막 요청만 복사");
                    }
                }
            );
            r.Check(
                "대기열 32개 한도와 취소",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings()))
                    {
                        rig.Backend.Block = true;
                        int accepted = 0;
                        for (int i = 0; i < 40; i++)
                            if (rig.Service.Request(CaptureKind.Region))
                                accepted++;
                        Assert(accepted == 32 && rig.Service.PendingCount == 32, "수락 " + accepted);
                        Assert(
                            rig.Failures.Count == 8
                                && rig.Failures.All(f => !f.Unsupported && !f.Cancelled && f.Message.Contains("32")),
                            "초과 요청은 실패 알림"
                        );
                        Assert(
                            rig.Dispatcher.Pump(
                                delegate
                                {
                                    return rig.Backend.Counter == 1;
                                },
                                3000
                            )
                                && rig.Service.PendingCount == 32,
                            "첫 요청이 활성화되고 대기는 31개"
                        );
                        rig.Service.CancelPending();
                        rig.Backend.Block = false;
                        Assert(rig.Wait(1), "활성 요청은 끝까지 처리");
                        Assert(rig.Done.Count == 1 && rig.Service.PendingCount == 0, "대기 요청 취소");
                    }
                }
            );
            r.Check(
                "실패 보존: 실패·취소 뒤에도 큐 계속, 이전 결과 유지",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings()))
                    {
                        rig.Backend.FailWhen = n => n == 2 ? new InvalidOperationException("캡처 실패(fixture)") : null;
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Service.Request(CaptureKind.Window);
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(rig.Wait(2, 1), "처리");
                        Assert(
                            rig.Failures[0].Message.Contains("fixture")
                                && rig.Failures[0].Kind == CaptureKind.Window
                                && !rig.Failures[0].Cancelled,
                            "실패 알림"
                        );
                        Assert(rig.Done.Count == 2 && rig.Service.Library.Records.Length == 2, "앞뒤 결과 보관");
                        rig.Backend.CancelNext = true;
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(
                            rig.Wait(2, 2) && rig.Failures[1].Cancelled && rig.Done.Count == 2,
                            "취소는 Cancelled 표시"
                        );
                    }
                }
            );
            r.Check(
                "실패 보존: 클립보드·자동 저장·보관 실패는 경고, 이미지는 전달",
                delegate
                {
                    string d = dir();
                    using (
                        Rig rig = new Rig(
                            d,
                            new CaptureSettings
                            {
                                AutoCopy = true,
                                AutoSave = true,
                                AutoSaveDirectory = Path.Combine(d, "missing"),
                            }
                        )
                    )
                    {
                        rig.Board.Throw = true;
                        // 보관 폴더 자리를 파일로 막아 보관 실패도 만든다.
                        File.WriteAllText(Path.Combine(d, "library"), "file");
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(rig.Wait(1), "완료");
                        CaptureCompletedEventArgs e = rig.Done[0];
                        Assert(e.Image.Same(FixtureBackend.Image(1)), "이미지 전달");
                        Assert(
                            e.Warnings.Any(w => w.StartsWith("자동 복사 실패"))
                                && e.Warnings.Any(w => w.StartsWith("자동 저장 실패"))
                                && e.Warnings.Any(w => w.StartsWith("캡처 보관 실패")),
                            "세 경고: " + String.Join(" | ", e.Warnings)
                        );
                        Assert(!e.LibraryIndexed, "색인 안 됨");
                    }
                }
            );
            r.Check(
                "비동기 클립보드: 지연·비동기 실패·직렬 처리",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings { AutoCopy = true }))
                    {
                        rig.Board.DelayMs = 40;
                        for (int i = 0; i < 4; i++)
                            rig.Service.Request(CaptureKind.Screen);
                        Assert(rig.Wait(4), "완료");
                        Assert(rig.Board.MaxConcurrent == 1, "복사는 겹치지 않음");
                        Assert(
                            rig.Board.Sets.Count == 4 && rig.Board.Sets[3].Same(FixtureBackend.Image(4)),
                            "마지막 결과가 마지막 복사"
                        );
                        rig.Board.ThrowAsync = true;
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(rig.Wait(5), "비동기 실패 후에도 완료");
                        Assert(
                            rig.Done[4].Warnings.Any(w => w.StartsWith("자동 복사 실패") && w.Contains("비동기"))
                                && rig.Done[4].LibraryIndexed,
                            "비동기 실패는 경고"
                        );
                    }
                }
            );
            r.Check(
                "복사 대기 중 active 유지: 다음 요청은 복사 완료 뒤에만 시작",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings { AutoCopy = true }))
                    {
                        rig.Board.DelayMs = 250;
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(
                            rig.Dispatcher.Pump(
                                delegate
                                {
                                    return rig.Board.Concurrent == 1;
                                },
                                5000
                            ),
                            "첫 복사 진행 중"
                        );
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Dispatcher.Pump(
                            delegate
                            {
                                return false;
                            },
                            80
                        );
                        Assert(
                            rig.Backend.Counter == 1 && rig.Service.PendingCount == 2 && rig.Done.Count == 0,
                            "복사 중에는 둘째 캡처가 시작되지 않고 Pending 유지"
                        );
                        Assert(rig.Wait(2), "둘 다 완료");
                        Assert(
                            rig.Done[0].Image.Same(FixtureBackend.Image(1))
                                && rig.Done[1].Image.Same(FixtureBackend.Image(2)),
                            "완료 순서"
                        );
                        Assert(
                            rig.Board.MaxConcurrent == 1 && rig.Board.Sets[1].Same(FixtureBackend.Image(2)),
                            "복사 순서"
                        );
                    }
                }
            );
            r.Check(
                "창 캡처 대상 구분: 직접 지정·전경 창",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings()))
                    {
                        rig.Service.RequestWindow(5);
                        rig.Service.Request(CaptureKind.Window);
                        rig.Service.RequestWindowPick();
                        Assert(rig.Wait(3), "완료");
                        Assert(rig.Backend.Seen[0].ExplicitTarget && rig.Backend.Seen[0].Foreground == 5, "직접 지정");
                        Assert(
                            !rig.Backend.Seen[1].ExplicitTarget
                                && rig.Backend.Seen[1].Foreground == 4242
                                && !rig.Backend.Seen[1].PickWindow,
                            "전경 창"
                        );
                        Assert(rig.Backend.Seen[2].PickWindow, "선택기 요청");
                    }
                }
            );
            r.Check(
                "Windows WM_HOTKEY ID: 64비트 절단 방지·범위 밖 무시",
                delegate
                {
                    FakeHotkeyApi api = new FakeHotkeyApi();
                    WindowsHotkeyTable table = new WindowsHotkeyTable(api);
                    CaptureKind kind;
                    Assert(!table.TryResolve(WindowsHotkeyTable.IdBase, out kind), "등록 전에는 무시");
                    Assert(
                        table
                            .RegisterAll(
                                new[]
                                {
                                    new KeyValuePair<CaptureKind, CaptureHotkey>(
                                        CaptureKind.Region,
                                        new CaptureHotkey(3, 0x78)
                                    ),
                                }
                            )
                            .Length == 0,
                        "등록"
                    );
                    Assert(
                        table.TryResolve(WindowsHotkeyTable.IdBase + 2, out kind) && kind == CaptureKind.Region,
                        "정상 ID"
                    );
                    Assert(!table.TryResolve(0x10000006B10L + 2, out kind), "상위 비트가 있는 ID는 절단하지 않고 무시");
                    Assert(
                        !table.TryResolve(-1, out kind)
                            && !table.TryResolve(WindowsHotkeyTable.IdBase + 3, out kind)
                            && !table.TryResolve(0x6B0F, out kind),
                        "범위 밖 무시"
                    );
                    Assert(!table.TryResolve(WindowsHotkeyTable.IdBase, out kind), "범위 안이어도 미등록 ID는 무시");
                }
            );
            r.Check(
                "Windows 등록 표: 전부 등록 또는 전부 취소·해제 실패 보존 (주입 API)",
                delegate
                {
                    FakeHotkeyApi api = new FakeHotkeyApi();
                    WindowsHotkeyTable table = new WindowsHotkeyTable(api);
                    KeyValuePair<CaptureKind, CaptureHotkey>[] three =
                    {
                        new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Screen, new CaptureHotkey(3, 0x76)),
                        new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Window, new CaptureHotkey(3, 0x77)),
                        new KeyValuePair<CaptureKind, CaptureHotkey>(CaptureKind.Region, new CaptureHotkey(3, 0x78)),
                    };
                    api.FailId = WindowsHotkeyTable.IdBase + 2;
                    string[] failed = table.RegisterAll(three);
                    Assert(
                        failed.Length == 1 && failed[0].Contains("Region") && table.Count == 0 && api.Active.Count == 0,
                        "마지막 실패 시 앞의 등록도 취소: " + String.Join("|", failed)
                    );
                    api.FailId = -1;
                    Assert(
                        table.RegisterAll(three).Length == 0 && table.Count == 3 && api.Active.Count == 3,
                        "정상 등록"
                    );
                    Assert(api.LastModifiers == 3 && api.LastKey == 0x78, "보조 키·키 전달");
                    api.FailUnregisterId = WindowsHotkeyTable.IdBase + 1;
                    string[] warn = table.UnregisterAll();
                    Assert(warn.Length == 1 && table.Count == 1 && api.Active.Count == 1, "해제 실패 항목은 남김");
                    api.FailUnregisterId = -1;
                    Assert(
                        table.UnregisterAll().Length == 0 && table.Count == 0 && api.Active.Count == 0,
                        "재시도 해제"
                    );
                }
            );
            r.Check(
                "5.6초 느린 첫 복사: 시간 초과로 둘째 복사를 시작하지 않고 마지막 쓰기 유지",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings { AutoCopy = true }))
                    {
                        rig.Board.DelayMs = 5600;
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(
                            rig.Dispatcher.Pump(
                                delegate
                                {
                                    return rig.Board.Concurrent == 1;
                                },
                                5000
                            ),
                            "첫 복사 시작"
                        );
                        rig.Board.DelayMs = 0;
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Dispatcher.Pump(
                            delegate
                            {
                                return false;
                            },
                            5900
                        );
                        Assert(rig.Board.MaxConcurrent == 1, "복사가 겹치지 않음");
                        Assert(rig.Wait(2), "둘 다 완료");
                        Assert(
                            rig.Board.Sets.Count == 2
                                && rig.Board.Sets[0].Same(FixtureBackend.Image(1))
                                && rig.Board.Sets[1].Same(FixtureBackend.Image(2)),
                            "첫 복사가 둘째를 덮어쓰지 않음(마지막 쓰기=2번)"
                        );
                        Assert(
                            rig.Done[0].Warnings.Any(w => w.Contains("5초"))
                                && !rig.Done[1].Warnings.Any(w => w.Contains("5초")),
                            "지연은 경고로만 관측"
                        );
                        Assert(rig.Done[0].LibraryIndexed && rig.Done[1].LibraryIndexed, "원본 보관 유지");
                    }
                }
            );
            r.Check(
                "복사 중 Dispose: 늦은 완료가 Completed·다음 작업을 재개하지 않음, PNG 보존",
                delegate
                {
                    string d = dir();
                    string png;
                    using (Rig rig = new Rig(d, new CaptureSettings { AutoCopy = true }))
                    {
                        rig.Board.DelayMs = 300;
                        rig.Service.Request(CaptureKind.Screen);
                        rig.Service.Request(CaptureKind.Screen);
                        Assert(
                            rig.Dispatcher.Pump(
                                delegate
                                {
                                    return rig.Board.Concurrent == 1;
                                },
                                5000
                            ),
                            "복사 중"
                        );
                        rig.Service.Dispose();
                        rig.Dispatcher.Pump(
                            delegate
                            {
                                return false;
                            },
                            700
                        );
                        Assert(
                            rig.Done.Count == 0 && rig.Backend.Counter == 1 && rig.Service.PendingCount == 0,
                            "재개 없음"
                        );
                        png = Directory.GetFiles(Path.Combine(d, "library"), "*.png").FirstOrDefault();
                        Assert(
                            png != null && PngCodec.Decode(File.ReadAllBytes(png)).Same(FixtureBackend.Image(1)),
                            "원본 PNG 보존"
                        );
                    }
                }
            );
            r.Check(
                "ScreenRect.FromDrag: 역방향·음수 원점·경계 자르기",
                delegate
                {
                    ScreenRect bounds = new ScreenRect(-100, -50, 300, 200);
                    ScreenRect a = ScreenRect.FromDrag(bounds, 10, 20, -10, -20);
                    Assert(a.X == -10 && a.Y == -20 && a.Width == 20 && a.Height == 40, "역방향");
                    ScreenRect b = ScreenRect.FromDrag(bounds, -300, -300, -90, -40);
                    Assert(b.X == -100 && b.Y == -50 && b.Width == 10 && b.Height == 10, "음수 원점에서 경계로 자름");
                    Assert(ScreenRect.FromDrag(bounds, 5, 5, 5, 40).Width == 0, "너비 0");
                    Assert(ScreenRect.FromDrag(bounds, 500, 500, 600, 600).Width == 0, "경계 밖");
                }
            );
            if (OperatingSystem.IsWindows())
                r.Check(
                    "Windows backend 취소 세대: 작업 진입·flush 뒤 Cancel/Dispose면 새 복사를 시작하지 않음",
                    delegate
                    {
                        int copies = 0;
                        ManualResetEventSlim got = new ManualResetEventSlim();
                        bool cancelled = false;
                        Exception err = null;
                        Raster img = null;
                        WindowsCaptureBackend backend = null;
                        backend = new WindowsCaptureBackend(
                            rect =>
                            {
                                Interlocked.Increment(ref copies);
                                return FixtureBackend.Image(1);
                            },
                            delegate
                            {
                                backend.Cancel();
                            }
                        );
                        FixedRegionUi ui = new FixedRegionUi(new ScreenRect(-5, -5, 4, 3));
                        backend.Begin(
                            new CaptureRequest { Kind = CaptureKind.Region, Settings = new CaptureSettings() },
                            ui,
                            delegate(Raster i, Exception e, bool c)
                            {
                                img = i;
                                err = e;
                                cancelled = c;
                                got.Set();
                            }
                        );
                        Assert(
                            got.Wait(5000) && cancelled && img == null && err == null && copies == 0,
                            "flush 중 Cancel이면 복사 없음"
                        );
                        copies = 0;
                        got.Reset();
                        WindowsCaptureBackend ok = new WindowsCaptureBackend(
                            rect =>
                            {
                                Interlocked.Increment(ref copies);
                                return FixtureBackend.Image(2);
                            },
                            delegate { }
                        );
                        ok.Begin(
                            new CaptureRequest { Kind = CaptureKind.Region, Settings = new CaptureSettings() },
                            ui,
                            delegate(Raster i, Exception e, bool c)
                            {
                                img = i;
                                err = e;
                                cancelled = c;
                                got.Set();
                            }
                        );
                        Assert(
                            got.Wait(5000) && !cancelled && copies == 1 && img.Same(FixtureBackend.Image(2)),
                            "취소 없으면 한 번 복사"
                        );
                        ok.Dispose();
                        got.Reset();
                        copies = 0;
                        bool threw = false;
                        try
                        {
                            ok.Begin(
                                new CaptureRequest { Kind = CaptureKind.Region, Settings = new CaptureSettings() },
                                ui,
                                delegate(Raster i, Exception e, bool c)
                                {
                                    got.Set();
                                }
                            );
                        }
                        catch (ObjectDisposedException)
                        {
                            threw = true;
                        }
                        Assert(threw && copies == 0, "Dispose 뒤 Begin 거절");
                    }
                );
            else
                r.NotRun(
                    "Windows backend 취소 세대: 작업 진입·flush 뒤 Cancel/Dispose면 새 복사를 시작하지 않음",
                    "user32.dll을 사용하는 Windows 전용 backend 검사라 이 호스트에서는 실행하지 않는다."
                );
            r.Check(
                "크기 제한: 12000 초과 이미지는 거절",
                delegate
                {
                    bool threw = false;
                    try
                    {
                        CaptureLibrary.ValidateDimensions(12001, 10);
                    }
                    catch (InvalidDataException)
                    {
                        threw = true;
                    }
                    Assert(threw, "초과 거절");
                    CaptureLibrary.ValidateDimensions(12000, 2000);
                }
            );
            r.Check(
                "headless/미지원: 성공으로 속이지 않음",
                delegate
                {
                    UnsupportedCaptureBackend none = new UnsupportedCaptureBackend(
                        "비표시 세션(fixture)",
                        PlatformKind.Unsupported
                    );
                    using (Rig rig = new Rig(dir(), new CaptureSettings(), none))
                    {
                        Assert(
                            !rig.Service.Request(CaptureKind.Screen)
                                && !rig.Service.Request(CaptureKind.Region)
                                && !rig.Service.RequestWindowPick(),
                            "요청 거절"
                        );
                        Assert(
                            rig.Failures.Count == 3
                                && rig.Failures.All(f => f.Unsupported && f.Message.Contains("fixture")),
                            "Unsupported 실패 알림"
                        );
                        Assert(
                            rig.Done.Count == 0
                                && rig.Service.PendingCount == 0
                                && rig.Service.Library.Records.Length == 0,
                            "결과·보관 없음"
                        );
                        string[] hot = rig.Service.RegisterHotkeys();
                        Assert(hot.Length == 1 && hot[0].Contains("fixture"), "단축키 미지원 보고");
                        Assert(
                            !rig.Service.Capabilities.ScreenSupported
                                && rig.Service.Capabilities.UnsupportedReason != null,
                            "Capabilities"
                        );
                        ManualResetEventSlim got = new ManualResetEventSlim();
                        Exception seen = null;
                        none.Begin(
                            new CaptureRequest(),
                            new NoUi(),
                            delegate(Raster i, Exception e, bool c)
                            {
                                seen = e;
                                got.Set();
                            }
                        );
                        Assert(
                            got.Wait(1000) && seen is UnsupportedCaptureException,
                            "backend도 직접 호출하면 실패 반환"
                        );
                    }
                    CaptureCapabilities probe = PlatformServices.ProbeCapture();
                    Assert(probe.Platform == PlatformServices.Current, "플랫폼 일치");
                    Assert(
                        probe.ScreenSupported || !String.IsNullOrEmpty(probe.UnsupportedReason),
                        "미지원이면 이유 필수"
                    );
                }
            );
            r.Check(
                "전역 단축키 연결: 등록·충돌 롤백·누름·해제 (fixture registrar)",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings()))
                    {
                        Assert(
                            rig.Service.RegisterHotkeys().Length == 0 && rig.Hotkeys.Active.Count == 3,
                            "세 키 등록"
                        );
                        rig.Hotkeys.Pressed(CaptureKind.Region);
                        Assert(rig.Wait(1) && rig.Done.Count + rig.Failures.Count >= 1, "누름이 요청으로 연결");
                        Assert(rig.Service.UnregisterHotkeys().Length == 0 && rig.Hotkeys.Active.Count == 0, "해제");
                        rig.Hotkeys.Pressed(CaptureKind.Screen);
                        int before = rig.Done.Count;
                        rig.Dispatcher.Pump(
                            delegate
                            {
                                return false;
                            },
                            100
                        );
                        Assert(rig.Done.Count == before && rig.Service.PendingCount == 0, "해제 뒤 누름 무시");
                        rig.Hotkeys.FailOn = CaptureKind.Window;
                        string[] failed = rig.Service.RegisterHotkeys();
                        Assert(failed.Length == 1 && rig.Hotkeys.Active.Count == 0, "일부 실패 시 남는 등록 없음");
                        rig.Hotkeys.FailOn = null;
                        CaptureSettings duplicate = new CaptureSettings();
                        duplicate.WindowHotkey = duplicate.RegionHotkey.Snapshot();
                        rig.Service.UpdateSettings(duplicate);
                        Assert(
                            rig.Service.RegisterHotkeys().Length == 1 && rig.Hotkeys.Active.Count == 0,
                            "중복 설정 거절"
                        );
                        CaptureSettings off = new CaptureSettings();
                        off.ScreenHotkey.Enabled = false;
                        off.WindowHotkey.Enabled = false;
                        rig.Service.UpdateSettings(off);
                        Assert(
                            rig.Service.RegisterHotkeys().Length == 0
                                && rig.Hotkeys.Active.Count == 1
                                && rig.Hotkeys.Active[0] == CaptureKind.Region,
                            "사용 안 함 항목은 등록하지 않음"
                        );
                    }
                }
            );
            r.Check(
                "Dispose: 대기 취소·단축키 해제·이후 요청 거절",
                delegate
                {
                    Rig rig = new Rig(dir(), new CaptureSettings());
                    rig.Service.RegisterHotkeys();
                    rig.Backend.Block = true;
                    rig.Service.Request(CaptureKind.Screen);
                    rig.Service.Request(CaptureKind.Screen);
                    rig.Dispatcher.Pump(
                        delegate
                        {
                            return rig.Backend.Counter == 1;
                        },
                        3000
                    );
                    Assert(rig.Service.PendingCount == 2, "폐기 전 pending");
                    rig.Service.Dispose();
                    rig.Backend.Block = false;
                    Assert(rig.Service.PendingCount == 0, "폐기 직후 pending 0");
                    Assert(rig.Hotkeys.Active.Count == 0 && rig.Hotkeys.Disposed == 1, "해제와 registrar 정리");
                    Assert(!rig.Service.Request(CaptureKind.Screen), "폐기 뒤 요청 거절");
                    rig.Dispatcher.Pump(
                        delegate
                        {
                            return false;
                        },
                        150
                    );
                    Assert(rig.Done.Count == 0, "폐기 뒤 완료 이벤트 없음");
                    rig.Service.Dispose();
                }
            );
            r.Check(
                "스레드 규칙: UI 스레드 밖 호출 거절",
                delegate
                {
                    using (Rig rig = new Rig(dir(), new CaptureSettings()))
                    {
                        Exception seen = null;
                        Thread t = new Thread(
                            delegate()
                            {
                                try
                                {
                                    rig.Service.Request(CaptureKind.Screen);
                                }
                                catch (Exception e)
                                {
                                    seen = e;
                                }
                            }
                        );
                        t.Start();
                        t.Join();
                        Assert(seen is InvalidOperationException, "다른 스레드 호출은 예외");
                    }
                }
            );
            r.Check(
                "Mac bundle helper 위치: Resources/runtime·기존 MacOS·독립 폴더·명시 경로",
                delegate
                {
                    string own = dir(),
                        contents = Path.Combine(own, "PickCanvas.app", "Contents"),
                        helper = Path.Combine(contents, "Helpers", "pickcanvas-capture");
                    Directory.CreateDirectory(Path.GetDirectoryName(helper));
                    File.WriteAllText(helper, "own inert helper fixture");
                    Assert(
                        MacCaptureBackend.FindHelper(Path.Combine(contents, "Resources", "runtime"), "")
                            == Path.GetFullPath(helper),
                        "Resources/runtime에서 helper 누락"
                    );
                    Assert(
                        MacCaptureBackend.FindHelper(Path.Combine(contents, "MacOS"), "") == Path.GetFullPath(helper),
                        "기존 MacOS 배치 누락"
                    );
                    string standalone = Path.Combine(own, "standalone");
                    Directory.CreateDirectory(standalone);
                    string local = Path.Combine(standalone, "pickcanvas-capture");
                    File.WriteAllText(local, "own inert standalone fixture");
                    Assert(
                        MacCaptureBackend.FindHelper(standalone, "") == Path.GetFullPath(local),
                        "실행 파일 옆 helper 누락"
                    );
                    Assert(
                        MacCaptureBackend.FindHelper(own, helper) == Path.GetFullPath(helper)
                            && MacCaptureBackend.FindHelper(own, "") == null,
                        "명시 경로/미배치 판정 실패"
                    );
                }
            );
            r.Check(
                "Mac 캡처 커서 계약: 옛·변조 helper·미실시 계약 런타임 차단",
                delegate
                {
                    string own = dir(),
                        runtime = Path.Combine(own, "runtime"),
                        helper = Path.Combine(own, "pickcanvas-capture"),
                        contract = Path.Combine(own, "capture-cursor-contract.json");
                    Directory.CreateDirectory(runtime);
                    File.WriteAllText(helper, "own inert cursor helper");
                    void Reject()
                    {
                        bool rejected = false;
                        try
                        {
                            MacCaptureBackend.VerifyCaptureHelper(helper, runtime);
                        }
                        catch (Exception error) when (error is IOException || error is InvalidDataException)
                        {
                            rejected = true;
                        }
                        Assert(rejected, "검증되지 않은 helper를 허용함");
                    }
                    Reject();
                    string hash;
                    using (FileStream input = File.OpenRead(helper))
                        hash = Convert
                            .ToHexString(System.Security.Cryptography.SHA256.HashData(input))
                            .ToLowerInvariant();
                    File.WriteAllText(
                        contract,
                        JsonSerializer.Serialize(
                            new
                            {
                                schema = 1,
                                status = "pass",
                                contract = "mac-region-cursor-v1",
                                helperSHA256 = hash,
                            }
                        )
                    );
                    Reject();
                    File.WriteAllText(
                        contract,
                        JsonSerializer.Serialize(
                            new
                            {
                                schema = 1,
                                status = "pass",
                                contract = "mac-region-cursor-v2",
                                helperSHA256 = hash,
                            }
                        )
                    );
                    Reject();
                    File.WriteAllText(
                        contract,
                        JsonSerializer.Serialize(
                            new
                            {
                                schema = 1,
                                status = "pass",
                                contract = "mac-region-cursor-v2",
                                frozenRegionContract = "mac-region-freeze-v1",
                                helperSHA256 = hash,
                            }
                        )
                    );
                    MacCaptureBackend.VerifyCaptureHelper(helper, runtime);
                    File.AppendAllText(helper, " changed");
                    Reject();
                    File.WriteAllText(helper, "own inert cursor helper");
                    MacCaptureBackend.VerifyCaptureHelper(helper, runtime);
                    File.WriteAllText(
                        contract,
                        JsonSerializer.Serialize(
                            new
                            {
                                schema = 1,
                                status = "not-run",
                                contract = "mac-region-cursor-v2",
                                frozenRegionContract = "mac-region-freeze-v1",
                                helperSHA256 = hash,
                            }
                        )
                    );
                    Reject();
                    File.WriteAllText(contract, "{}");
                    Reject();
                    File.WriteAllText(contract, "[]");
                    Reject();
                }
            );
            if (OperatingSystem.IsMacOS())
                r.Check(
                    "U06 복사 준비: 잘못된 helper 완료 응답은 성공으로 표시하지 않음",
                    delegate
                    {
                        if (!OperatingSystem.IsMacOS())
                            throw new PlatformNotSupportedException();
                        string own = dir();
                        Directory.CreateDirectory(own);
                        string helper = Path.Combine(own, "own-copy-reply"),
                            prior = Environment.GetEnvironmentVariable("PICKCANVAS_CAPTURE_HELPER");
                        try
                        {
                            Environment.SetEnvironmentVariable("PICKCANVAS_CAPTURE_HELPER", helper);
                            foreach (
                                string reply in new[]
                                {
                                    "not-json",
                                    "{\"status\":\"fail\"}",
                                    "{\"status\":\"pass\",\"width\":9,\"height\":3,\"formats\":[\"public.png\",\"public.tiff\"]}",
                                    "{\"status\":\"pass\",\"width\":2,\"height\":3,\"formats\":[\"public.png\"]}",
                                }
                            )
                            {
                                File.WriteAllText(helper, "#!/bin/sh\ncat >/dev/null\nprintf '%s' '" + reply + "'\n");
                                File.SetUnixFileMode(
                                    helper,
                                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                );
                                bool published = false,
                                    rejected = false;
                                try
                                {
                                    System
                                        .Threading.Tasks.Task.Run(() =>
                                            MacClipboard.SetImageAsync(
                                                new Raster(2, 3),
                                                () => true,
                                                "local.personal.PickCanvas.fixture.ack",
                                                null,
                                                () => published = true
                                            )
                                        )
                                        .GetAwaiter()
                                        .GetResult();
                                }
                                catch (Exception error) when (error is IOException || error is InvalidDataException)
                                {
                                    rejected = true;
                                }
                                Assert(rejected && !published, "잘못된 완료 응답을 붙여넣기 준비 성공으로 표시함");
                            }
                        }
                        finally
                        {
                            Environment.SetEnvironmentVariable("PICKCANVAS_CAPTURE_HELPER", prior);
                        }
                    }
                );
            r.NotRun("Windows 실제 화면/창/영역 복사", "일반 화면 캡처 금지. 실제 기기에서 자체 창으로 확인해야 함");
            r.NotRun("Windows RegisterHotKey 실제 등록", "전역 키 실행 금지. 실제 기기에서 따로 확인");
            r.NotRun("Avalonia 영역 오버레이·창 선택기", "GUI 표시 필요. 컴파일만 확인");
            r.NotRun(
                "macOS helper/Carbon 단축키/화면 기록 권한",
                "비표시 검사에서는 실제 화면·전역 입력·권한 흐름을 실행하지 않는다. 승인된 잠금 해제 상태의 Mac 실기가 필요하다."
            );

            int failed = r.Checks.Count(c => (string)c["status"] == "fail"),
                passed = r.Checks.Count(c => (string)c["status"] == "pass");
            Dictionary<string, object> report = new Dictionary<string, object>
            {
                { "suite", "platform-capture" },
                { "platform", PlatformServices.Current.ToString() },
                {
                    "assemblySHA256",
                    Convert
                        .ToHexString(
                            System.Security.Cryptography.SHA256.HashData(
                                File.ReadAllBytes(typeof(CaptureValidation).Assembly.Location)
                            )
                        )
                        .ToLowerInvariant()
                },
                { "pipelineTimingsMs", pipelineTimings },
                { "frozenRegionFixtureTimings", frozenTimings },
                {
                    "timingScope",
                    "생성한 fixture의 관리 구간과 fake helper의 합성 시각; 실제 SCK/선택 UI/외부 붙여넣기 성능 측정 아님. UI 전달 완료는 WindowServer firstPresent가 아님"
                },
                { "passed", passed },
                { "failed", failed },
                { "notRun", r.Checks.Count - passed - failed },
                { "checks", r.Checks },
            };
            string json = JsonSerializer.Serialize(
                report,
                new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }
            );
            File.WriteAllText(Path.Combine(root, "platform-capture-validation.json"), json, new UTF8Encoding(false));
            return json;
        }
    }
}
