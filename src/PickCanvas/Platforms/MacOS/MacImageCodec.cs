using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PickCanvas
{
    // ImageIO의 Mac 기본 HEIC 코덱을 사용한다. 화면 권한·일반 클립보드는 사용하지 않는다.
    internal static class MacImageCodec
    {
        internal static byte[] Convert(
            byte[] input,
            bool encode,
            double quality = .9,
            CancellationToken cancellation = default
        ) => Run(input, encode ? "encode-heic" : "decode-image", quality, cancellation);

        internal static long DecodedBytes(byte[] input)
        {
            using JsonDocument info = JsonDocument.Parse(Run(input, "image-info", .9, default));
            return ImageLimits.ByteCount(
                info.RootElement.GetProperty("width").GetInt32(),
                info.RootElement.GetProperty("height").GetInt32()
            );
        }

        static byte[] Run(byte[] input, string command, double quality, CancellationToken cancellation)
        {
            if (!OperatingSystem.IsMacOS())
                throw new PlatformNotSupportedException("HEIC 변환은 macOS에서 지원합니다.");
            ImageLimits.CheckFileLength(input.LongLength);
            string helper = MacCaptureBackend.FindHelper()
                ?? throw new FileNotFoundException("macOS 이미지 변환 helper를 찾을 수 없습니다.");
            ProcessStartInfo info = new ProcessStartInfo(helper)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add(command);
            info.ArgumentList.Add("--quality");
            info.ArgumentList.Add(quality.ToString("R", CultureInfo.InvariantCulture));
            using Process process = Process.Start(info)
                ?? throw new IOException("이미지 변환 helper를 시작하지 못했습니다.");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using MemoryStream output = new MemoryStream();
            Task read = ReadOutput(),
                write = WriteInput();
            Task<string> error = process.StandardError.ReadToEndAsync();
            try
            {
                Task.WhenAll(read, write, process.WaitForExitAsync(timeout.Token)).GetAwaiter().GetResult();
                string detail = error.GetAwaiter().GetResult().Trim();
                if (process.ExitCode != 0)
                    throw new IOException("이미지 변환 실패: " + detail);
                return output.ToArray();
            }
            catch (OperationCanceledException ex)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new TimeoutException("이미지 변환 시간이 초과되었습니다.", ex);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    process.WaitForExit();
                }
            }
            async Task WriteInput()
            {
                await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            async Task ReadOutput()
            {
                byte[] buffer = new byte[64 * 1024];
                int n;
                while (
                    (n = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false))
                    > 0
                )
                {
                    ImageLimits.CheckFileLength(output.Length + n);
                    await output.WriteAsync(buffer.AsMemory(0, n), timeout.Token).ConfigureAwait(false);
                }
            }
        }
    }
}
