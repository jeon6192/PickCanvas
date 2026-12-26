using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PickCanvas
{
    internal interface IWindowsClipboardApi
    {
        bool IsOwner(IntPtr owner);
        bool Open(IntPtr owner);
        bool Empty();
        IntPtr Set(uint format, IntPtr handle);
        bool Close();
        Task RetryDelay();
    }

    // Avalonia 12.1.4의 CF_BITMAP 변환은 빈 메모리 DC에서 1비트 비트맵을 만든다.
    // PNG와 CF_DIB를 미리 완성해 전달하고 CF_BITMAP 합성은 Windows에 맡긴다.
    internal static class WindowsClipboard
    {
        const uint DibFormat = 8;
        static readonly SemaphoreSlim copyGate = new SemaphoreSlim(1, 1);

        sealed class NativeApi : IWindowsClipboardApi
        {
            public bool IsOwner(IntPtr owner) => IsWindow(owner);

            public bool Open(IntPtr owner) => OpenClipboard(owner);

            public bool Empty() => EmptyClipboard();

            public IntPtr Set(uint format, IntPtr handle) => SetClipboardData(format, handle);

            public bool Close() => CloseClipboard();

            public Task RetryDelay() => Task.Delay(25);
        }

        internal sealed class PreparedImage : IDisposable
        {
            internal sealed class Format
            {
                internal uint Id;
                internal IntPtr Handle;
            }

            internal readonly List<Format> Formats = new List<Format>();

            internal void Transfer(Func<uint, IntPtr, IntPtr> publish)
            {
                foreach (Format format in Formats)
                {
                    if (format.Handle == IntPtr.Zero)
                        throw new InvalidOperationException("이미 전달한 이미지입니다.");
                    if (publish(format.Id, format.Handle) == IntPtr.Zero)
                        throw Error("이미지 형식을 클립보드에 전달하지 못했습니다.");
                    format.Handle = IntPtr.Zero;
                }
            }

            public void Dispose()
            {
                foreach (Format format in Formats)
                {
                    if (format.Handle == IntPtr.Zero)
                        continue;
                    GlobalFree(format.Handle);
                    format.Handle = IntPtr.Zero;
                }
            }
        }

        internal static async Task SetImageAsync(
            Raster image,
            IntPtr owner,
            Func<bool> allowed,
            IWindowsClipboardApi api = null,
            Guid? editableToken = null,
            Action published = null
        )
        {
            if (owner == IntPtr.Zero)
                throw new InvalidOperationException("이미지를 복사할 창이 없습니다.");
            api ??= new NativeApi();
            await copyGate.WaitAsync();
            try
            {
                CheckOwner();
                using PreparedImage prepared = Prepare(image, editableToken);
                // 다른 프로그램이 잠시 점유한 경우에만 제한적으로 재시도한다.
                for (int attempt = 0; ; attempt++)
                {
                    CheckOwner();
                    if (api.Open(owner))
                        break;
                    if (attempt == 11)
                        throw Error("클립보드를 사용할 수 없습니다. 잠시 후 다시 복사하십시오.");
                    await api.RetryDelay();
                }
                bool transferred = false;
                try
                {
                    CheckOwner();
                    if (!api.Empty())
                        throw Error("클립보드를 준비하지 못했습니다.");
                    prepared.Transfer(api.Set);
                    transferred = true;
                }
                finally
                {
                    bool closed = api.Close();
                    if (!closed && transferred)
                        throw Error("클립보드 전송을 마무리하지 못했습니다.");
                }
                published?.Invoke();
            }
            finally
            {
                copyGate.Release();
            }
            void CheckOwner()
            {
                if (!allowed() || !api.IsOwner(owner))
                    throw new InvalidOperationException("창을 닫는 동안에는 이미지를 복사할 수 없습니다.");
            }
        }

        internal static PreparedImage Prepare(Raster image, Guid? editableToken = null)
        {
            image.Validate();
            // 인코딩 중 비트맵·스트림과 전송용 메모리의 최대 동시 보유량을 제한한다.
            ImageLimits.Reserve(Document.WorkspaceBytes + image.Data.LongLength * 5 + 65536);
            PreparedImage result = new PreparedImage();
            try
            {
                uint png = RegisterClipboardFormat("PNG");
                if (png == 0)
                    throw Error("PNG 클립보드 형식을 준비하지 못했습니다.");
                using (var bitmap = image.ToBitmapSource())
                using (MemoryStream stream = new MemoryStream())
                {
                    bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    IntPtr handle = Allocate(checked((int)stream.Length));
                    result.Formats.Add(new PreparedImage.Format { Id = png, Handle = handle });
                    WithMemory(handle, address =>
                        Marshal.Copy(stream.GetBuffer(), 0, address, checked((int)stream.Length))
                    );
                }
                int stride = (image.W * 3 + 3) & ~3;
                IntPtr dib = Allocate(checked(40 + stride * image.H));
                result.Formats.Add(new PreparedImage.Format { Id = DibFormat, Handle = dib });
                WithMemory(dib, address =>
                {
                    byte[] header = Header(image.W, image.H, 24, stride * image.H);
                    Marshal.Copy(header, 0, address, header.Length);
                    byte[] row = new byte[stride];
                    for (int y = 0; y < image.H; y++)
                    {
                        OpaqueRow(image, y, row);
                        Marshal.Copy(row, 0, IntPtr.Add(address, 40 + (image.H - 1 - y) * stride), stride);
                    }
                });
                if (editableToken.HasValue)
                {
                    uint format = RegisterClipboardFormat(EditableClipboardFormat.Name);
                    if (format == 0)
                        throw Error("편집 토큰 클립보드 형식을 준비하지 못했습니다.");
                    byte[] token = EditableClipboardFormat.Encode(editableToken.Value);
                    IntPtr marker = Allocate(token.Length);
                    result.Formats.Add(new PreparedImage.Format { Id = format, Handle = marker });
                    WithMemory(marker, address => Marshal.Copy(token, 0, address, token.Length));
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        static void OpaqueRow(Raster image, int y, byte[] row)
        {
            // 알파를 지원하지 않는 소비자에게는 흰 바탕으로 합성한다. 원본과 PNG는 보존한다.
            for (int x = 0; x < image.W; x++)
            {
                int source = (y * image.W + x) * 4,
                    target = x * 3,
                    white = 255 - image.Data[source + 3];
                row[target] = (byte)Math.Min(255, image.Data[source + 2] + white);
                row[target + 1] = (byte)Math.Min(255, image.Data[source + 1] + white);
                row[target + 2] = (byte)Math.Min(255, image.Data[source] + white);
            }
        }

        static byte[] Header(int width, int height, ushort bits, int bytes)
        {
            using MemoryStream stream = new MemoryStream(40);
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(40);
            writer.Write(width);
            writer.Write(height);
            writer.Write((ushort)1);
            writer.Write(bits);
            writer.Write(0);
            writer.Write(bytes);
            writer.Write(3780);
            writer.Write(3780);
            writer.Write(0);
            writer.Write(0);
            return stream.ToArray();
        }

        static IntPtr Allocate(int bytes)
        {
            IntPtr memory = GlobalAlloc(0x42, (UIntPtr)(uint)bytes);
            if (memory == IntPtr.Zero)
                throw new OutOfMemoryException("클립보드 이미지 메모리를 확보하지 못했습니다.");
            return memory;
        }

        static void WithMemory(IntPtr memory, Action<IntPtr> write)
        {
            IntPtr address = GlobalLock(memory);
            if (address == IntPtr.Zero)
                throw Error("이미지 메모리를 잠그지 못했습니다.");
            try
            {
                write(address);
            }
            finally
            {
                GlobalUnlock(memory);
            }
        }

        static Exception Error(string message) => new Win32Exception(Marshal.GetLastWin32Error(), message);

        internal static long SequenceNumber() => GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetClipboardData(uint format, IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint RegisterClipboardFormat(string name);

        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll")]
        internal static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GlobalFree(IntPtr memory);
    }
}
