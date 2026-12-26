using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace PickCanvas
{
    internal static class Program
    {
        [System.Runtime.InteropServices.DllImport(
            "user32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode
        )]
        static extern int MessageBox(IntPtr window, string text, string caption, uint flags);

        internal static string[] Arguments = Array.Empty<string>();

        [STAThread]
        public static int Main(string[] args)
        {
            Arguments = args;
            bool isolated = args.Any(x =>
                x == "--self-test"
                || x == "--benchmark"
                || x == "--fixture"
                || x == "--startup-check"
                || x == "--feedback-check"
                || x == "--interaction-check"
                || x == "--shutdown-check"
            );
            string report = isolated
                ? (args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(AppContext.BaseDirectory, "validation"))
                : Path.Combine(BuildIdentity.DefaultProfile(), "diagnostics");
            try
            {
                if (
                    args.Contains("--shutdown-check")
                    && !String.Equals(
                        Path.GetFileNameWithoutExtension(Environment.ProcessPath),
                        "dotnet",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    throw new InvalidOperationException("종료 자체 검사는 번들 앱 밖의 dotnet 호스트로 실행하십시오.");
                if (args.FirstOrDefault() == "--self-test" || args.FirstOrDefault() == "--benchmark")
                {
                    Directory.CreateDirectory(report);
                    Build()
                        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                        .UseSkia()
                        .SetupWithoutStarting();
                    if (args[0] == "--benchmark")
                        return CoreValidation.PerformanceRun(report);
                    int failures = CoreValidation.Run(report);
                    failures += UiValidation.Run(report);
                    string captureRoot = Path.Combine(report, "capture-" + Guid.NewGuid().ToString("N"));
                    using (JsonDocument captureReport = JsonDocument.Parse(CaptureValidation.Run(captureRoot)))
                        failures += captureReport.RootElement.GetProperty("failed").GetInt32();
                    failures += IntegrationValidation.Run(report);
                    return failures == 0 ? 0 : 1;
                }
                string mutexName =
                    args.Contains("--shutdown-check")
                    || (
                        (
                            args.Contains("--startup-check")
                            || args.Contains("--feedback-check")
                            || args.Contains("--interaction-check")
                        ) && OperatingSystem.IsWindows()
                    )
                        ? "PickCanvas.CrossPlatform.Validation." + Environment.ProcessId
                        : BuildIdentity.MainMutexName;
                using Mutex mutex = new Mutex(false, mutexName);
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                    return 0;
                try
                {
                    return Build().StartWithClassicDesktopLifetime(args);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
            catch (Exception error)
            {
                string path = Path.Combine(report, "startup-error.txt");
                Directory.CreateDirectory(report);
                File.WriteAllText(path, error.ToString());
                Console.Error.WriteLine(error);
                if (!isolated && OperatingSystem.IsWindows())
                    MessageBox(
                        IntPtr.Zero,
                        "PickCanvas를 시작하지 못했습니다.\n\n" + error.Message + "\n\n오류 기록: " + path,
                        "PickCanvas 시작 오류",
                        0x10
                    );
                return 1;
            }
        }

        public static AppBuilder Build() => AppBuilder.Configure<PickCanvasApp>().UsePlatformDetect().LogToTrace();
    }

    public sealed class PickCanvasApp : Application
    {
        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Dark;
            Styles.Add(new FluentTheme());
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                bool fixture =
                    Program.Arguments.Contains("--fixture")
                    || Program.Arguments.Contains("--startup-check")
                    || Program.Arguments.Contains("--feedback-check")
                    || Program.Arguments.Contains("--interaction-check")
                    || Program.Arguments.Contains("--shutdown-check");
                string path = fixture
                    ? Path.Combine(
                        Program.Arguments.Length > 1
                            ? Path.GetFullPath(Program.Arguments[1])
                            : Path.Combine(AppContext.BaseDirectory, "validation"),
                        "profile"
                    )
                    : null;
                EditorWindow window = new EditorWindow(path, !fixture);
                desktop.MainWindow = window;
                // macOS는 Finder에서 연 파일을 인수가 아니라 활성화 이벤트로 넘긴다. 시작 직후의 요청도 받도록 여기서 등록한다.
                if (!fixture && this.TryGetFeature<IActivatableLifetime>() is { } activation)
                    activation.Activated += (_, e) =>
                    {
                        if (e is FileActivatedEventArgs opened)
                            window.OpenFromSystem(opened.Files.Select(x => (x.Name, x.TryGetLocalPath())).ToArray());
                    };
                if (Program.Arguments.Contains("--shutdown-check"))
                {
                    window.Title = "PickCanvas 종료 자체 검증";
                    window.Opened += delegate
                    {
                        window.StartShutdownCheck(Path.GetDirectoryName(path), desktop);
                    };
                }
                if (Program.Arguments.Contains("--fixture"))
                    window.Opened += delegate
                    {
                        Avalonia.Threading.DispatcherTimer.RunOnce(
                            () =>
                            {
                                window.FixtureSmoke();
                                Avalonia.Threading.DispatcherTimer.RunOnce(
                                    () => window.WriteFixtureReport(Path.GetDirectoryName(path)),
                                    TimeSpan.FromMilliseconds(180)
                                );
                            },
                            TimeSpan.FromMilliseconds(700)
                        );
                    };
                if (Program.Arguments.Contains("--startup-check"))
                {
                    window.Title = "PickCanvas 자체 검증";
                    window.ShowActivated = false;
                    window.Opened += delegate
                    {
                        Avalonia.Threading.DispatcherTimer.RunOnce(
                            () =>
                            {
                                window.WriteFixtureReport(Path.GetDirectoryName(path));
                                File.WriteAllText(
                                    Path.Combine(Path.GetDirectoryName(path), "startup-ready.json"),
                                    "{\"status\":\"pass\",\"scope\":\"Avalonia own window opened and rendered; isolated profile; capture, clipboard and global keys disabled\"}"
                                );
                                window.Close();
                            },
                            TimeSpan.FromMilliseconds(500)
                        );
                    };
                }
                if (Program.Arguments.Contains("--feedback-check"))
                {
                    window.Title = "PickCanvas 피드백 자체 검증";
                    window.ShowActivated = false;
                    window.Opened += async delegate
                    {
                        await System.Threading.Tasks.Task.Delay(250);
                        bool ok = await window.WriteFeedbackReport(Path.GetDirectoryName(path));
                        desktop.Shutdown(ok ? 0 : 1);
                    };
                }
                if (Program.Arguments.Contains("--interaction-check"))
                {
                    window.Title = "PickCanvas 크기 변경 자체 검증";
                    window.Opened += delegate
                    {
                        Avalonia.Threading.DispatcherTimer.RunOnce(
                            () => window.StartInteractionCheck(Path.GetDirectoryName(path)),
                            TimeSpan.FromMilliseconds(500)
                        );
                    };
                }
            }
            base.OnFrameworkInitializationCompleted();
        }
    }
}
