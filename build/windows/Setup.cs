using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TextBlock = PickCanvas.SmoothTextBlock;

[assembly: AssemblyTitle("PickCanvas 설치")]
[assembly: AssemblyProduct("PickCanvas")]
[assembly: AssemblyCompany("PickCanvas")]
[assembly: AssemblyVersion("1.0.3.4")]
[assembly: AssemblyFileVersion("1.0.3.4")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace PickCanvasSetup
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Application app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += delegate(
                object sender,
                System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e
            )
            {
                e.Handled = true;
                MessageBox.Show(
                    "설치 프로그램에서 오류가 발생했습니다.\n\n" + e.Exception.Message,
                    "PickCanvas 설치",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error
                );
                app.Shutdown(1);
            };
            SetupWindow window = new SetupWindow();
            if (args.Length == 2 && args[0] == "--render-preview")
                window.ContentRendered += delegate
                {
                    window.RenderPreviews(args[1]);
                    window.Close();
                };
            return app.Run(window);
        }
    }

    internal sealed class SetupWindow : Window
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        static readonly Color Base = Color.FromRgb(48, 52, 55);
        static readonly Brush Ink = Solid("#EEF0F1"),
            Muted = Solid("#A4AAAE"),
            Mint = Solid("#8EE2CE"),
            Stroke = Solid("#484E52");
        readonly TextBlock step = Text("설치 준비", 11, Mint),
            heading = Text("PickCanvas 설치", 29, Ink),
            description = Text("캡처하고, 표시하고, 저장하세요.", 14, Muted);
        readonly StackPanel details = new StackPanel();
        readonly Button primary = Button("설치", true),
            secondary = Button("취소", false);
        readonly ProgressBar progress = new ProgressBar
        {
            Height = 5,
            Minimum = 0,
            Maximum = 100,
            Foreground = Mint,
            Background = Solid("#41474B"),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 20, 0, 8),
        };
        readonly TextBlock note = Text("설치를 시작하면 Windows 관리자 권한을 확인합니다.", 11, Muted);

        // 이전 설치 위치가 있으면 그대로 업그레이드하고, 없으면 Program Files에 설치한다.
        readonly string installDirectory = (
            Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\Software\PickCanvas\Installer", "InstallDir", null)
            as string
        ) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PickCanvas");
        bool installing,
            complete;
        string logPath;

        string InstalledHash(string name)
        {
            using (SHA256 hash = SHA256.Create())
            using (FileStream file = File.OpenRead(Path.Combine(installDirectory, name)))
                return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        public SetupWindow()
        {
            Title = "PickCanvas 설치";
            Width = 860;
            Height = 568;
            MinWidth = 860;
            MinHeight = 568;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Solid("#292C2E");
            Foreground = Ink;
            FontFamily = new FontFamily(new Uri("pack://application:,,,/"), "./Fonts/#IBM Plex Sans KR");
            FontSize = 12;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            SourceInitialized += delegate
            {
                int enabled = 1;
                DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref enabled, 4);
            };
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/resources/appicon.png"));
            Grid shell = new Grid { Background = Background };
            Content = shell;
            shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(286) });
            shell.ColumnDefinitions.Add(new ColumnDefinition());
            Border brand = new Border
            {
                Background = Surface(Color.FromRgb(246, 153, 183)),
                BorderBrush = Stroke,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(30),
            };
            shell.Children.Add(brand);
            Grid brandGrid = new Grid();
            brand.Child = brandGrid;
            brandGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            brandGrid.RowDefinitions.Add(new RowDefinition());
            brandGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StackPanel identity = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top,
            };
            brandGrid.Children.Add(identity);
            identity.Children.Add(
                new Image
                {
                    Source = BitmapFrame.Create(new Uri("pack://application:,,,/resources/appicon.png")),
                    Width = 38,
                    Height = 38,
                    Margin = new Thickness(0, 0, 9, 0),
                }
            );
            TextBlock name = Text("PickCanvas", 19, Ink);
            name.FontWeight = FontWeights.SemiBold;
            name.VerticalAlignment = VerticalAlignment.Center;
            identity.Children.Add(name);
            StackPanel story = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 22, 0, 0),
            };
            Grid.SetRow(story, 1);
            brandGrid.Children.Add(story);
            TextBlock hero = Text("캡처부터\n마무리까지.", 33, Ink);
            hero.FontWeight = FontWeights.Bold;
            hero.LineHeight = 44;
            story.Children.Add(hero);
            TextBlock subtitle = Text("필요한 순간을 담고,\n원하는 대로 다듬으세요.", 13, Muted);
            subtitle.LineHeight = 23;
            subtitle.Margin = new Thickness(0, 18, 0, 24);
            story.Children.Add(subtitle);
            Border preview = new Border
            {
                Height = 112,
                Background = Solid("#282C2F"),
                CornerRadius = new CornerRadius(11),
                BorderBrush = Stroke,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12),
            };
            Grid mini = new Grid();
            preview.Child = mini;
            mini.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
            mini.RowDefinitions.Add(new RowDefinition());
            StackPanel dots = new StackPanel { Orientation = Orientation.Horizontal };
            mini.Children.Add(dots);
            foreach (string color in new[] { "#F699B7", "#8EE2CE", "#8B969D" })
                dots.Children.Add(
                    new System.Windows.Shapes.Ellipse
                    {
                        Width = 5,
                        Height = 5,
                        Fill = Solid(color),
                        Margin = new Thickness(0, 0, 5, 0),
                    }
                );
            Border canvas = new Border
            {
                Background = Solid("#DEE3E1"),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 4, 0, 0),
            };
            Grid.SetRow(canvas, 1);
            mini.Children.Add(canvas);
            Canvas drawing = new Canvas();
            canvas.Child = drawing;
            var box = new System.Windows.Shapes.Rectangle
            {
                Width = 58,
                Height = 28,
                Stroke = Solid("#478C7E"),
                StrokeThickness = 2,
                RadiusX = 3,
                RadiusY = 3,
            };
            Canvas.SetLeft(box, 18);
            Canvas.SetTop(box, 17);
            drawing.Children.Add(box);
            var arrow = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 103,42 L 145,18 M 132,17 L 145,18 139,30"),
                Stroke = Solid("#A8667C"),
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            drawing.Children.Add(arrow);
            story.Children.Add(preview);
            TextBlock edition = Text("WINDOWS  ·  " + PayloadInfo.Version + "\n가벼운 캡처 · 이미지 편집", 10, Muted);
            edition.LineHeight = 19;
            Grid.SetRow(edition, 2);
            brandGrid.Children.Add(edition);
            Grid content = new Grid { Margin = new Thickness(38, 34, 38, 28) };
            Grid.SetColumn(content, 1);
            shell.Children.Add(content);
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition());
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StackPanel intro = new StackPanel();
            content.Children.Add(intro);
            Border badge = new Border
            {
                Background = Solid("#343F3E"),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = step,
            };
            intro.Children.Add(badge);
            heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(0, 18, 0, 8);
            intro.Children.Add(heading);
            intro.Children.Add(description);
            details.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(details, 1);
            content.Children.Add(details);
            StackPanel footer = new StackPanel();
            Grid.SetRow(footer, 2);
            content.Children.Add(footer);
            note.TextWrapping = TextWrapping.Wrap;
            note.LineHeight = 17;
            note.Margin = new Thickness(0, 0, 0, 18);
            footer.Children.Add(note);
            Grid actions = new Grid();
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(actions);
            secondary.HorizontalAlignment = HorizontalAlignment.Left;
            secondary.MinWidth = 82;
            actions.Children.Add(secondary);
            primary.MinWidth = 144;
            Grid.SetColumn(primary, 1);
            actions.Children.Add(primary);
            secondary.Click += delegate
            {
                Close();
            };
            primary.Click += async delegate
            {
                if (complete)
                {
                    await LaunchApp();
                    return;
                }
                await Install();
            };
            Closing += delegate(object sender, CancelEventArgs e)
            {
                if (installing)
                    e.Cancel = true;
            };
            Ready();
        }

        static SolidColorBrush Solid(string hex)
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        }

        static TextBlock Text(string value, double size, Brush brush)
        {
            return new PickCanvas.SmoothTextBlock
            {
                Text = value,
                FontSize = size,
                Foreground = brush,
                TextWrapping = TextWrapping.Wrap,
            };
        }

        static Brush Surface(Color tint)
        {
            Func<double, Color> mix = a =>
                Color.FromRgb(
                    (byte)(Base.R * (1 - a) + tint.R * a),
                    (byte)(Base.G * (1 - a) + tint.G * a),
                    (byte)(Base.B * (1 - a) + tint.B * a)
                );
            LinearGradientBrush b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 1),
                EndPoint = new Point(1, 0),
            };
            b.GradientStops.Add(new GradientStop(mix(.15), 0));
            b.GradientStops.Add(new GradientStop(mix(.06), .264));
            b.GradientStops.Add(new GradientStop(Base, .72));
            b.GradientStops.Add(new GradientStop(Base, 1));
            return b;
        }

        static Button Button(string label, bool accent)
        {
            Button button = new Button
            {
                Content = label,
                Height = 42,
                Padding = new Thickness(20, 0, 20, 0),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent ? Solid("#202A28") : Ink,
                Background = accent ? Mint : Solid("#353A3E"),
                BorderBrush = accent ? Mint : Stroke,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
            };
            Caption(button, label);
            ControlTemplate template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Frame";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(
                Border.BorderThicknessProperty,
                new TemplateBindingExtension(Control.BorderThicknessProperty)
            );
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;
            Trigger hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(OpacityProperty, .86));
            template.Triggers.Add(hover);
            Trigger disabled = new Trigger { Property = IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(OpacityProperty, .45));
            template.Triggers.Add(disabled);
            button.Template = template;
            AutomationProperties.SetName(button, label);
            return button;
        }

        static void Caption(Button button, string value)
        {
            button.Content = new PickCanvas.SmoothTextBlock
            {
                Text = value,
                Foreground = button.Foreground,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
            };
            AutomationProperties.SetName(button, value);
        }

        Border Card(UIElement child)
        {
            return new Border
            {
                Background = Surface(Color.FromRgb(115, 221, 205)),
                BorderBrush = Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(18),
                Child = child,
            };
        }

        void Ready()
        {
            step.Text = "설치 준비";
            details.Children.Clear();
            StackPanel location = new StackPanel();
            TextBlock label = Text("설치 위치", 11, Muted);
            label.Margin = new Thickness(0, 0, 0, 9);
            location.Children.Add(label);
            location.Children.Add(Text(installDirectory, 13, Ink));
            details.Children.Add(Card(location));
            TextBlock features = Text("시작 메뉴에 추가됩니다.\n캡처와 개인 설정은 제거 후에도 보존됩니다.", 12, Muted);
            features.LineHeight = 22;
            features.Margin = new Thickness(2, 18, 0, 0);
            details.Children.Add(features);
        }

        void Installing()
        {
            step.Text = "설치 중";
            heading.Text = "잠시만 기다려 주세요";
            description.Text = "PickCanvas를 사용할 준비를 하고 있습니다.";
            details.Children.Clear();
            TextBlock label = Text("앱 파일과 시작 메뉴를 준비하고 있습니다.", 13, Ink);
            label.LineHeight = 22;
            details.Children.Add(label);
            progress.IsIndeterminate = true;
            details.Children.Add(progress);
            details.Children.Add(Text("작업이 끝나면 바로 실행할 수 있습니다.", 11, Muted));
            note.Text = "설치가 진행되는 동안 이 창을 열어 두십시오.";
            Caption(primary, "설치 중…");
            primary.IsEnabled = false;
            secondary.IsEnabled = false;
        }

        void Finished()
        {
            complete = true;
            step.Text = "설치 완료";
            heading.Text = "준비가 끝났습니다";
            description.Text = "이제 PickCanvas로 시작해 보세요.";
            details.Children.Clear();
            StackPanel card = new StackPanel();
            TextBlock check = Text("✓", 38, Mint);
            check.Margin = new Thickness(0, 0, 0, 8);
            card.Children.Add(check);
            card.Children.Add(Text("PickCanvas가 설치되었습니다.", 16, Ink));
            TextBlock path = Text(installDirectory, 11, Muted);
            path.Margin = new Thickness(0, 10, 0, 0);
            card.Children.Add(path);
            details.Children.Add(Card(card));
            note.Text = "시작 메뉴에서도 언제든 실행할 수 있습니다.";
            Caption(primary, "PickCanvas 실행");
            primary.IsEnabled = true;
            Caption(secondary, "닫기");
            secondary.IsEnabled = true;
            AutomationProperties.SetName(primary, "PickCanvas 실행");
            AutomationProperties.SetName(secondary, "닫기");
        }

        void Failed(string message)
        {
            complete = false;
            step.Text = "설치 확인";
            heading.Text = "설치를 마치지 못했습니다";
            description.Text = "아래 내용을 확인하고 다시 시도해 주세요.";
            details.Children.Clear();
            details.Children.Add(Text(message, 13, Ink));
            if (logPath != null)
            {
                TextBlock log = Text("진단 기록\n" + logPath, 10, Muted);
                log.Margin = new Thickness(0, 16, 0, 0);
                details.Children.Add(log);
            }
            note.Text = "기존 캡처·문서·개인 설정은 삭제하지 않습니다.";
            Caption(primary, "다시 시도");
            primary.IsEnabled = true;
            Caption(secondary, "닫기");
            secondary.IsEnabled = true;
        }

        async Task Install()
        {
            if (installing)
                return;
            if (Process.GetProcessesByName("PickCanvas").Length > 0)
            {
                Failed("실행 중인 PickCanvas에서 문서를 저장하고 앱을 종료한 뒤 다시 시도하십시오.");
                return;
            }
            installing = true;
            Installing();
            try
            {
                string directory = Path.Combine(Path.GetTempPath(), "PickCanvasSetup", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                string msi = Path.Combine(directory, "PickCanvas.msi");
                logPath = Path.Combine(directory, "install.log");
                using (
                    Stream source = Assembly
                        .GetExecutingAssembly()
                        .GetManifestResourceStream("PickCanvas.Setup.Payload.msi")
                )
                using (FileStream target = new FileStream(msi, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    source.CopyTo(target);
                using (SHA256 sha = SHA256.Create())
                using (FileStream payload = File.OpenRead(msi))
                    if (
                        BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "").ToLowerInvariant()
                        != PayloadInfo.SHA256
                    )
                        throw new IOException("설치 파일을 확인하지 못했습니다. 배포받은 원본 파일을 확인하십시오.");
                int result = await Task.Run(
                    delegate
                    {
                        ProcessStartInfo start = new ProcessStartInfo(
                            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"),
                            "/i \"" + msi + "\" /qn /norestart /l*v \"" + logPath + "\""
                        );
                        start.UseShellExecute = true;
                        start.Verb = "runas";
                        start.WindowStyle = ProcessWindowStyle.Hidden;
                        using (Process process = Process.Start(start))
                        {
                            process.WaitForExit();
                            return process.ExitCode;
                        }
                    }
                );
                if (result != 0 && result != 3010)
                    throw new InvalidOperationException("Windows에서 설치를 완료하지 못했습니다. 오류 코드: " + result);
                if (!File.Exists(Path.Combine(installDirectory, "PickCanvas.exe")))
                    throw new IOException("설치된 PickCanvas 실행 파일을 찾지 못했습니다.");
                if (InstalledHash("PickCanvas.exe") != PayloadInfo.AppSHA256)
                    throw new IOException("설치된 앱 해시가 배포 파일과 다릅니다. 설치 로그를 확인하십시오.");
                if (InstalledHash("PickCanvas.dll") != PayloadInfo.AssemblySHA256)
                    throw new IOException("설치된 앱 코드 해시가 배포 파일과 다릅니다. 설치 로그를 확인하십시오.");
                Finished();
                if (result == 3010)
                    note.Text = "설치를 완료했습니다. Windows에서 다시 시작을 요청했습니다.";
            }
            catch (Win32Exception error)
            {
                Failed(
                    error.NativeErrorCode == 1223
                        ? "Windows 관리자 권한 요청을 취소했습니다. 설치하려면 다시 시도하십시오."
                        : error.Message
                );
            }
            catch (IOException error)
            {
                Failed(error.Message);
            }
            catch (UnauthorizedAccessException error)
            {
                Failed(error.Message);
            }
            catch (InvalidOperationException error)
            {
                Failed(error.Message);
            }
            finally
            {
                installing = false;
            }
        }

        async Task LaunchApp()
        {
            primary.IsEnabled = false;
            try
            {
                using (
                    Process process = Process.Start(
                        new ProcessStartInfo(Path.Combine(installDirectory, "PickCanvas.exe"))
                        {
                            WorkingDirectory = installDirectory,
                            UseShellExecute = true,
                        }
                    )
                )
                {
                    bool exited = await Task.Run(
                        delegate
                        {
                            return process.WaitForExit(4000);
                        }
                    );
                    if (exited)
                        throw new InvalidOperationException(
                            "앱이 실행 직후 종료되었습니다. 시작 메뉴에서 다시 실행하고 표시되는 오류를 확인하십시오. 진단 기록: %LOCALAPPDATA%\\PickCanvas\\Windows\\diagnostics\\startup-error.txt"
                        );
                }
                Close();
            }
            catch (Win32Exception error)
            {
                LaunchFailed(error.Message);
            }
            catch (InvalidOperationException error)
            {
                LaunchFailed(error.Message);
            }
            finally
            {
                primary.IsEnabled = true;
            }
        }

        void LaunchFailed(string message)
        {
            Failed(message);
            complete = true;
            heading.Text = "설치는 완료되었습니다";
            description.Text = "앱 실행을 확인해 주세요.";
            Caption(primary, "다시 실행");
            AutomationProperties.SetName(primary, "다시 실행");
        }

        public void RenderPreviews(string directory)
        {
            Directory.CreateDirectory(directory);
            SavePreview(Path.Combine(directory, "ready.png"));
            Installing();
            SavePreview(Path.Combine(directory, "installing.png"));
            Finished();
            SavePreview(Path.Combine(directory, "finished.png"));
            Failed("Windows 관리자 권한 요청을 취소했습니다. 설치하려면 다시 시도하십시오.");
            SavePreview(Path.Combine(directory, "cancelled.png"));
            File.WriteAllText(
                Path.Combine(directory, "preview-scope.txt"),
                "Own WPF RenderTargetBitmap; simulated states, no installation, no desktop capture."
            );
        }

        void SavePreview(string path)
        {
            FrameworkElement content = (FrameworkElement)Content;
            content.UpdateLayout();
            RenderTargetBitmap bitmap = new RenderTargetBitmap(
                (int)content.ActualWidth,
                (int)content.ActualHeight,
                96,
                96,
                PixelFormats.Pbgra32
            );
            bitmap.Render(content);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream file = File.Create(path))
                encoder.Save(file);
        }
    }
}
