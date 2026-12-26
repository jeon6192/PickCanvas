using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PickCanvas
{
    // Avalonia의 Mac 이미지 공급은 지연되므로 using Bitmap + no-op Flush로는 수명을 보장하지 못한다.
    // 기존 helper가 PNG/TIFF 바이트를 NSPasteboard에 즉시 게시하며 일반/자동 복사를 같은 gate로 직렬화한다.
    internal static class MacClipboard
    {
        internal sealed class ClipboardTiming
        {
            public int Width { get; internal set; }
            public int Height { get; internal set; }
            public double GateWaitMs { get; internal set; }
            public double ProcessStartMs { get; internal set; }
            public double PngPipeMs { get; internal set; }
            public double HelperTailMs { get; internal set; }
            public double TotalMs { get; internal set; }
            public bool Succeeded { get; internal set; }
            public JsonElement? HelperTimings { get; internal set; }
        }

        internal static ClipboardTiming LastTiming { get; private set; }
        static readonly SemaphoreSlim copyGate = new SemaphoreSlim(1, 1);

        internal static async Task SetImageAsync(
            Raster image,
            Func<bool> allowed,
            string pasteboardName = null,
            Guid? editableToken = null,
            Action published = null
        )
        {
            Stopwatch watch = Stopwatch.StartNew();
            ClipboardTiming timing = new ClipboardTiming { Width = image.W, Height = image.H };
            try
            {
                await Serialize(async () =>
                {
                    timing.GateWaitMs = watch.Elapsed.TotalMilliseconds;
                    await PublishAsync(image, allowed, pasteboardName, timing, editableToken);
                    timing.Succeeded = true;
                    published?.Invoke();
                });
            }
            finally
            {
                timing.TotalMs = watch.Elapsed.TotalMilliseconds;
                LastTiming = timing;
            }
        }

        // gate에 먼저 등록해야 인코딩 완료 순서가 수동/자동 요청 순서를 뒤집지 않는다.
        internal static async Task SetImageAsync(
            Raster image,
            Func<bool> allowed,
            Func<Raster, byte[]> encode,
            Func<byte[], Task> publish,
            Action published = null
        )
        {
            await Serialize(async () =>
            {
                if (!allowed())
                    throw new InvalidOperationException("창이 닫혀 이미지를 복사하지 않았습니다.");
                byte[] png = await Task.Run(() => encode(image));
                if (!allowed())
                    throw new InvalidOperationException("창이 닫혀 이미지를 복사하지 않았습니다.");
                await publish(png);
                published?.Invoke();
            });
        }

        static async Task Serialize(Func<Task> copy)
        {
            await copyGate.WaitAsync();
            try
            {
                await copy();
            }
            finally
            {
                copyGate.Release();
            }
        }

        // 동기 PNG 코덱의 write도 비동기 pipe의 deadline을 적용하며 worker 안에서만 대기한다.
        sealed class DeadlineStream : Stream
        {
            readonly Stream output;
            readonly CancellationToken cancellation;

            internal DeadlineStream(Stream output, CancellationToken cancellation)
            {
                this.output = output;
                this.cancellation = cancellation;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                output.WriteAsync(buffer.AsMemory(offset, count), cancellation).AsTask().GetAwaiter().GetResult();

            public override void Flush() => output.FlushAsync(cancellation).GetAwaiter().GetResult();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }

        internal static Task WriteImageAsync(Raster image, Stream output, CancellationToken cancellation = default)
        {
            // 임시 전달 PNG의 무손실 압축 CPU를 줄인다. 픽셀·해상도는 같고 보관 PNG의 압축은 유지한다.
            return Task.Run(
                () =>
                {
                    using DeadlineStream stream = new DeadlineStream(output, cancellation);
                    PngCodec.EncodeTo(image, stream, cancellation, CompressionLevel.NoCompression);
                },
                cancellation
            );
        }

        static async Task PublishAsync(
            Raster image,
            Func<bool> allowed,
            string pasteboardName,
            ClipboardTiming timing,
            Guid? editableToken
        )
        {
            if (!allowed())
                throw new InvalidOperationException("창이 닫혀 이미지를 복사하지 않았습니다.");
            string helper = MacCaptureBackend.FindHelper()
                ?? throw new FileNotFoundException("macOS 이미지 복사 helper를 찾을 수 없습니다.");
            ProcessStartInfo info = new ProcessStartInfo(helper)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("copy-image");
            if (editableToken.HasValue)
            {
                info.ArgumentList.Add("--editable-token");
                info.ArgumentList.Add(editableToken.Value.ToString("D"));
            }
            if (pasteboardName != null)
            {
                info.ArgumentList.Add("--pasteboard");
                info.ArgumentList.Add(pasteboardName);
            }
            Stopwatch start = Stopwatch.StartNew();
            using Process process = Process.Start(info)
                ?? throw new IOException("이미지 복사 helper를 시작하지 못했습니다.");
            timing.ProcessStartMs = start.Elapsed.TotalMilliseconds;
            using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<string> output = process.StandardOutput.ReadToEndAsync(),
                error = process.StandardError.ReadToEndAsync();
            try
            {
                Stopwatch pipe = Stopwatch.StartNew();
                try
                {
                    await WriteImageAsync(image, process.StandardInput.BaseStream, deadline.Token);
                }
                finally
                {
                    timing.PngPipeMs = pipe.Elapsed.TotalMilliseconds;
                }
                // helper는 EOF까지 읽은 뒤 게시한다. 취소된 인코딩에는 EOF를 보내기 전에 helper를 종료한다.
                if (!allowed())
                    throw new InvalidOperationException("창이 닫혀 이미지를 복사하지 않았습니다.");
                process.StandardInput.Close();
                Stopwatch tail = Stopwatch.StartNew();
                try
                {
                    await process.WaitForExitAsync(deadline.Token);
                }
                finally
                {
                    timing.HelperTailMs = tail.Elapsed.TotalMilliseconds;
                }
                string reply = await output;
                string message = (await error).Trim();
                if (process.ExitCode != 0)
                    throw new IOException("이미지 복사 실패: " + message);
                // 프로세스 종료만으로 준비 성공을 알리지 않는다. 게시한 크기·두 형식·토큰을 확인한다.
                try
                {
                    using JsonDocument contract = JsonDocument.Parse(reply);
                    JsonElement root = contract.RootElement;
                    if (
                        root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("status", out JsonElement status)
                        || status.ValueKind != JsonValueKind.String
                        || status.GetString() != "pass"
                        || !root.TryGetProperty("width", out JsonElement width)
                        || width.ValueKind != JsonValueKind.Number
                        || !width.TryGetInt32(out int w)
                        || w != image.W
                        || !root.TryGetProperty("height", out JsonElement height)
                        || height.ValueKind != JsonValueKind.Number
                        || !height.TryGetInt32(out int h)
                        || h != image.H
                        || !root.TryGetProperty("formats", out JsonElement formats)
                        || formats.ValueKind != JsonValueKind.Array
                    )
                        throw new IOException("이미지 복사 helper의 게시 완료 응답을 확인하지 못했습니다.");
                    bool png = false,
                        tiff = false,
                        marker = false;
                    foreach (JsonElement format in formats.EnumerateArray())
                        if (format.ValueKind == JsonValueKind.String)
                        {
                            png |= format.GetString() == "public.png";
                            tiff |= format.GetString() == "public.tiff";
                            marker |= format.GetString() == "local.personal.PickCanvas.editable-token";
                        }
                    if (!png || !tiff)
                        throw new IOException("이미지 복사 helper의 PNG/TIFF 게시를 확인하지 못했습니다.");
                    if (
                        editableToken.HasValue
                        && (
                            !marker
                            || !root.TryGetProperty("editableToken", out JsonElement token)
                            || token.ValueKind != JsonValueKind.String
                            || token.GetString() != editableToken.Value.ToString("D")
                        )
                    )
                        throw new IOException("이미지 복사 helper의 편집 토큰 게시를 확인하지 못했습니다.");
                    if (
                        root.TryGetProperty("timingsMs", out JsonElement details)
                        && details.ValueKind == JsonValueKind.Object
                    )
                        timing.HelperTimings = details.Clone();
                }
                catch (JsonException invalid)
                {
                    throw new IOException("이미지 복사 helper의 게시 완료 응답이 올바르지 않습니다.", invalid);
                }
            }
            catch (OperationCanceledException timeout)
            {
                throw new TimeoutException("이미지 복사 시간이 초과되었습니다.", timeout);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync();
                }
            }
        }

        internal static long ChangeCount()
        {
            IntPtr board = Send(GetClass("NSPasteboard"), Selector("generalPasteboard"));
            if (board == IntPtr.Zero)
                throw new IOException("클립보드 변경 세대를 확인하지 못했습니다.");
            return Send(board, Selector("changeCount")).ToInt64();
        }

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
        static extern IntPtr GetClass(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
        static extern IntPtr Selector(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    }
}
