using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PickCanvas
{
    // Windows 연결부. 기존 WPF Capture.cs와 같은 규칙(단발 복사, 포커스 보존, 전체가 가상 화면 안에 보이는 창만 캡처)을 쓰되
    // System.Drawing/WPF 없이 GDI와 user32/dwmapi를 직접 호출한다. Windows에서 컴파일은 되지만 실제 화면 캡처는 Windows 기기에서 따로 확인해야 한다.
    internal sealed class WindowsCaptureBackend : ICaptureBackend
    {
        readonly CaptureCapabilities capabilities;
        volatile bool disposed;
        int generation;
        readonly object copyGate = new object();
        readonly Func<ScreenRect, Raster> copier;
        readonly Action flusher;

        // 검증용: 실제 화면 복사/DwmFlush 대신 주입한 함수를 쓴다(지원 환경으로 취급).
        internal WindowsCaptureBackend(Func<ScreenRect, Raster> copier, Action flusher)
        {
            this.copier = copier;
            this.flusher = flusher;
            capabilities = new CaptureCapabilities
            {
                Platform = PlatformKind.Windows,
                ScreenSupported = true,
                WindowSupported = true,
                RegionSupported = true,
                HotkeysSupported = true,
            };
        }

        internal WindowsCaptureBackend()
        {
            string reason = null;
            if (!OperatingSystem.IsWindows())
                reason = "Windows가 아닙니다.";
            else
            {
                try
                {
                    ScreenRect bounds = WindowsNative.VirtualScreen();
                    if (bounds.Width < 1 || bounds.Height < 1)
                        reason =
                            "캡처할 수 있는 데스크톱 화면이 없습니다. 서비스 또는 원격 비표시 세션에서는 지원하지 않습니다.";
                }
                catch (Exception e)
                {
                    reason = "화면 정보를 확인하지 못했습니다: " + e.Message;
                }
            }
            capabilities = new CaptureCapabilities
            {
                Platform = PlatformKind.Windows,
                UnsupportedReason = reason,
                ScreenSupported = reason == null,
                WindowSupported = reason == null,
                RegionSupported = reason == null,
                HotkeysSupported = reason == null,
                Notes =
                    "창 캡처는 화면에 표시된 창 영역을 복사합니다. 다른 창에 가려진 부분과 보호된 콘텐츠는 원래 창 이미지와 다를 수 있습니다.",
            };
        }

        public CaptureCapabilities Capabilities
        {
            get { return capabilities; }
        }

        public long GetForeground()
        {
            return capabilities.ScreenSupported ? WindowsNative.GetForegroundWindow().ToInt64() : 0;
        }

        public ScreenRect VirtualBounds()
        {
            using (new WindowsDpiScope())
                return WindowsNative.VirtualScreen();
        }

        public IReadOnlyList<CaptureWindowInfo> EnumerateWindows()
        {
            List<CaptureWindowInfo> list = new List<CaptureWindowInfo>();
            if (!capabilities.WindowSupported)
                return list;
            using (new WindowsDpiScope())
            {
                WindowsNative.EnumWindows(
                    delegate(IntPtr handle, IntPtr parameter)
                    {
                        if (!WindowsNative.IsWindowVisible(handle) || WindowsNative.IsIconic(handle))
                            return true;
                        StringBuilder text = new StringBuilder(1024);
                        WindowsNative.GetWindowText(handle, text, text.Capacity);
                        if (text.Length == 0)
                            return true;
                        int cloaked;
                        if (WindowsNative.DwmGetWindowAttributeInt(handle, 14, out cloaked, 4) == 0 && cloaked != 0)
                            return true;
                        list.Add(new CaptureWindowInfo { Handle = handle.ToInt64(), Title = text.ToString() });
                        return true;
                    },
                    IntPtr.Zero
                );
            }
            return list;
        }

        public void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete)
        {
            if (disposed)
                throw new ObjectDisposedException("캡처");
            int generationAtBegin = Volatile.Read(ref generation);
            if (!capabilities.Supports(request.Kind))
                throw new UnsupportedCaptureException(capabilities.UnsupportedReason);
            if (request.Kind == CaptureKind.Window && request.PickWindow)
            {
                ui.PickWindow(
                    EnumerateWindows(),
                    delegate(long? selected)
                    {
                        if (!selected.HasValue)
                        {
                            complete(null, null, true);
                            return;
                        }
                        request.Foreground = selected.Value;
                        request.PickWindow = false;
                        try
                        {
                            Begin(request, ui, complete);
                        }
                        catch (Exception e)
                        {
                            complete(null, e, false);
                        }
                    }
                );
                return;
            }
            if (request.Kind == CaptureKind.Region)
            {
                ui.SelectRegion(
                    VirtualBounds(),
                    delegate(ScreenRect? selected, Exception error)
                    {
                        if (error != null)
                        {
                            complete(null, error, false);
                            return;
                        }
                        if (!selected.HasValue || selected.Value.Width < 1 || selected.Value.Height < 1)
                        {
                            complete(null, null, true);
                            return;
                        }
                        // 오버레이가 닫힌 뒤 합성이 반영된 화면을 단발 복사한다(작업 스레드에서 DwmFlush).
                        CaptureRectangle(selected.Value, complete, generationAtBegin);
                    }
                );
                return;
            }
            ScreenRect rect;
            using (new WindowsDpiScope())
            {
                if (request.Kind == CaptureKind.Screen)
                    rect = WindowsNative.VirtualScreen();
                else
                {
                    request.SourceWarning = capabilities.Notes;
                    IntPtr target = new IntPtr(request.Foreground);
                    if (target == IntPtr.Zero || !WindowsNative.IsWindow(target) || WindowsNative.IsIconic(target))
                        throw new InvalidOperationException(
                            "요청한 창을 캡처할 수 없습니다. 닫혔거나 최소화된 창인지 확인하십시오."
                        );
                    int cloaked;
                    if (WindowsNative.DwmGetWindowAttributeInt(target, 14, out cloaked, 4) == 0 && cloaked != 0)
                        throw new InvalidOperationException("현재 표시되지 않는 창은 캡처할 수 없습니다.");
                    WindowsNative.RECT native;
                    if (
                        WindowsNative.DwmGetWindowAttribute(
                            target,
                            9,
                            out native,
                            Marshal.SizeOf(typeof(WindowsNative.RECT))
                        ) != 0
                    )
                        if (!WindowsNative.GetWindowRect(target, out native))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "창 경계를 가져오지 못했습니다.");
                    rect = new ScreenRect(
                        native.Left,
                        native.Top,
                        native.Right - native.Left,
                        native.Bottom - native.Top
                    );
                    ScreenRect virtualBounds = WindowsNative.VirtualScreen();
                    if (
                        rect.X < virtualBounds.X
                        || rect.Y < virtualBounds.Y
                        || rect.Right > virtualBounds.Right
                        || rect.Bottom > virtualBounds.Bottom
                    )
                        throw new InvalidOperationException(
                            "창 전체가 가상 화면 안에 표시되어야 합니다. 창 위치를 조정하십시오."
                        );
                }
            }
            CaptureRectangle(rect, complete, generationAtBegin);
        }

        // 작업 스레드 진입 후·DwmFlush 후·복사 후에 취소 세대를 확인해서 Cancel/Dispose 뒤 새 OS 복사가 시작되지 않게 한다.
        void CaptureRectangle(ScreenRect rect, Action<Raster, Exception, bool> complete, int begun)
        {
            ThreadPool.QueueUserWorkItem(
                delegate
                {
                    Raster image = null;
                    Exception failure = null;
                    try
                    {
                        if (Cancelled(begun))
                        {
                            complete(null, null, true);
                            return;
                        }
                        lock (copyGate)
                        {
                            if (Cancelled(begun))
                            {
                                complete(null, null, true);
                                return;
                            }
                            using (new WindowsDpiScope())
                            {
                                if (flusher != null)
                                    flusher();
                                else
                                    WindowsNative.DwmFlush();
                                if (Cancelled(begun))
                                {
                                    complete(null, null, true);
                                    return;
                                }
                                CaptureLibrary.ValidateDimensions(rect.Width, rect.Height);
                                image = copier != null ? copier(rect) : WindowsNative.CopyScreen(rect);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        failure = new InvalidOperationException("화면 캡처에 실패했습니다: " + e.Message, e);
                    }
                    if (Cancelled(begun))
                    {
                        complete(null, null, true);
                        return;
                    }
                    complete(image, failure, false);
                }
            );
        }

        bool Cancelled(int begun)
        {
            return disposed || Volatile.Read(ref generation) != begun;
        }

        public void Cancel()
        {
            lock (copyGate)
                Interlocked.Increment(ref generation);
        }

        public void Dispose()
        {
            lock (copyGate)
            {
                disposed = true;
                Interlocked.Increment(ref generation);
            }
        }
    }

    internal sealed class WindowsDpiScope : IDisposable
    {
        readonly IntPtr previous;

        internal WindowsDpiScope()
        {
            try
            {
                previous = WindowsNative.SetThreadDpiAwarenessContext(new IntPtr(-4));
            }
            catch (EntryPointNotFoundException) { }
        }

        public void Dispose()
        {
            if (previous != IntPtr.Zero)
                WindowsNative.SetThreadDpiAwarenessContext(previous);
        }
    }

    // 등록 API 호출을 주입할 수 있게 분리한 순수 로직이다. 전부 등록하거나 전부 취소하고, 범위 밖 WM_HOTKEY ID는 무시한다.
    internal interface IWindowsHotkeyApi
    {
        bool Register(int id, uint modifiers, uint key, out int error);
        bool Unregister(int id);
    }

    internal sealed class NativeHotkeyApi : IWindowsHotkeyApi
    {
        public bool Register(int id, uint modifiers, uint key, out int error)
        {
            if (WindowsNative.RegisterHotKey(IntPtr.Zero, id, modifiers | 0x4000, key))
            {
                error = 0;
                return true;
            }
            error = Marshal.GetLastWin32Error();
            return false;
        }

        public bool Unregister(int id)
        {
            return WindowsNative.UnregisterHotKey(IntPtr.Zero, id);
        }
    }

    internal sealed class WindowsHotkeyTable
    {
        internal const int IdBase = 0x6B10,
            IdCount = 3;
        readonly object gate = new object();
        readonly Dictionary<int, CaptureKind> registered = new Dictionary<int, CaptureKind>();
        readonly IWindowsHotkeyApi api;

        internal WindowsHotkeyTable(IWindowsHotkeyApi api)
        {
            this.api = api;
        }

        internal int Count
        {
            get
            {
                lock (gate)
                    return registered.Count;
            }
        }

        // 64비트 wParam을 자르지 않고 ID 범위와 등록 여부를 모두 확인한다.
        internal bool TryResolve(long wParam, out CaptureKind kind)
        {
            kind = CaptureKind.Screen;
            if (wParam < IdBase || wParam >= IdBase + IdCount)
                return false;
            lock (gate)
                return registered.TryGetValue((int)wParam, out kind);
        }

        internal string[] RegisterAll(IList<KeyValuePair<CaptureKind, CaptureHotkey>> hotkeys)
        {
            for (int i = 0; i < hotkeys.Count; i++)
            {
                int id = IdBase + (int)hotkeys[i].Key,
                    error;
                if (!api.Register(id, hotkeys[i].Value.Modifiers, hotkeys[i].Value.VirtualKey, out error))
                {
                    List<string> messages = new List<string>
                    {
                        "단축키를 등록하지 못했습니다. 다른 앱에서 사용 중인지 확인하십시오. ("
                            + hotkeys[i].Key
                            + ", 오류 "
                            + error
                            + ")",
                    };
                    messages.AddRange(UnregisterAll());
                    return messages.ToArray();
                }
                lock (gate)
                    registered[id] = hotkeys[i].Key;
            }
            return new string[0];
        }

        internal string[] UnregisterAll()
        {
            List<string> warnings = new List<string>();
            int[] ids;
            lock (gate)
                ids = new List<int>(registered.Keys).ToArray();
            foreach (int id in ids)
            {
                if (api.Unregister(id))
                    lock (gate)
                        registered.Remove(id);
                else
                    warnings.Add("단축키 해제에 실패했습니다: " + id);
            }
            return warnings.ToArray();
        }
    }

    // 전용 스레드의 메시지 큐에 RegisterHotKey(NULL, ...)로 등록한다. 창 핸들 훅이 필요 없고 UI 스레드와 독립이다.
    internal sealed class WindowsHotkeyRegistrar : IHotkeyRegistrar
    {
        const int WmHotkey = 0x0312,
            WmApp = 0x8000,
            WmQuit = 0x0012;
        readonly object gate = new object();
        readonly ConcurrentQueue<Action> work = new ConcurrentQueue<Action>();
        readonly WindowsHotkeyTable table = new WindowsHotkeyTable(new NativeHotkeyApi());
        Thread thread;
        uint threadId;
        Action<CaptureKind> pressed;
        bool disposed;

        void EnsureThread()
        {
            if (thread != null)
                return;
            using (ManualResetEventSlim ready = new ManualResetEventSlim())
            {
                thread = new Thread(
                    delegate()
                    {
                        WindowsNative.MSG message;
                        WindowsNative.PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
                        threadId = WindowsNative.GetCurrentThreadId();
                        ready.Set();
                        while (WindowsNative.GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                        {
                            if (message.message == WmHotkey)
                            {
                                CaptureKind kind;
                                Action<CaptureKind> callback;
                                lock (gate)
                                    callback = pressed;
                                if (table.TryResolve(message.wParam.ToInt64(), out kind) && callback != null)
                                    callback(kind);
                            }
                            else if (message.message == WmApp)
                            {
                                Action action;
                                while (work.TryDequeue(out action))
                                    action();
                            }
                        }
                    }
                )
                {
                    IsBackground = true,
                    Name = "PickCanvas.Hotkeys",
                };
                thread.Start();
                if (!ready.Wait(5000))
                    throw new InvalidOperationException("단축키 스레드를 시작하지 못했습니다.");
            }
        }

        T Run<T>(Func<T> function)
        {
            EnsureThread();
            T result = default(T);
            Exception failure = null;
            using (ManualResetEventSlim done = new ManualResetEventSlim())
            {
                work.Enqueue(
                    delegate
                    {
                        try
                        {
                            result = function();
                        }
                        catch (Exception e)
                        {
                            failure = e;
                        }
                        done.Set();
                    }
                );
                if (!WindowsNative.PostThreadMessage(threadId, WmApp, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!done.Wait(5000))
                    throw new TimeoutException("단축키 스레드가 응답하지 않습니다.");
            }
            if (failure != null)
                throw failure;
            return result;
        }

        public string[] Register(IList<KeyValuePair<CaptureKind, CaptureHotkey>> hotkeys, Action<CaptureKind> callback)
        {
            if (disposed)
                throw new ObjectDisposedException("WindowsHotkeyRegistrar");
            try
            {
                lock (gate)
                    pressed = callback;
                return Run(
                    delegate
                    {
                        return table.RegisterAll(hotkeys);
                    }
                );
            }
            catch (Exception e)
            {
                return new[] { e.Message };
            }
        }

        public string[] Unregister()
        {
            if (thread == null)
                return new string[0];
            try
            {
                return Run(
                    delegate
                    {
                        return table.UnregisterAll();
                    }
                );
            }
            catch (Exception e)
            {
                return new[] { e.Message };
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (thread == null)
                return;
            try
            {
                Run(
                    delegate
                    {
                        return table.UnregisterAll();
                    }
                );
            }
            catch (Exception) { }
            WindowsNative.PostThreadMessage(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            thread.Join(2000);
        }
    }

    internal static class WindowsNative
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT
        {
            public int Left,
                Top,
                Right,
                Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X,
                Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam,
                lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize,
                biWidth,
                biHeight;
            public short biPlanes,
                biBitCount;
            public int biCompression,
                biSizeImage,
                biXPelsPerMeter,
                biYPelsPerMeter,
                biClrUsed,
                biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public int bmiColors;
        }

        internal static ScreenRect VirtualScreen()
        {
            return new ScreenRect(
                GetSystemMetrics(76),
                GetSystemMetrics(77),
                GetSystemMetrics(78),
                GetSystemMetrics(79)
            );
        }

        // BitBlt(SRCCOPY|CAPTUREBLT)으로 가상 화면 사각형을 위→아래 BGRX DIB에 복사하고 불투명 RGBA로 변환한다.
        internal static Raster CopyScreen(ScreenRect rect)
        {
            int n = ImageLimits.ByteCount(rect.Width, rect.Height);
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "화면 DC를 열지 못했습니다.");
            IntPtr memory = IntPtr.Zero,
                bitmap = IntPtr.Zero,
                previous = IntPtr.Zero;
            try
            {
                memory = CreateCompatibleDC(screen);
                if (memory == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "메모리 DC를 만들지 못했습니다.");
                BITMAPINFO info = new BITMAPINFO();
                info.bmiHeader.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                info.bmiHeader.biWidth = rect.Width;
                info.bmiHeader.biHeight = -rect.Height;
                info.bmiHeader.biPlanes = 1;
                info.bmiHeader.biBitCount = 32;
                info.bmiHeader.biCompression = 0;
                IntPtr bits;
                bitmap = CreateDIBSection(screen, ref info, 0, out bits, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "캡처 비트맵을 만들지 못했습니다.");
                previous = SelectObject(memory, bitmap);
                if (!BitBlt(memory, 0, 0, rect.Width, rect.Height, screen, rect.X, rect.Y, 0x00CC0020 | 0x40000000))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "화면을 복사하지 못했습니다.");
                GdiFlush();
                byte[] pixels = new byte[n];
                Marshal.Copy(bits, pixels, 0, n);
                for (int i = 0; i < n; i += 4)
                {
                    byte b = pixels[i];
                    pixels[i] = pixels[i + 2];
                    pixels[i + 2] = b;
                    pixels[i + 3] = 255;
                }
                return Raster.Own(rect.Width, rect.Height, pixels);
            }
            finally
            {
                if (memory != IntPtr.Zero && previous != IntPtr.Zero)
                    SelectObject(memory, previous);
                if (bitmap != IntPtr.Zero)
                    DeleteObject(bitmap);
                if (memory != IntPtr.Zero)
                    DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        internal delegate bool EnumWindowCallback(IntPtr handle, IntPtr parameter);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        internal static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        internal static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UnregisterHotKey(IntPtr hwnd, int id);

        [DllImport("user32.dll")]
        internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        [DllImport("user32.dll")]
        internal static extern int GetMessage(out MSG message, IntPtr hwnd, uint min, uint max);

        [DllImport("user32.dll")]
        internal static extern bool PeekMessage(out MSG message, IntPtr hwnd, uint min, uint max, uint remove);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();

        [DllImport("dwmapi.dll")]
        internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        internal static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int attribute, out int value, int size);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmFlush();

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr handle);

        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);

        [DllImport("gdi32.dll")]
        static extern bool GdiFlush();

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern IntPtr CreateDIBSection(
            IntPtr dc,
            ref BITMAPINFO info,
            uint usage,
            out IntPtr bits,
            IntPtr section,
            uint offset
        );

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern bool BitBlt(
            IntPtr dest,
            int x,
            int y,
            int width,
            int height,
            IntPtr source,
            int sx,
            int sy,
            int rop
        );
    }
}
