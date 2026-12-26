using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace PickCanvas
{
    public enum PlatformKind
    {
        Unsupported,
        Windows,
        MacOS,
    }

    public enum CaptureKind
    {
        Screen,
        Window,
        Region,
    }

    // Alt=1, Ctrl=2, Shift=4, Meta=8(Windows 키/Command). 기존 Windows 프로필과 같은 비트다.
    public static class HotkeyModifiers
    {
        public const uint Alt = 1,
            Ctrl = 2,
            Shift = 4,
            Meta = 8,
            All = 15;
    }

    // VirtualKey는 Windows 가상 키 값을 공통 키 ID로 쓴다(A-Z, 0-9, F1-F12만 허용). macOS는 연결부에서 키코드로 변환한다.
    public sealed class CaptureHotkey
    {
        public bool Enabled { get; set; }
        public uint Modifiers { get; set; }
        public uint VirtualKey { get; set; }

        public CaptureHotkey()
        {
            Enabled = true;
        }

        public CaptureHotkey(uint modifiers, uint key)
        {
            Enabled = true;
            Modifiers = modifiers;
            VirtualKey = key;
        }

        public CaptureHotkey Snapshot()
        {
            return new CaptureHotkey(Modifiers, VirtualKey) { Enabled = Enabled };
        }

        public static bool IsSupportedKey(uint key)
        {
            return (key >= 0x30 && key <= 0x39) || (key >= 0x41 && key <= 0x5A) || (key >= 0x70 && key <= 0x7B);
        }

        public static string KeyName(uint key)
        {
            if ((key >= 0x30 && key <= 0x39) || (key >= 0x41 && key <= 0x5A))
                return ((char)key).ToString();
            if (key >= 0x70 && key <= 0x7B)
                return "F" + (key - 0x6F);
            return null;
        }

        static bool TryKey(string name, out uint key)
        {
            key = 0;
            if (String.IsNullOrEmpty(name))
                return false;
            string upper = name.ToUpperInvariant();
            if (upper.Length == 1 && ((upper[0] >= '0' && upper[0] <= '9') || (upper[0] >= 'A' && upper[0] <= 'Z')))
            {
                key = upper[0];
                return true;
            }
            int number;
            if (upper[0] == 'F' && Int32.TryParse(upper.Substring(1), out number) && number >= 1 && number <= 12)
            {
                key = (uint)(0x6F + number);
                return true;
            }
            return false;
        }

        // platform 인자는 보조 키 표기(Meta → Win/Cmd)에만 쓴다.
        public string ToString(PlatformKind platform)
        {
            if (!Enabled)
                return "사용 안 함";
            List<string> parts = new List<string>();
            if ((Modifiers & HotkeyModifiers.Ctrl) != 0)
                parts.Add("Ctrl");
            if ((Modifiers & HotkeyModifiers.Alt) != 0)
                parts.Add(platform == PlatformKind.MacOS ? "Option" : "Alt");
            if ((Modifiers & HotkeyModifiers.Shift) != 0)
                parts.Add("Shift");
            if ((Modifiers & HotkeyModifiers.Meta) != 0)
                parts.Add(platform == PlatformKind.MacOS ? "Command" : "Win");
            parts.Add(KeyName(VirtualKey) ?? ("0x" + VirtualKey.ToString("X")));
            return String.Join("+", parts);
        }

        public override string ToString()
        {
            return ToString(PlatformServices.Current);
        }

        public static bool TryParse(string text, out CaptureHotkey hotkey)
        {
            hotkey = null;
            if (text == null)
                return false;
            text = text.Trim();
            if (
                String.Equals(text, "사용 안 함", StringComparison.OrdinalIgnoreCase)
                || String.Equals(text, "None", StringComparison.OrdinalIgnoreCase)
                || String.Equals(text, "Disabled", StringComparison.OrdinalIgnoreCase)
            )
            {
                hotkey = new CaptureHotkey { Enabled = false };
                return true;
            }
            uint modifiers = 0,
                key = 0;
            bool hasKey = false;
            foreach (string part in text.Split('+'))
            {
                string token = part.Trim();
                if (token.Length == 0)
                    return false;
                if (
                    String.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "Control", StringComparison.OrdinalIgnoreCase)
                )
                    modifiers |= HotkeyModifiers.Ctrl;
                else if (
                    String.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "Option", StringComparison.OrdinalIgnoreCase)
                )
                    modifiers |= HotkeyModifiers.Alt;
                else if (String.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase))
                    modifiers |= HotkeyModifiers.Shift;
                else if (
                    String.Equals(token, "Win", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "Windows", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "Cmd", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "Command", StringComparison.OrdinalIgnoreCase)
                )
                    modifiers |= HotkeyModifiers.Meta;
                else
                {
                    if (hasKey || !TryKey(token, out key))
                        return false;
                    hasKey = true;
                }
            }
            if (!hasKey || modifiers == 0)
                return false;
            hotkey = new CaptureHotkey(modifiers, key);
            return true;
        }
    }

    public sealed class CaptureSettings
    {
        public bool AutoCopy { get; set; }
        public bool ActivateAfterCapture { get; set; }
        public bool AutoSave { get; set; }
        public string AutoSaveDirectory { get; set; }
        public CaptureHotkey ScreenHotkey { get; set; }
        public CaptureHotkey WindowHotkey { get; set; }
        public CaptureHotkey RegionHotkey { get; set; }

        public CaptureSettings()
        {
            // Mac 영역 선택 기본값은 Shift+Command+2다. 저장된 사용자 지정 조합은 로드 때 유지한다.
            if (PlatformServices.Current == PlatformKind.MacOS)
            {
                uint m = HotkeyModifiers.Meta | HotkeyModifiers.Alt | HotkeyModifiers.Shift;
                ScreenHotkey = new CaptureHotkey(m, 0x36);
                WindowHotkey = new CaptureHotkey(m, 0x37);
                RegionHotkey = new CaptureHotkey(HotkeyModifiers.Meta | HotkeyModifiers.Shift, 0x32);
            }
            else
            {
                ScreenHotkey = new CaptureHotkey(3, 0x76);
                WindowHotkey = new CaptureHotkey(3, 0x77);
                RegionHotkey = new CaptureHotkey(3, 0x78);
            }
        }

        public CaptureSettings Snapshot()
        {
            return new CaptureSettings
            {
                AutoCopy = AutoCopy,
                ActivateAfterCapture = ActivateAfterCapture,
                AutoSave = AutoSave,
                AutoSaveDirectory = AutoSaveDirectory,
                ScreenHotkey = ScreenHotkey == null ? null : ScreenHotkey.Snapshot(),
                WindowHotkey = WindowHotkey == null ? null : WindowHotkey.Snapshot(),
                RegionHotkey = RegionHotkey == null ? null : RegionHotkey.Snapshot(),
            };
        }

        public CaptureHotkey HotkeyFor(CaptureKind kind)
        {
            return kind == CaptureKind.Screen ? ScreenHotkey
                : kind == CaptureKind.Window ? WindowHotkey
                : RegionHotkey;
        }

        // 키 목록이 유효한지 검사한다. 오류가 없으면 빈 배열이다.
        public string[] ValidateHotkeys(PlatformKind platform)
        {
            HashSet<string> unique = new HashSet<string>();
            foreach (CaptureKind kind in new[] { CaptureKind.Screen, CaptureKind.Window, CaptureKind.Region })
            {
                CaptureHotkey spec = HotkeyFor(kind);
                if (spec == null || !spec.Enabled)
                    continue;
                if (
                    !CaptureHotkey.IsSupportedKey(spec.VirtualKey)
                    || spec.Modifiers == 0
                    || (spec.Modifiers & ~HotkeyModifiers.All) != 0
                )
                    return new[] { "단축키는 보조 키와 지원하는 키(A-Z, 0-9, F1-F12)를 함께 지정하십시오." };
                if (!unique.Add(spec.Modifiers + ":" + spec.VirtualKey))
                    return new[] { "캡처 단축키가 중복됩니다." };
                if (platform == PlatformKind.MacOS)
                {
                    bool function = spec.VirtualKey >= 0x70;
                    if (!function && (spec.Modifiers & (HotkeyModifiers.Meta | HotkeyModifiers.Ctrl)) == 0)
                        return new[] { "문자 또는 숫자 키는 Command 또는 Control 키와 함께 지정하십시오." };
                    if (
                        (spec.Modifiers & ~HotkeyModifiers.Ctrl) == (HotkeyModifiers.Meta | HotkeyModifiers.Shift)
                        && (spec.VirtualKey == 0x33 || spec.VirtualKey == 0x34 || spec.VirtualKey == 0x35)
                    )
                        return new[] { "이 조합은 macOS 기본 캡처 단축키입니다. 다른 조합을 선택하십시오." };
                }
            }
            return new string[0];
        }
    }

    // 기존 Windows 프로필의 capture-settings.json과 같은 필드 이름이다(대소문자 구분 없이 읽는다).
    public static class CaptureSettingsStore
    {
        public const string FileName = "capture-settings.json";
        static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };

        // 파일이 없으면 기본값. 손상 파일은 예외로 알리고 덮어쓰지 않는다.
        public static CaptureSettings Load(string profileDirectory)
        {
            string path = Path.Combine(profileDirectory, FileName);
            if (!File.Exists(path))
                return new CaptureSettings();
            FileInfo info = new FileInfo(path);
            if (info.Length > 64 * 1024)
                throw new InvalidDataException("캡처 환경설정 파일이 너무 큽니다. 기존 파일은 유지됩니다.");
            CaptureSettings loaded;
            try
            {
                loaded = JsonSerializer.Deserialize<CaptureSettings>(File.ReadAllText(path, Encoding.UTF8), Options);
            }
            catch (JsonException e)
            {
                throw new InvalidDataException(
                    "캡처 환경설정을 읽을 수 없습니다. 기존 파일은 유지됩니다. " + e.Message
                );
            }
            if (loaded == null)
                throw new InvalidDataException("캡처 환경설정이 올바르지 않습니다. 기존 파일은 유지됩니다.");
            CaptureSettings defaults = new CaptureSettings();
            if (loaded.ScreenHotkey == null)
                loaded.ScreenHotkey = defaults.ScreenHotkey;
            if (loaded.WindowHotkey == null)
                loaded.WindowHotkey = defaults.WindowHotkey;
            if (loaded.RegionHotkey == null)
                loaded.RegionHotkey = defaults.RegionHotkey;
            return loaded;
        }

        internal static bool SaveIfMissing(string profileDirectory, CaptureSettings settings)
        {
            string path = Path.Combine(profileDirectory, FileName);
            if (File.Exists(path))
                return false;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings.Snapshot(), Options));
            if (bytes.Length > 64 * 1024)
                throw new InvalidDataException("가져올 캡처 설정이 너무 큽니다.");
            Directory.CreateDirectory(profileDirectory);
            CaptureLibrary.AtomicWrite(path, bytes, false);
            return true;
        }

        public static void Save(string profileDirectory, CaptureSettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException("settings");
            Directory.CreateDirectory(profileDirectory);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings.Snapshot(), Options));
            CaptureLibrary.AtomicWrite(Path.Combine(profileDirectory, FileName), bytes, true);
        }
    }

    // 자동 복사는 UI가 주입한다. 검증에서는 메모리 보드만 사용한다.
    // Avalonia 클립보드가 비동기이므로 Task를 돌려준다. 서비스는 이 Task가 끝난 뒤 다음 캡처를 처리한다(최대 5초 대기).
    public interface IClipboardSink
    {
        System.Threading.Tasks.Task SetImageAsync(Raster image);
    }

    public sealed class CaptureRecord
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string CreatedUtc { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string SavedPath { get; set; }
        public string Filename
        {
            get { return Id + ".png"; }
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public string ImagePath { get; internal set; }
    }

    public sealed class CaptureCompletedEventArgs : EventArgs
    {
        public Raster Image { get; internal set; }
        public CaptureRecord Record { get; internal set; }
        public string[] Warnings { get; internal set; }
        public bool ActivateRequested { get; internal set; }
        public bool LibraryIndexed { get; internal set; }
        public string RecoveryPath { get; internal set; }
        public CaptureKind Kind { get; internal set; }
        internal CaptureRequestTiming RequestTiming { get; set; }
    }

    public sealed class CaptureFailureEventArgs : EventArgs
    {
        public CaptureKind Kind { get; internal set; }
        public string Message { get; internal set; }
        public bool Cancelled { get; internal set; }

        // 이 환경에 해당 기능이 없다는 뜻이다. 사용자 취소·일시 오류와 구분한다.
        public bool Unsupported { get; internal set; }
    }

    // 지원 여부는 실제 캡처 없이 알 수 있는 범위만 알린다. 권한은 첫 캡처에서 확인된다.
    public sealed class CaptureCapabilities
    {
        public PlatformKind Platform { get; internal set; }
        public bool ScreenSupported { get; internal set; }
        public bool WindowSupported { get; internal set; }
        public bool RegionSupported { get; internal set; }
        public bool HotkeysSupported { get; internal set; }
        public string UnsupportedReason { get; internal set; }
        public string Notes { get; internal set; }

        public bool Supports(CaptureKind kind)
        {
            return kind == CaptureKind.Screen ? ScreenSupported
                : kind == CaptureKind.Window ? WindowSupported
                : RegionSupported;
        }
    }

    // 화면 좌표(OS 캡처 단위의 가상 화면: Windows 물리 픽셀, macOS 포인트, 왼쪽 위 원점).
    public struct ScreenRect
    {
        public int X,
            Y,
            Width,
            Height;

        public ScreenRect(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public int Right
        {
            get { return X + Width; }
        }
        public int Bottom
        {
            get { return Y + Height; }
        }

        // 드래그 시작·끝 점(순서·부호 무관)에서 bounds 안으로 자른 사각형을 만든다. UI와 검증이 같은 함수를 쓴다.
        public static ScreenRect FromDrag(ScreenRect bounds, int x1, int y1, int x2, int y2)
        {
            return Intersect(
                new ScreenRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1)),
                bounds
            );
        }

        public static ScreenRect Intersect(ScreenRect a, ScreenRect b)
        {
            int x = Math.Max(a.X, b.X),
                y = Math.Max(a.Y, b.Y),
                r = Math.Min(a.Right, b.Right),
                bt = Math.Min(a.Bottom, b.Bottom);
            return r <= x || bt <= y ? new ScreenRect(x, y, 0, 0) : new ScreenRect(x, y, r - x, bt - y);
        }
    }

    public sealed class CaptureWindowInfo
    {
        public long Handle { get; set; }
        public string Title { get; set; }
        public ScreenRect Bounds { get; set; }
    }

    // 요청 시점에 고정되는 값들이다.
    public sealed class CaptureRequest
    {
        internal readonly Guid RequestId = Guid.NewGuid();
        internal readonly CaptureRequestTiming Timing = new CaptureRequestTiming();

        public CaptureRequest()
        {
            Timing.RequestId = RequestId.ToString("D");
        }

        readonly object resourceGate = new object();
        CaptureReservation reservation;
        long storeWorkingBytes;
        internal string StoreAdmissionWarning;
        bool resourcesClosed;
        Raster backendImage;
        Exception backendError;
        bool backendCancelled;
        CaptureCompletedEventArgs storedResult;
        Exception storeError;

        // UI 입장 검사와 owner 폐기는 같은 잠금에서 맞춘다. 폐기 뒤 늦은 UI 작업은 이력 정리도 하지 않는다.
        internal bool TryReserve(long bytes, out IDisposable nativeReference)
        {
            lock (resourceGate)
            {
                nativeReference = null;
                if (resourcesClosed)
                    return false;
                if (reservation != null)
                    throw new InvalidOperationException("캡처 메모리가 이미 예약되었습니다.");
                reservation = new CaptureReservation(bytes);
                nativeReference = reservation.Hold();
                return true;
            }
        }

        internal IDisposable HoldResources()
        {
            lock (resourceGate)
                return reservation?.Hold();
        }

        internal bool ReserveStore(long sourceBytes, long workingBytes)
        {
            lock (resourceGate)
            {
                if (resourcesClosed)
                    return false;
                if (storeWorkingBytes != 0)
                    throw new InvalidOperationException("PNG 보관 메모리가 이미 예약되었습니다.");
                if (reservation == null)
                    reservation = new CaptureReservation(checked(sourceBytes + workingBytes));
                else
                    reservation.Grow(workingBytes);
                storeWorkingBytes = workingBytes;
                Timing.StoreReservedBytes = workingBytes;
                Timing.StoreAdmission = CaptureClock.Now();
                return true;
            }
        }

        internal void FinishStore()
        {
            lock (resourceGate)
            {
                if (storeWorkingBytes == 0)
                    return;
                long working = storeWorkingBytes;
                storeWorkingBytes = 0;
                reservation.Shrink(reservation.Bytes - working);
            }
        }

        internal void ResizeReservation(long bytes)
        {
            lock (resourceGate)
                reservation?.Shrink(bytes);
        }

        internal long ReservedBytes
        {
            get
            {
                lock (resourceGate)
                    return reservation?.Bytes ?? 0;
            }
        }

        internal bool SetBackendResult(Raster image, Exception error, bool cancelled)
        {
            lock (resourceGate)
            {
                if (resourcesClosed)
                    return false;
                backendImage = image;
                backendError = error;
                backendCancelled = cancelled;
                return true;
            }
        }

        internal bool TakeBackendResult(out Raster image, out Exception error, out bool cancelled)
        {
            lock (resourceGate)
            {
                image = backendImage;
                error = backendError;
                cancelled = backendCancelled;
                backendImage = null;
                backendError = null;
                return !resourcesClosed;
            }
        }

        internal bool SetStoredResult(CaptureCompletedEventArgs result, Exception error)
        {
            lock (resourceGate)
            {
                if (resourcesClosed)
                    return false;
                storedResult = result;
                storeError = error;
                return true;
            }
        }

        internal bool TakeStoredResult(out CaptureCompletedEventArgs result, out Exception error)
        {
            lock (resourceGate)
            {
                result = storedResult;
                error = storeError;
                storedResult = null;
                storeError = null;
                return !resourcesClosed;
            }
        }

        internal void ReleaseResources()
        {
            lock (resourceGate)
            {
                if (resourcesClosed)
                    return;
                resourcesClosed = true;
                backendImage = null;
                backendError = null;
                storedResult = null;
                storeError = null;
                reservation?.Dispose();
            }
        }

        public CaptureKind Kind { get; internal set; }
        public long Foreground { get; internal set; }
        public CaptureSettings Settings { get; internal set; }
        public string SourceWarning { get; set; }
        public bool PickWindow { get; internal set; }

        // RequestWindow(handle)처럼 호출자가 대상을 직접 지정했는지. false인 창 캡처는 Windows는 전경 창, macOS는 선택기를 쓴다.
        public bool ExplicitTarget { get; internal set; }
    }

    // 동일 바이트를 한 번 계상하고 요청 owner와 native/인코더 작업의 마지막 참조가 끝날 때 반환한다.
    internal sealed class CaptureReservation : IDisposable
    {
        readonly object gate = new object();
        long bytes;
        int references = 1;
        bool ownerReleased;

        internal CaptureReservation(long bytes)
        {
            if (bytes < 1)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            Document.AcquireTransient(bytes);
            this.bytes = bytes;
        }

        internal long Bytes
        {
            get
            {
                lock (gate)
                    return bytes;
            }
        }

        internal IDisposable Hold()
        {
            lock (gate)
            {
                if (references == 0)
                    throw new ObjectDisposedException(nameof(CaptureReservation));
                references++;
                return new Reference(this);
            }
        }

        // 증액은 UI 입장 단계만 호출한다. worker에서는 Shrink/Release만 사용한다.
        internal void Grow(long additional)
        {
            lock (gate)
            {
                if (references == 0 || additional < 0)
                    throw new InvalidOperationException("캡처 메모리 예약 증액이 올바르지 않습니다.");
                long next = checked(bytes + additional);
                Document.AcquireTransient(additional);
                bytes = next;
            }
        }

        internal void Shrink(long next)
        {
            lock (gate)
            {
                if (references == 0 || next < 0 || next > bytes)
                    throw new InvalidOperationException("캡처 메모리 예약 크기가 올바르지 않습니다.");
                long delta = bytes - next;
                bytes = next;
                Document.ReleaseTransient(delta);
            }
        }

        void Release()
        {
            lock (gate)
            {
                if (--references == 0)
                {
                    Document.ReleaseTransient(bytes);
                    bytes = 0;
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (ownerReleased)
                    return;
                ownerReleased = true;
                Release();
            }
        }

        sealed class Reference : IDisposable
        {
            CaptureReservation owner;

            internal Reference(CaptureReservation owner)
            {
                this.owner = owner;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref owner, null)?.Release();
            }
        }
    }

    internal sealed class CaptureRequestTiming
    {
        public string RequestId { get; internal set; }
        public string ClockDomain { get; } = CaptureClock.Domain;
        public uint TimebaseNumer { get; } = CaptureClock.Numer;
        public uint TimebaseDenom { get; } = CaptureClock.Denom;
        public long StopwatchFrequency { get; } = Stopwatch.Frequency;
        public ulong? HotkeyAccepted { get; internal set; }
        public ulong Enqueued { get; internal set; }
        public ulong BackendBegin { get; internal set; }
        public ulong BackendReady { get; internal set; }
        public ulong CopyAck { get; internal set; }
        public ulong StoreStart { get; internal set; }
        public ulong StoreAdmission { get; internal set; }
        public long StoreReservedBytes { get; internal set; }
        public ulong StoreDone { get; internal set; }
        public ulong UiDeliverStart { get; internal set; }
        public ulong UiDeliverEnd { get; internal set; }
        public string SnapshotId { get; internal set; }
        public JsonElement? Frozen { get; internal set; }
        public JsonElement? NativeResult { get; internal set; }
    }

    internal static class CaptureClock
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Timebase
        {
            internal uint Numer,
                Denom;
        }

        [DllImport("/usr/lib/libSystem.B.dylib")]
        static extern ulong mach_continuous_time();

        [DllImport("/usr/lib/libSystem.B.dylib")]
        static extern int mach_timebase_info(out Timebase info);

        internal static readonly string Domain = OperatingSystem.IsMacOS()
            ? "mach_continuous_time"
            : "Stopwatch.GetTimestamp";
        static readonly Timebase timebase = ReadTimebase();

        static Timebase ReadTimebase()
        {
            if (!OperatingSystem.IsMacOS())
                return new Timebase { Numer = 1, Denom = 1 };
            if (mach_timebase_info(out Timebase value) != 0 || value.Denom == 0)
                throw new InvalidOperationException("캡처 시계를 초기화하지 못했습니다.");
            return value;
        }

        internal static uint Numer => timebase.Numer;
        internal static uint Denom => timebase.Denom;

        internal static ulong Now() =>
            OperatingSystem.IsMacOS() ? mach_continuous_time() : checked((ulong)Stopwatch.GetTimestamp());
    }

    // 화면 선택 UI. 창을 숨기거나 활성화하지 않는 오버레이를 구현해야 한다.
    public interface ICaptureSelectionUi
    {
        // 취소는 null. 오류는 error.
        void SelectRegion(ScreenRect virtualBounds, Action<ScreenRect?, Exception> completed);
        void PickWindow(IReadOnlyList<CaptureWindowInfo> windows, Action<long?> completed);
        void Cancel();
    }

    public interface ICaptureDispatcher
    {
        bool CheckAccess();
        void Post(Action action);
    }

    public interface ICaptureBackend : IDisposable
    {
        CaptureCapabilities Capabilities { get; }
        long GetForeground();

        // 선택 UI용 창 목록. 목록을 만들어도 어떤 창도 활성화하거나 숨기지 않는다.
        IReadOnlyList<CaptureWindowInfo> EnumerateWindows();

        // 영역 선택 오버레이를 배치할 가상 화면 전체 범위.
        ScreenRect VirtualBounds();

        // 선택 UI가 필요한 요청(영역/창 선택)은 ui를 호출한 뒤 complete를 부른다. complete는 어느 스레드에서든 호출할 수 있다.
        void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete);
        void Cancel();
    }

    public interface IHotkeyRegistrar : IDisposable
    {
        // 전부 등록하거나 전부 실패한다. 실패 시 실제로 남은 등록이 없어야 한다.
        string[] Register(IList<KeyValuePair<CaptureKind, CaptureHotkey>> hotkeys, Action<CaptureKind> pressed);
        string[] Unregister();
    }

    public sealed class UnsupportedCaptureException : InvalidOperationException
    {
        public UnsupportedCaptureException(string message)
            : base(message) { }
    }
}
