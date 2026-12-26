using System;
using System.Collections.Generic;

namespace PickCanvas
{
    // 공통 화면이 부르는 플랫폼 경계의 진입점이다. 공통 Core는 이 폴더를 참조하지 않는다.
    public static class PlatformServices
    {
        static readonly PlatformKind current =
            OperatingSystem.IsWindows() ? PlatformKind.Windows
            : OperatingSystem.IsMacOS() ? PlatformKind.MacOS
            : PlatformKind.Unsupported;
        public static PlatformKind Current
        {
            get { return current; }
        }

        // 캡처나 화면 접근 없이 현재 환경의 지원 여부만 조사한다.
        public static CaptureCapabilities ProbeCapture()
        {
            using (ICaptureBackend backend = CreateBackend())
                return backend.Capabilities;
        }

        public static ICaptureService CreateCaptureService(CaptureServiceConfig config)
        {
            return new CaptureService(config);
        }

        internal static ICaptureBackend CreateBackend(ICaptureDispatcher dispatcher = null)
        {
            if (current == PlatformKind.Windows)
                return new WindowsCaptureBackend();
            if (current == PlatformKind.MacOS)
                return new MacCaptureBackend(dispatcher);
            return new UnsupportedCaptureBackend(
                "이 운영체제는 아직 캡처를 지원하지 않습니다. Windows와 macOS만 지원합니다."
            );
        }

        internal static IHotkeyRegistrar CreateHotkeyRegistrar(ICaptureBackend backend)
        {
            if (!backend.Capabilities.HotkeysSupported)
                return null;
            if (current == PlatformKind.Windows)
                return new WindowsHotkeyRegistrar();
            if (current == PlatformKind.MacOS)
                return new MacHotkeyRegistrar();
            return null;
        }
    }

    // 지원하지 않는 환경(비표시 세션, 기타 OS, macOS helper 없음)을 성공처럼 보이지 않게 하는 연결부다.
    internal sealed class UnsupportedCaptureBackend : ICaptureBackend
    {
        readonly CaptureCapabilities capabilities;

        internal UnsupportedCaptureBackend(string reason)
            : this(reason, PlatformServices.Current) { }

        internal UnsupportedCaptureBackend(string reason, PlatformKind platform)
        {
            capabilities = new CaptureCapabilities { Platform = platform, UnsupportedReason = reason };
        }

        public CaptureCapabilities Capabilities
        {
            get { return capabilities; }
        }

        public long GetForeground()
        {
            return 0;
        }

        public IReadOnlyList<CaptureWindowInfo> EnumerateWindows()
        {
            return new CaptureWindowInfo[0];
        }

        public ScreenRect VirtualBounds()
        {
            return new ScreenRect(0, 0, 0, 0);
        }

        public void Begin(CaptureRequest request, ICaptureSelectionUi ui, Action<Raster, Exception, bool> complete)
        {
            complete(null, new UnsupportedCaptureException(capabilities.UnsupportedReason), false);
        }

        public void Cancel() { }

        public void Dispose() { }
    }
}
