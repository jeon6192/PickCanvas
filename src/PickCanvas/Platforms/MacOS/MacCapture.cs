using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PickCanvas
{
    // macOS 연결부. 화면 기록 권한이 필요한 캡처는 같은 앱 번들에 둔 Swift helper(ScreenCaptureKit)가 수행하고
    // 이 클래스는 helper를 단발 프로세스로 호출한다. 전역 키는 Carbon RegisterEventHotKey를 P/Invoke로 쓴다.
    // helper 위치: 환경 변수 PICKCANVAS_CAPTURE_HELPER, 실행 파일 옆 pickcanvas-capture, ../Helpers, ../../Helpers.
    internal sealed class MacCaptureBackend : ICaptureBackend
    {
        public const int PermissionDeniedExit = 10,
            NoSourceExit = 11,
            CancelledExit = 13;
        readonly CaptureCapabilities capabilities;
        readonly string helper;
        readonly string contractBaseDirectory;
        readonly ICaptureDispatcher dispatcher;
        readonly object gate = new object();
        Process running;
        CancellationTokenSource regionCancellation;
        volatile bool disposed;
        int generation;

        internal MacCaptureBackend(
            ICaptureDispatcher dispatcher = null,
            string helperOverride = null,
            string baseDirectory = null
        )
        {
            this.dispatcher = dispatcher ?? new AvaloniaCaptureDispatcher();
            contractBaseDirectory = baseDirectory;
            string reason = null;
            if (!OperatingSystem.IsMacOS())
                reason = "macOS가 아닙니다.";
            else
            {
                helper = FindHelper(baseDirectory, helperOverride);
                if (helper == null)
                    reason =
                        "macOS 캡처 helper(pickcanvas-capture)를 찾을 수 없습니다. 앱 번들의 Helpers 폴더에 helper를 함께 배치하십시오.";
                else
                {
                    try
                    {
                        VerifyCaptureHelper(helper, contractBaseDirectory);
                    }
                    catch (Exception error)
                        when (error is IOException
                            || error is InvalidDataException
                            || error is UnauthorizedAccessException
                            || error is JsonException
                        )
                    {
                        reason =
                            "캡처 커서 게이트와 일치하지 않는 앱입니다. 검증된 번들로 다시 설치하십시오. "
                            + error.Message;
                    }
                }
            }
            bool ok = reason == null;
            capabilities = new CaptureCapabilities
            {
                Platform = PlatformKind.MacOS,
                UnsupportedReason = reason,
                ScreenSupported = ok,
                WindowSupported = ok,
                RegionSupported = ok,
                HotkeysSupported = ok,
                Notes = "화면 기록 권한이 필요합니다. 권한이 없으면 첫 캡처가 권한 안내와 함께 실패합니다.",
            };
        }

        internal static string FindHelper(string baseDirectory = null, string helperOverride = null)
        {
            string env = helperOverride ?? Environment.GetEnvironmentVariable("PICKCANVAS_CAPTURE_HELPER");
            string directory = baseDirectory ?? AppContext.BaseDirectory;
            string[] candidates =
            {
                env,
                Path.Combine(directory, "pickcanvas-capture"),
                Path.Combine(directory, "..", "Helpers", "pickcanvas-capture"),
                Path.Combine(directory, "..", "..", "Helpers", "pickcanvas-capture"),
            };
            foreach (string path in candidates)
                if (!String.IsNullOrEmpty(path) && File.Exists(path))
                    return Path.GetFullPath(path);
            return null;
        }

        public CaptureCapabilities Capabilities
        {
            get { return capabilities; }
        }

        internal static void VerifyCaptureHelper(string path, string baseDirectory = null)
        {
            string contract = Path.GetFullPath(
                Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "..", "capture-cursor-contract.json")
            );
            if (!File.Exists(contract) || new FileInfo(contract).Length > 16384)
                throw new InvalidDataException("서명 번들의 커서 계약이 없습니다.");
            using JsonDocument data = JsonDocument.Parse(File.ReadAllText(contract));
            JsonElement root = data.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schema", out JsonElement schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out int version)
                || version != 1
                || !root.TryGetProperty("status", out JsonElement status)
                || status.ValueKind != JsonValueKind.String
                || status.GetString() != "pass"
                || !root.TryGetProperty("contract", out JsonElement kind)
                || kind.ValueKind != JsonValueKind.String
                || kind.GetString() != "mac-region-cursor-v2"
                || !root.TryGetProperty("frozenRegionContract", out JsonElement frozen)
                || frozen.ValueKind != JsonValueKind.String
                || frozen.GetString() != "mac-region-freeze-v1"
                || !root.TryGetProperty("helperSHA256", out JsonElement expected)
                || expected.ValueKind != JsonValueKind.String
            )
                throw new InvalidDataException("커서 검증 계약이 올바르지 않습니다.");
            using FileStream input = File.OpenRead(path);
            string actual = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
            if (actual != expected.GetString())
                throw new InvalidDataException("실제로 선택된 helper 해시가 서명 번들과 다릅니다.");
        }

        // helper 호출. stdout 반환, 실패는 종료 코드별 예외.
        string Run(int timeoutMs, params string[] args)
        {
            return RunAt(Volatile.Read(ref generation), timeoutMs, args);
        }

        // Cancel/Dispose와 프로세스 시작·running 등록을 같은 잠금에서 맞춘다. Cancel이 반환된 뒤에는 새 프로세스가 시작되지 않는다.
        string RunAt(int begun, int timeoutMs, params string[] args)
        {
            VerifyCaptureHelper(helper, contractBaseDirectory);
            ProcessStartInfo info = new ProcessStartInfo(helper)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in args)
                info.ArgumentList.Add(a);
            Process started;
            lock (gate)
            {
                if (disposed || Volatile.Read(ref generation) != begun)
                    throw new OperationCanceledException();
                started = Process.Start(info);
                running = started;
            }
            using (Process process = started)
            {
                try
                {
                    System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync(),
                        error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        try
                        {
                            process.Kill(true);
                        }
                        catch (InvalidOperationException) { }
                        throw new TimeoutException("캡처 helper가 시간 안에 끝나지 않았습니다.");
                    }
                    process.WaitForExit();
                    if (disposed || Volatile.Read(ref generation) != begun)
                        throw new OperationCanceledException();
                    if (process.ExitCode == CancelledExit)
                        throw new OperationCanceledException();
                    if (process.ExitCode == 0)
                        return output.Result;
                    string message = error.Result.Trim();
                    if (process.ExitCode == PermissionDeniedExit)
                        throw new InvalidOperationException(
                            "화면 기록 권한이 없습니다. 시스템 설정 > 개인정보 보호 및 보안 > 화면 및 시스템 오디오 녹음에서 PickCanvas를 허용한 뒤 다시 실행하십시오."
                        );
                    if (process.ExitCode == NoSourceExit)
                        throw new InvalidOperationException(
                            message.Length == 0 ? "캡처할 화면이나 창을 찾을 수 없습니다." : message
                        );
                    throw new InvalidOperationException(
                        "macOS 캡처에 실패했습니다: "
                            + (message.Length == 0 ? "종료 코드 " + process.ExitCode : message)
                    );
                }
                finally
                {
                    lock (gate)
                    {
                        if (Object.ReferenceEquals(running, process))
                            running = null;
                    }
                }
            }
        }

        // macOS는 선택 패널이 앱을 활성화하지 않으므로 원래 앱을 기억하지 않는다. 창 캡처는 항상 선택기를 거친다.
        public long GetForeground()
        {
            return 0;
        }

        public ScreenRect VirtualBounds()
        {
            using (JsonDocument doc = JsonDocument.Parse(Run(5000, "bounds")))
                return ReadRect(doc.RootElement);
        }

        static ScreenRect ReadRect(JsonElement e)
        {
            return new ScreenRect(
                (int)Math.Floor(e.GetProperty("x").GetDouble()),
                (int)Math.Floor(e.GetProperty("y").GetDouble()),
                (int)Math.Ceiling(e.GetProperty("w").GetDouble()),
                (int)Math.Ceiling(e.GetProperty("h").GetDouble())
            );
        }

        internal static string FormatRegion(JsonElement e)
        {
            double[] values =
            {
                e.GetProperty("x").GetDouble(),
                e.GetProperty("y").GetDouble(),
                e.GetProperty("w").GetDouble(),
                e.GetProperty("h").GetDouble(),
            };
            foreach (double value in values)
                if (!Double.IsFinite(value))
                    throw new InvalidDataException("영역 선택 좌표가 올바르지 않습니다.");
            if (values[2] < 1 || values[3] < 1)
                return null;
            return String.Join(
                ",",
                Array.ConvertAll(values, value => value.ToString("R", CultureInfo.InvariantCulture))
            );
        }

        public IReadOnlyList<CaptureWindowInfo> EnumerateWindows()
        {
            List<CaptureWindowInfo> list = new List<CaptureWindowInfo>();
            using (JsonDocument doc = JsonDocument.Parse(Run(10000, "windows")))
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    list.Add(
                        new CaptureWindowInfo
                        {
                            Handle = item.GetProperty("id").GetInt64(),
                            Title = item.GetProperty("title").GetString(),
                            Bounds = ReadRect(item),
                        }
                    );
            return list;
        }

        // 영역/창 선택은 helper의 비활성(nonactivating) 네이티브 패널이 맡는다. Avalonia 창은 앱을 활성화하므로 쓰지 않는다.
        // 그래서 ui 인자는 쓰지 않고, 선택 뒤 원래 앱 포커스를 복원할 필요도 없다.
        public void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete)
        {
            if (disposed)
                throw new ObjectDisposedException("캡처");
            if (!capabilities.Supports(request.Kind))
                throw new UnsupportedCaptureException(capabilities.UnsupportedReason);
            int begun = Volatile.Read(ref generation);
            if (request.Kind == CaptureKind.Window && (request.PickWindow || !request.ExplicitTarget))
            {
                ThreadPool.QueueUserWorkItem(
                    delegate
                    {
                        long id;
                        try
                        {
                            string output = RunAt(begun, 180000, "pick-window").Trim();
                            if (!Int64.TryParse(output, out id))
                                throw new InvalidDataException("창 선택 결과가 올바르지 않습니다.");
                        }
                        catch (OperationCanceledException)
                        {
                            complete(null, null, true);
                            return;
                        }
                        catch (Exception e)
                        {
                            complete(null, e, false);
                            return;
                        }
                        RunCapture(begun, request, "window", id.ToString(), null, complete);
                    }
                );
                return;
            }
            if (request.Kind == CaptureKind.Region)
            {
                ThreadPool.QueueUserWorkItem(
                    delegate
                    {
                        Raster image = null;
                        Exception failure = null;
                        bool cancelled = false;
                        try
                        {
                            image = RunFrozenRegion(begun, request).GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                        }
                        catch (Exception error)
                        {
                            failure = error;
                        }
                        complete(image, failure, cancelled);
                    }
                );
                return;
            }
            RunCapture(
                begun,
                request,
                request.Kind == CaptureKind.Screen ? "display" : "window",
                request.Kind == CaptureKind.Window ? request.Foreground.ToString() : null,
                null,
                complete
            );
        }

        // 선택 helper 종료로 패널이 회수된 뒤 단발 SCK를 시작한다. 별도 고정 대기는 두지 않는다.
        void RunCapture(
            int begun,
            CaptureRequest request,
            string kind,
            string windowId,
            string rect,
            Action<Raster, Exception, bool> complete
        )
        {
            ThreadPool.QueueUserWorkItem(
                delegate
                {
                    string path = Path.Combine(
                        Path.GetTempPath(),
                        "pickcanvas-" + Guid.NewGuid().ToString("N") + ".raw"
                    );
                    Raster image = null;
                    Exception failure = null;
                    try
                    {
                        List<string> args = new List<string> { "capture", "--kind", kind, "--out", path };
                        if (windowId != null)
                        {
                            args.Add("--id");
                            args.Add(windowId);
                        }
                        if (rect != null)
                        {
                            args.Add("--rect");
                            args.Add(rect);
                        }
                        RunAt(begun, 30000, args.ToArray());
                        image = ReadRaw(path);
                    }
                    catch (OperationCanceledException)
                    {
                        complete(null, null, true);
                        return;
                    }
                    catch (Exception e)
                    {
                        failure = e;
                    }
                    finally
                    {
                        try
                        {
                            File.Delete(path);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    complete(image, failure, false);
                }
            );
        }

        // helper 출력은 헤더 뒤 한 배열에 직접 읽는다. 임시 전체 파일 배열이나 BlockCopy를 만들지 않는다.
        internal static Raster ReadRaw(
            string path,
            int expectedWidth = 0,
            int expectedHeight = 0,
            bool privateFile = false
        )
        {
            using FileStream input = OpenRaw(path, privateFile);
            Span<byte> header = stackalloc byte[8];
            input.ReadExactly(header);
            int w = BinaryPrimitives.ReadInt32LittleEndian(header),
                h = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4)),
                n = ImageLimits.ByteCount(w, h);
            if ((expectedWidth != 0 && (w != expectedWidth || h != expectedHeight)) || input.Length != 8L + n)
                throw new InvalidDataException("캡처 helper 출력 길이 또는 크기가 올바르지 않습니다.");
            byte[] pixels = new byte[n];
            input.ReadExactly(pixels);
            if (input.ReadByte() != -1)
                throw new InvalidDataException("캡처 helper 출력에 추가 데이터가 있습니다.");
            return Raster.Own(w, h, pixels);
        }

        [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
        static extern int mkdir(string path, uint mode);

        // 명시적 stat64 ABI를 사용해 ARM64와 Intel의 기본 inode ABI 차이를 피한다.
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "lstat64", SetLastError = true)]
        static extern int lstat(string path, byte[] stat);

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat64", SetLastError = true)]
        static extern int fstat(int fd, byte[] stat);

        [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
        static extern int open(string path, int flags);

        [DllImport("/usr/lib/libSystem.B.dylib")]
        static extern uint getuid();

        static byte[] CheckPrivatePath(string path, bool directory, bool requirePrivate)
        {
            byte[] stat = new byte[256];
            if (lstat(path, stat) != 0)
                throw new IOException("캡처 임시 경로를 확인하지 못했습니다.");
            CheckStat(stat, directory, requirePrivate);
            return stat;
        }

        static void CheckStat(byte[] stat, bool directory, bool requirePrivate)
        {
            ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(stat.AsSpan(4));
            if (
                (mode & 0xf000) != (directory ? 0x4000 : 0x8000)
                || BinaryPrimitives.ReadUInt32LittleEndian(stat.AsSpan(16)) != getuid()
                || (
                    requirePrivate
                    && (
                        (mode & 0xfff) != (directory ? 0x1c0 : 0x180)
                        || (!directory && BinaryPrimitives.ReadUInt16LittleEndian(stat.AsSpan(6)) != 1)
                    )
                )
            )
                throw new InvalidDataException("캡처 임시 경로의 형식 또는 접근 권한이 올바르지 않습니다.");
        }

        static FileStream OpenRaw(string path, bool requirePrivate)
        {
            if (!OperatingSystem.IsMacOS())
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("캡처 결과가 일반 파일이 아닙니다.");
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            byte[] prior = CheckPrivatePath(path, false, requirePrivate);
            int fd = open(path, 0x100 | 0x4);
            if (fd < 0)
                throw new IOException("캡처 결과 파일을 안전하게 열지 못했습니다.");
            SafeFileHandle handle = new SafeFileHandle((IntPtr)fd, true);
            try
            {
                byte[] current = new byte[256];
                if (fstat(fd, current) != 0)
                    throw new IOException("캡처 결과 파일을 확인하지 못했습니다.");
                CheckStat(current, false, requirePrivate);
                if (
                    BinaryPrimitives.ReadUInt64LittleEndian(prior.AsSpan(8))
                        != BinaryPrimitives.ReadUInt64LittleEndian(current.AsSpan(8))
                    || BinaryPrimitives.ReadInt32LittleEndian(prior) != BinaryPrimitives.ReadInt32LittleEndian(current)
                )
                    throw new InvalidDataException("캡처 결과 파일이 변경되었습니다.");
                return new FileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        sealed class ProtocolReader
        {
            readonly Stream input;
            readonly byte[] buffer = new byte[4096];
            int index,
                count;
            internal bool Ended { get; private set; }

            internal ProtocolReader(Stream input)
            {
                this.input = input;
            }

            internal async Task<string> Line(CancellationToken token)
            {
                using MemoryStream line = new MemoryStream();
                while (true)
                {
                    if (index == count)
                    {
                        count = await input.ReadAsync(buffer, token);
                        index = 0;
                        if (count == 0)
                        {
                            Ended = true;
                            if (line.Length == 0)
                                return null;
                            throw new InvalidDataException("캡처 응답 줄이 끝나지 않았습니다.");
                        }
                    }
                    byte value = buffer[index++];
                    if (value == 10)
                        return new UTF8Encoding(false, true).GetString(line.GetBuffer(), 0, checked((int)line.Length));
                    if (line.Length >= 65536)
                        throw new InvalidDataException("캡처 응답이 길이 제한을 초과했습니다.");
                    line.WriteByte(value);
                }
            }
        }

        static async Task<string> ReadErrors(StreamReader reader)
        {
            char[] buffer = new char[4096];
            StringBuilder text = new StringBuilder();
            int n;
            while ((n = await reader.ReadAsync(buffer)) != 0)
                if (text.Length < 16384)
                    text.Append(buffer, 0, Math.Min(n, 16384 - text.Length));
            return text.ToString();
        }

        static JsonElement Message(string line, string status, string nonce, string snapshotId = null)
        {
            if (line == null)
                throw new InvalidDataException("캡처 응답이 누락되었습니다.");
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            UniqueProperties(root);
            if (
                root.ValueKind != JsonValueKind.Object
                || Integer(root, "schema") != 1
                || Text(root, "status") != status
                || Text(root, "nonce") != nonce
                || !Guid.TryParseExact(Text(root, "snapshotId"), "D", out Guid id)
                || (snapshotId != null && Text(root, "snapshotId") != snapshotId)
            )
                throw new InvalidDataException("캡처 응답의 요청 식별자가 올바르지 않습니다.");
            return root.Clone();
        }

        static void UniqueProperties(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new InvalidDataException("캡처 응답에 중복 필드가 있습니다.");
                    UniqueProperties(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in value.EnumerateArray())
                    UniqueProperties(item);
        }

        static string Text(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("캡처 응답의 문자열이 올바르지 않습니다: " + name);
            return value.GetString();
        }

        static long Integer(JsonElement root, string name)
        {
            if (
                !root.TryGetProperty(name, out JsonElement value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt64(out long n)
            )
                throw new InvalidDataException("캡처 응답의 정수가 올바르지 않습니다: " + name);
            return n;
        }

        static double Number(JsonElement root, string name)
        {
            if (
                !root.TryGetProperty(name, out JsonElement value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetDouble(out double n)
                || !Double.IsFinite(n)
            )
                throw new InvalidDataException("캡처 화면 좌표가 올바르지 않습니다: " + name);
            return n;
        }

        static Dictionary<long, (int width, int height)> Plan(JsonElement plan, out long reservation)
        {
            if (
                !plan.TryGetProperty("screens", out JsonElement screens)
                || screens.ValueKind != JsonValueKind.Array
                || screens.GetArrayLength() < 1
                || screens.GetArrayLength() > 16
            )
                throw new InvalidDataException("캡처 화면 목록이 올바르지 않습니다.");
            Dictionary<long, (int width, int height)> result = new Dictionary<long, (int, int)>();
            long sum = 0,
                max = 0;
            foreach (JsonElement screen in screens.EnumerateArray())
            {
                long id = Integer(screen, "displayId"),
                    w = Integer(screen, "width"),
                    h = Integer(screen, "height");
                if (
                    id < 1
                    || id > UInt32.MaxValue
                    || w < 1
                    || w > 12000
                    || h < 1
                    || h > 12000
                    || result.ContainsKey(id)
                )
                    throw new InvalidDataException("캡처 화면 크기 또는 식별자가 올바르지 않습니다.");
                long bytes = ImageLimits.ByteCount((int)w, (int)h);
                double scale = Number(screen, "scale");
                if (
                    scale < 0.25
                    || scale > 16
                    || !screen.TryGetProperty("frame", out JsonElement frame)
                    || frame.ValueKind != JsonValueKind.Object
                )
                    throw new InvalidDataException("캡처 화면 배율이 올바르지 않습니다.");
                double x = Number(frame, "x"),
                    y = Number(frame, "y"),
                    fw = Number(frame, "w"),
                    fh = Number(frame, "h");
                if (
                    fw <= 0
                    || fh <= 0
                    || fw > 48000
                    || fh > 48000
                    || Math.Abs(x) > Int32.MaxValue
                    || Math.Abs(y) > Int32.MaxValue
                    || !Double.IsFinite(x + fw)
                    || !Double.IsFinite(y + fh)
                    || Math.Ceiling(fw * scale) != w
                    || Math.Ceiling(fh * scale) != h
                )
                    throw new InvalidDataException("캡처 화면 범위 또는 원래 픽셀 배율이 올바르지 않습니다.");
                if (
                    screen.TryGetProperty("rotation", out JsonElement rotation)
                    && (
                        !rotation.TryGetDouble(out double angle) || !Double.IsFinite(angle) || angle < 0 || angle >= 360
                    )
                )
                    throw new InvalidDataException("캡처 화면 회전이 올바르지 않습니다.");
                sum = checked(sum + bytes);
                max = Math.Max(max, bytes);
                result.Add(id, ((int)w, (int)h));
            }
            reservation = checked(sum * 2 + max + 8 * 1024 * 1024);
            if (
                Integer(plan, "snapshotBytes") != sum
                || Integer(plan, "reservationBytes") != reservation
                || reservation > ImageLimits.MaxWorkspaceBytes
            )
                throw new InvalidDataException("캡처 메모리 예약 계획이 올바르지 않습니다.");
            return result;
        }

        static JsonElement Clock(JsonElement message)
        {
            if (
                !message.TryGetProperty("clockDomain", out JsonElement domain)
                || !message.TryGetProperty("timings", out JsonElement timings)
                || timings.ValueKind != JsonValueKind.Object
            )
                throw new InvalidDataException("캡처 계측 정보가 누락되었습니다.");
            bool ok =
                domain.ValueKind == JsonValueKind.String
                    ? domain.GetString() == "mach_continuous_time"
                    : domain.ValueKind == JsonValueKind.Object
                        && Text(domain, "name") == "mach_continuous_time"
                        && Integer(domain, "numer") > 0
                        && Integer(domain, "numer") <= UInt32.MaxValue
                        && Integer(domain, "denom") > 0
                        && Integer(domain, "denom") <= UInt32.MaxValue;
            if (!ok)
                throw new InvalidDataException("캡처 계측의 시계 영역이 올바르지 않습니다.");
            if (
                domain.ValueKind == JsonValueKind.Object
                && (Integer(domain, "numer") != CaptureClock.Numer || Integer(domain, "denom") != CaptureClock.Denom)
            )
                throw new InvalidDataException("캡처 계측의 시간 단위가 일치하지 않습니다.");
            if (
                domain.ValueKind == JsonValueKind.String
                && (
                    Integer(timings, "timebaseNumer") != CaptureClock.Numer
                    || Integer(timings, "timebaseDenom") != CaptureClock.Denom
                )
            )
                throw new InvalidDataException("캡처 계측의 시간 단위가 일치하지 않습니다.");
            return domain;
        }

        static (int width, int height) Result(
            JsonElement message,
            Dictionary<long, (int width, int height)> screens,
            string snapshotId
        )
        {
            long w = Integer(message, "width"),
                h = Integer(message, "height");
            if (
                w < 1
                || w > 12000
                || h < 1
                || h > 12000
                || Integer(message, "rawBytes") != 8L + ImageLimits.ByteCount((int)w, (int)h)
                || Text(message, "drawnSnapshotId") != snapshotId
                || !screens.TryGetValue(Integer(message, "selectedDisplayId"), out var screen)
                || w > screen.width
                || h > screen.height
            )
                throw new InvalidDataException("캡처 결과의 원본 또는 크기가 올바르지 않습니다.");
            if (message.TryGetProperty("sourceRectPixels", out JsonElement rect))
            {
                long x = Integer(rect, "x"),
                    y = Integer(rect, "y");
                if (
                    x < 0
                    || y < 0
                    || Integer(rect, "w") != w
                    || Integer(rect, "h") != h
                    || x > screen.width - w
                    || y > screen.height - h
                )
                    throw new InvalidDataException("캡처 결과가 원본 픽셀 범위를 벗어났습니다.");
            }
            return ((int)w, (int)h);
        }

        async Task<Raster> RunFrozenRegion(int begun, CaptureRequest request)
        {
            string nonce = request.RequestId.ToString("D"),
                directory = Path.Combine(Path.GetTempPath(), "pickcanvas-region-" + Guid.NewGuid().ToString("N")),
                path = Path.Combine(directory, "result.raw");
            if (mkdir(directory, 0x1c0) != 0)
                throw new IOException("캡처 전용 임시 폴더를 만들지 못했습니다.");
            Process process = null;
            ProtocolReader reader = null;
            Task<string> errors = null;
            IDisposable nativeReference = null;
            bool admissionOpen = true;
            byte[] directoryIdentity = new byte[256];
            using CancellationTokenSource deadline = new CancellationTokenSource(180000);
            try
            {
                directoryIdentity = CheckPrivatePath(directory, true, true);
                VerifyCaptureHelper(helper, contractBaseDirectory);
                ProcessStartInfo info = new ProcessStartInfo(helper)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string arg in new[] { "region-capture", "--out", path, "--nonce", nonce })
                    info.ArgumentList.Add(arg);
                lock (gate)
                {
                    if (disposed || generation != begun)
                        throw new OperationCanceledException();
                    process = Process.Start(info) ?? throw new IOException("캡처 helper를 시작하지 못했습니다.");
                    running = process;
                    regionCancellation = deadline;
                }
                errors = ReadErrors(process.StandardError);
                reader = new ProtocolReader(process.StandardOutput.BaseStream);
                JsonElement plan = Message(await reader.Line(deadline.Token), "plan", nonce);
                string snapshotId = Text(plan, "snapshotId");
                var screens = Plan(plan, out long reservation);
                TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                dispatcher.Post(() =>
                {
                    lock (gate)
                    {
                        if (
                            !admissionOpen
                            || disposed
                            || generation != begun
                            || deadline.IsCancellationRequested
                            || process.HasExited
                        )
                        {
                            admitted.TrySetCanceled();
                            return;
                        }
                        try
                        {
                            if (!request.TryReserve(reservation, out nativeReference))
                                admitted.TrySetCanceled();
                            else
                                admitted.TrySetResult(true);
                        }
                        catch (Exception error)
                        {
                            admitted.TrySetException(error);
                        }
                    }
                });
                Task exited = process.WaitForExitAsync();
                Task admissionOrExit = await Task.WhenAny(admitted.Task, exited).WaitAsync(deadline.Token);
                if (admissionOrExit == exited)
                {
                    ThrowRegionExit(process.ExitCode, await errors);
                    throw new InvalidDataException("캡처 helper가 입장 전에 종료되었습니다.");
                }
                await admitted.Task.WaitAsync(deadline.Token);
                lock (gate)
                    if (disposed || generation != begun || deadline.IsCancellationRequested)
                        throw new OperationCanceledException();
                string ack = JsonSerializer.Serialize(
                    new
                    {
                        schema = 1,
                        status = "admitted",
                        nonce,
                        snapshotId,
                        reservationBytes = reservation,
                    }
                );
                if (Encoding.UTF8.GetByteCount(ack) > 4096)
                    throw new InvalidDataException("캡처 입장 응답이 너무 큽니다.");
                await process.StandardInput.WriteLineAsync(ack.AsMemory(), deadline.Token);
                await process.StandardInput.FlushAsync(deadline.Token);
                process.StandardInput.Close();
                JsonElement frozen = Message(await reader.Line(deadline.Token), "frozen", nonce, snapshotId);
                JsonElement clock = Clock(frozen);
                request.Timing.Frozen = frozen;
                request.Timing.SnapshotId = snapshotId;
                JsonElement result = Message(await reader.Line(deadline.Token), "pass", nonce, snapshotId);
                Clock(result);
                if (!JsonElement.DeepEquals(clock, result.GetProperty("clockDomain")))
                    throw new InvalidDataException("캡처 계측의 시계 영역이 변경되었습니다.");
                var output = Result(result, screens, snapshotId);
                if (await reader.Line(deadline.Token) != null)
                    throw new InvalidDataException("캡처 응답에 추가 상태가 있습니다.");
                await process.WaitForExitAsync(deadline.Token);
                string stderr = await errors;
                if (disposed || generation != begun)
                    throw new OperationCanceledException();
                if (process.ExitCode != 0)
                    ThrowRegionExit(process.ExitCode, stderr);
                VerifyCaptureHelper(helper, contractBaseDirectory);
                CheckPrivatePath(directory, true, true);
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length != 1 || entries[0] != path)
                    throw new InvalidDataException("캡처 결과에 미완료 임시 파일이 있습니다.");
                request.ResizeReservation(ImageLimits.ByteCount(output.width, output.height));
                Raster image = ReadRaw(path, output.width, output.height, true);
                if (disposed || generation != begun)
                    throw new OperationCanceledException();
                request.Timing.NativeResult = result;
                return image;
            }
            catch (OperationCanceledException)
                when (!disposed && generation == begun && deadline.IsCancellationRequested)
            {
                throw new TimeoutException("고정 화면 캡처 시간이 초과되었습니다.");
            }
            catch (Exception)
            {
                if (disposed || generation != begun)
                    throw new OperationCanceledException();
                // pipe EOF와 프로세스 종료 관측은 별개다. 정상 취소/권한 종료의 짧은 정리를 기다려 원래 코드를 보존한다.
                if (reader?.Ended == true && process != null && !process.HasExited)
                {
                    try
                    {
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
                    }
                    catch (TimeoutException) { }
                }
                if (process != null && process.HasExited && process.ExitCode != 0)
                    ThrowRegionExit(process.ExitCode, errors == null ? "" : await errors);
                throw;
            }
            finally
            {
                lock (gate)
                {
                    admissionOpen = false;
                    if (Object.ReferenceEquals(running, process))
                    {
                        running = null;
                        regionCancellation = null;
                    }
                }
                try
                {
                    if (process != null)
                    {
                        if (!process.HasExited)
                        {
                            try
                            {
                                process.Kill(true);
                            }
                            catch (InvalidOperationException) { }
                            await process.WaitForExitAsync();
                        }
                        process.Dispose();
                    }
                }
                finally
                {
                    try
                    {
                        byte[] current = new byte[256];
                        if (lstat(directory, current) != 0)
                            throw new IOException("캡처 전용 임시 폴더 정리에 실패했습니다.");
                        if ((BinaryPrimitives.ReadUInt16LittleEndian(current.AsSpan(4)) & 0xf000) == 0xa000)
                        {
                            File.Delete(directory);
                        }
                        else
                        {
                            CheckStat(current, true, false);
                            if (
                                BinaryPrimitives.ReadUInt64LittleEndian(current.AsSpan(8))
                                != BinaryPrimitives.ReadUInt64LittleEndian(directoryIdentity.AsSpan(8))
                            )
                                throw new IOException("변경된 캡처 임시 폴더는 정리하지 않았습니다.");
                            foreach (string entry in Directory.GetFileSystemEntries(directory))
                            {
                                if (
                                    (File.GetAttributes(entry) & FileAttributes.Directory) != 0
                                    && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0
                                )
                                    Directory.Delete(entry, true);
                                else
                                    File.Delete(entry);
                            }
                            Directory.Delete(directory);
                        }
                    }
                    finally
                    {
                        nativeReference?.Dispose();
                    }
                }
            }
        }

        static void ThrowRegionExit(int code, string message)
        {
            if (code == CancelledExit)
                throw new OperationCanceledException();
            if (code == PermissionDeniedExit)
                throw new InvalidOperationException(
                    "화면 기록 권한이 없습니다. 시스템 설정에서 PickCanvas의 화면 기록을 허용하십시오."
                );
            throw new IOException(
                "고정 화면 캡처에 실패했습니다: "
                    + (String.IsNullOrWhiteSpace(message) ? "종료 코드 " + code : message.Trim())
            );
        }

        public void Cancel()
        {
            lock (gate)
            {
                Interlocked.Increment(ref generation);
                regionCancellation?.Cancel();
                if (running != null)
                {
                    try
                    {
                        running.Kill(true);
                    }
                    catch (InvalidOperationException) { }
                }
            }
        }

        public void Dispose()
        {
            disposed = true;
            Cancel();
        }
    }

    internal sealed class MacHotkeyRegistrar : IHotkeyRegistrar
    {
        const uint ClassKeyboard = 0x6B657962,
            HotKeyPressed = 5,
            ParamDirectObject = 0x2D2D2D2D,
            TypeHotKeyId = 0x686B6964,
            Signature = 0x504B4356;
        const uint Cmd = 0x100,
            Shift = 0x200,
            Option = 0x800,
            Control = 0x1000,
            Exclusive = 1;
        const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

        [StructLayout(LayoutKind.Sequential)]
        struct EventHotKeyID
        {
            public uint signature,
                id;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct EventTypeSpec
        {
            public uint eventClass,
                eventKind;
        }

        delegate int EventHandler(IntPtr next, IntPtr evt, IntPtr userData);

        [DllImport(Carbon)]
        static extern IntPtr GetApplicationEventTarget();

        [DllImport(Carbon)]
        static extern int InstallEventHandler(
            IntPtr target,
            IntPtr handler,
            uint count,
            EventTypeSpec[] types,
            IntPtr userData,
            out IntPtr reference
        );

        [DllImport(Carbon)]
        static extern int RemoveEventHandler(IntPtr reference);

        [DllImport(Carbon)]
        static extern int RegisterEventHotKey(
            uint key,
            uint modifiers,
            EventHotKeyID id,
            IntPtr target,
            uint options,
            out IntPtr reference
        );

        [DllImport(Carbon)]
        static extern int UnregisterEventHotKey(IntPtr reference);

        [DllImport(Carbon)]
        static extern int GetEventParameter(
            IntPtr evt,
            uint name,
            uint type,
            IntPtr actualType,
            uint size,
            IntPtr actualSize,
            out EventHotKeyID data
        );

        static readonly Dictionary<uint, uint> KeyCodes = BuildKeyCodes();

        static Dictionary<uint, uint> BuildKeyCodes()
        {
            Dictionary<uint, uint> map = new Dictionary<uint, uint>();
            uint[] letters =
            {
                0,
                11,
                8,
                2,
                14,
                3,
                5,
                4,
                34,
                38,
                40,
                37,
                46,
                45,
                31,
                35,
                12,
                15,
                1,
                17,
                32,
                9,
                13,
                7,
                16,
                6,
            };
            for (uint i = 0; i < 26; i++)
                map[0x41 + i] = letters[i];
            uint[] digits = { 29, 18, 19, 20, 21, 23, 22, 26, 28, 25 };
            for (uint i = 0; i < 10; i++)
                map[0x30 + i] = digits[i];
            uint[] functions = { 122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111 };
            for (uint i = 0; i < 12; i++)
                map[0x70 + i] = functions[i];
            return map;
        }

        internal static uint ToCarbonModifiers(uint common)
        {
            return ((common & HotkeyModifiers.Meta) != 0 ? Cmd : 0)
                | ((common & HotkeyModifiers.Alt) != 0 ? Option : 0)
                | ((common & HotkeyModifiers.Ctrl) != 0 ? Control : 0)
                | ((common & HotkeyModifiers.Shift) != 0 ? Shift : 0);
        }

        internal static bool TryKeyCode(uint virtualKey, out uint code)
        {
            return KeyCodes.TryGetValue(virtualKey, out code);
        }

        readonly Dictionary<IntPtr, CaptureKind> refs = new Dictionary<IntPtr, CaptureKind>();
        readonly Dictionary<uint, CaptureKind> byId = new Dictionary<uint, CaptureKind>();
        EventHandler handlerDelegate;
        IntPtr handlerRef;
        Action<CaptureKind> pressed;
        bool disposed;

        public string[] Register(IList<KeyValuePair<CaptureKind, CaptureHotkey>> hotkeys, Action<CaptureKind> callback)
        {
            if (disposed)
                throw new ObjectDisposedException("MacHotkeyRegistrar");
            try
            {
                pressed = callback;
                if (handlerRef == IntPtr.Zero)
                {
                    handlerDelegate = OnEvent;
                    int status = InstallEventHandler(
                        GetApplicationEventTarget(),
                        Marshal.GetFunctionPointerForDelegate(handlerDelegate),
                        1,
                        new[]
                        {
                            new EventTypeSpec { eventClass = ClassKeyboard, eventKind = HotKeyPressed },
                        },
                        IntPtr.Zero,
                        out handlerRef
                    );
                    if (status != 0)
                    {
                        handlerRef = IntPtr.Zero;
                        return new[]
                        {
                            "캡처 단축키를 초기화할 수 없습니다. 앱을 다시 실행하십시오. (OSStatus " + status + ")",
                        };
                    }
                }
                foreach (KeyValuePair<CaptureKind, CaptureHotkey> pair in hotkeys)
                {
                    uint code;
                    if (!TryKeyCode(pair.Value.VirtualKey, out code))
                    {
                        List<string> m = new List<string> { "지원하지 않는 단축키입니다." };
                        m.AddRange(Unregister());
                        return m.ToArray();
                    }
                    IntPtr reference;
                    int result = RegisterEventHotKey(
                        code,
                        ToCarbonModifiers(pair.Value.Modifiers),
                        new EventHotKeyID { signature = Signature, id = (uint)pair.Key + 1 },
                        GetApplicationEventTarget(),
                        Exclusive,
                        out reference
                    );
                    if (result != 0)
                    {
                        List<string> messages = new List<string>
                        {
                            "단축키를 등록하지 못했습니다. 다른 앱에서 사용 중인지 확인하십시오. ("
                                + pair.Key
                                + ", OSStatus "
                                + result
                                + ")",
                        };
                        messages.AddRange(Unregister());
                        return messages.ToArray();
                    }
                    refs[reference] = pair.Key;
                    byId[(uint)pair.Key + 1] = pair.Key;
                }
                return new string[0];
            }
            catch (Exception e)
            {
                return new[] { e.Message };
            }
        }

        int OnEvent(IntPtr next, IntPtr evt, IntPtr userData)
        {
            EventHotKeyID id;
            if (
                GetEventParameter(evt, ParamDirectObject, TypeHotKeyId, IntPtr.Zero, 8, IntPtr.Zero, out id) != 0
                || id.signature != Signature
            )
                return -9874; // eventNotHandledErr
            CaptureKind kind;
            if (!byId.TryGetValue(id.id, out kind))
                return -9874;
            Action<CaptureKind> callback = pressed;
            if (callback != null)
                callback(kind);
            return 0;
        }

        public string[] Unregister()
        {
            List<string> warnings = new List<string>();
            foreach (IntPtr reference in new List<IntPtr>(refs.Keys))
            {
                int status = UnregisterEventHotKey(reference);
                if (status == 0)
                {
                    CaptureKind kind = refs[reference];
                    refs.Remove(reference);
                    byId.Remove((uint)kind + 1);
                }
                else
                    warnings.Add("단축키 해제에 실패했습니다: OSStatus " + status);
            }
            return warnings.ToArray();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            Unregister();
            disposed = true;
            if (handlerRef != IntPtr.Zero)
            {
                RemoveEventHandler(handlerRef);
                handlerRef = IntPtr.Zero;
            }
        }
    }
}
