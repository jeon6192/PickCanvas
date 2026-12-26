using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public static class UiValidation
    {
        sealed class CloseFixtureDispatcher : ICaptureDispatcher
        {
            public bool CheckAccess() => true;

            public void Post(Action action) => action();
        }

        sealed class CloseFixtureBackend : ICaptureBackend
        {
            public CaptureCapabilities Capabilities { get; } =
                new CaptureCapabilities { Platform = PlatformKind.Windows };

            public long GetForeground() => 0;

            public IReadOnlyList<CaptureWindowInfo> EnumerateWindows() => Array.Empty<CaptureWindowInfo>();

            public ScreenRect VirtualBounds() => new ScreenRect(0, 0, 1, 1);

            public void Begin(
                CaptureRequest request,
                ICaptureSelectionUi ui,
                Action<Raster, Exception, bool> complete
            ) => throw new InvalidOperationException("닫기 fixture는 캡처를 시작하지 않는다");

            public void Cancel() { }

            public void Dispose() { }
        }

        sealed class CloseFixtureHotkeys : IHotkeyRegistrar
        {
            public string[] Register(
                IList<KeyValuePair<CaptureKind, CaptureHotkey>> hotkeys,
                Action<CaptureKind> pressed
            ) => Array.Empty<string>();

            public string[] Unregister() => Array.Empty<string>();

            public void Dispose() { }
        }

        // native 갤러리도 같은 실제 visual/client 검사를 호출한다. PNG 눈검사를 대신하지 않는다.
        public static object InspectPopup(Control content, string name, bool requireButtons = true)
        {
            Control[] controls = content
                .GetVisualDescendants()
                .OfType<Control>()
                .Prepend(content)
                .Where(x => x.IsEffectivelyVisible)
                .ToArray();
            Rect client = new Rect(content.Bounds.Size);
            List<object> measured = new List<object>();
            foreach (Button button in controls.OfType<Button>().Where(x => x.IsEnabled && x is not RepeatButton))
            {
                Rect bounds = BoundsIn(button, content);
                Rect visible = bounds.Intersect(client);
                foreach (Visual ancestor in button.GetVisualAncestors())
                {
                    if (ancestor == content)
                        break;
                    if (ancestor.ClipToBounds)
                        visible = visible.Intersect(BoundsIn(ancestor, content));
                }
                string id = Avalonia.Automation.AutomationProperties.GetAutomationId(button),
                    label = Avalonia.Automation.AutomationProperties.GetName(button) ?? button.Content?.ToString();
                bool scrollControlled = button.GetVisualAncestors().OfType<ScrollViewer>().Any();
                measured.Add(
                    new
                    {
                        id,
                        label,
                        bounds = bounds.ToString(),
                        visible = visible.ToString(),
                        scrollControlled,
                    }
                );
                if (
                    requireButtons
                    && (
                        bounds.Width <= 0
                        || bounds.Height <= 0
                        || (
                            !scrollControlled
                            && (visible.Width < bounds.Width - .5 || visible.Height < bounds.Height - .5)
                        )
                    )
                )
                    throw new Exception(
                        name
                            + " 실제 버튼 clipping: "
                            + label
                            + " / "
                            + bounds
                            + " visible "
                            + visible
                            + " client "
                            + client
                    );
                foreach (
                    TextBlock text in button
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(x => !String.IsNullOrWhiteSpace(x.Text))
                )
                {
                    Rect glyph = BoundsIn(text, button);
                    if (
                        glyph.Top < -.5
                        || glyph.Bottom > button.Bounds.Height + .5
                        || glyph.Left < -.5
                        || glyph.Right > button.Bounds.Width + .5
                    )
                        throw new Exception(name + " 버튼 내부 텍스트 잘림: " + label + " / " + glyph);
                }
            }
            if (requireButtons && measured.Count == 0)
                throw new Exception(name + " 실제 버튼이 없어 검사 불가");
            return new
            {
                name,
                client = client.ToString(),
                buttons = measured,
                sliders = controls.OfType<Slider>().Select(x => InspectSlider(x, name)).ToArray(),
            };
        }

        static Rect BoundsIn(Visual child, Visual parent)
        {
            Point? point = child.TranslatePoint(new Point(0, 0), parent);
            if (!point.HasValue)
                throw new Exception("같은 실제 visual tree에서 좌표 변환 실패: " + child.GetType().Name);
            return new Rect(point.Value, child.Bounds.Size);
        }

        public static object InspectSlider(Slider slider, string name)
        {
            Track track = slider.GetVisualDescendants().OfType<Track>().SingleOrDefault(x => x.Name == "PART_Track")
                ?? throw new Exception(name + " 실제 PART_Track 누락");
            Thumb thumb = track.GetVisualDescendants().OfType<Thumb>().SingleOrDefault()
                ?? throw new Exception(name + " 실제 PART_Thumb 누락");
            Rect trackBounds = BoundsIn(track, slider),
                thumbBounds = BoundsIn(thumb, slider);
            bool vertical = slider.Orientation == Avalonia.Layout.Orientation.Vertical;
            double ratio = (slider.Value - slider.Minimum) / (slider.Maximum - slider.Minimum);
            if (slider.IsDirectionReversed)
                ratio = 1 - ratio;
            double axis = vertical ? trackBounds.Center.X : trackBounds.Center.Y,
                thumbAxis = vertical ? thumbBounds.Center.X : thumbBounds.Center.Y,
                sliderAxis = vertical ? slider.Bounds.Width / 2 : slider.Bounds.Height / 2;
            double expected = vertical
                ? trackBounds.Y + thumbBounds.Height / 2 + (trackBounds.Height - thumbBounds.Height) * (1 - ratio)
                : trackBounds.X + thumbBounds.Width / 2 + (trackBounds.Width - thumbBounds.Width) * ratio;
            double actual = vertical ? thumbBounds.Center.Y : thumbBounds.Center.X;
            if (
                trackBounds.Width <= 0
                || trackBounds.Height <= 0
                || thumbBounds.Width <= 0
                || thumbBounds.Height <= 0
                || Math.Abs(axis - sliderAxis) > 1
                || Math.Abs(axis - thumbAxis) > 1
                || Math.Abs(actual - expected) > 1
                || thumbBounds.Top < -.5
                || thumbBounds.Bottom > slider.Bounds.Height + .5
                || thumbBounds.Left < -.5
                || thumbBounds.Right > slider.Bounds.Width + .5
            )
                throw new Exception(
                    name
                        + " 실제 track/thumb 중심/내부영역/값위치 실패: track="
                        + trackBounds
                        + " thumb="
                        + thumbBounds
                        + " slider="
                        + slider.Bounds
                        + " expected="
                        + expected
                );
            return new
            {
                id = Avalonia.Automation.AutomationProperties.GetAutomationId(slider),
                slider.Value,
                slider.Orientation,
                track = trackBounds.ToString(),
                thumb = thumbBounds.ToString(),
                centerDelta = axis - thumbAxis,
                sliderCenterDelta = axis - sliderAxis,
                valuePositionDelta = actual - expected,
            };
        }

        public static int Run(string root)
        {
            string validationSystemFont = OperatingSystem.IsMacOS() ? "Apple SD Gothic Neo" : "Noto Sans CJK TC";
            List<object> checks = new List<object>(),
                fontFaces = new List<object>(),
                feedbackLayouts = new List<object>(),
                followupLayouts = new List<object>();
            int failures = 0,
                filteredOut = 0;
            string[] validationFilter = (
                Environment.GetEnvironmentVariable("PICKCANVAS_VALIDATION_FILTER") ?? ""
            ).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            void Check(string name, Action body)
            {
                if (
                    validationFilter.Length > 0
                    && !validationFilter.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase))
                )
                {
                    filteredOut++;
                    checks.Add(
                        new
                        {
                            name,
                            status = "notRun",
                            reason = "PICKCANVAS_VALIDATION_FILTER",
                        }
                    );
                    return;
                }
                var originalTheme = Application.Current.RequestedThemeVariant;
                bool originalLight = Skin.IsLight;
                try
                {
                    body();
                    checks.Add(new { name, status = "pass" });
                }
                catch (Exception error)
                {
                    failures++;
                    checks.Add(
                        new
                        {
                            name,
                            status = "fail",
                            error = error.ToString(),
                        }
                    );
                }
                finally
                {
                    Application.Current.RequestedThemeVariant = originalTheme;
                    Skin.SetLight(originalLight);
                }
            }
            void Dispose(EditorWindow window)
            {
                window.DisposeClipboardState();
                window.Canvas.ClearCache();
                foreach (TabEntry entry in window.Entries)
                    entry.Document?.Release();
                window.Entries.Clear();
                Document.ExternalRetainedBytes = 0;
            }
            T Read<T>(object instance, string name) =>
                (T)
                    instance
                        .GetType()
                        .GetField(
                            name,
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .GetValue(instance);
            void Click(Control rootControl, string id)
            {
                rootControl
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            void Hex(ColorFlyout flyout, string value)
            {
                TextBox input = Read<TextBox>(flyout, "hex");
                input.Text = value;
                input.RaiseEvent(
                    new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Enter,
                        Source = input,
                    }
                );
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            object Invoke(EditorWindow window, string method, params object[] arguments) =>
                typeof(EditorWindow)
                    .GetMethod(
                        method,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    )
                    .Invoke(window, arguments);
            void Pump() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            IPointer DragSv(Control plane, Point start, Point end, bool lose = false, bool hold = false)
            {
                Pointer pointer = new Pointer(371, PointerType.Mouse, true);
                Visual inputRoot = TopLevel.GetTopLevel(plane) ?? throw new Exception("SV input root 누락");
                Point Root(Point point) =>
                    plane.TranslatePoint(point, inputRoot) ?? throw new Exception("SV input root 좌표 누락");
                PointerPressedEventArgs press = new PointerPressedEventArgs(
                    plane,
                    pointer,
                    inputRoot,
                    Root(start),
                    0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None,
                    1
                );
                Point local = press.GetPosition(plane);
                if (Math.Abs(local.X - start.X) > .01 || Math.Abs(local.Y - start.Y) > .01)
                    throw new Exception("SV routed fixture의 실제 좌표 불일치: " + local + " / " + start);
                plane.RaiseEvent(press);
                if (pointer.Captured != plane)
                    throw new Exception("SV 실제 포인터 capture 실패");
                plane.RaiseEvent(
                    new PointerEventArgs(
                        InputElement.PointerMovedEvent,
                        plane,
                        pointer,
                        inputRoot,
                        Root(end),
                        1,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                        KeyModifiers.None
                    )
                );
                if (hold)
                {
                    Pump();
                    if (pointer.Captured != plane)
                        throw new Exception("SV 진행 중 capture 상실");
                    return pointer;
                }
                if (lose)
                    pointer.Capture(null);
                else
                    plane.RaiseEvent(
                        new PointerReleasedEventArgs(
                            plane,
                            pointer,
                            inputRoot,
                            Root(end),
                            2,
                            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                            KeyModifiers.None,
                            MouseButton.Left
                        )
                    );
                Pump();
                if (pointer.Captured != null)
                    throw new Exception("SV release/lost 뒤 capture 잔류");
                return pointer;
            }
            TabEntry CaptureFixture(EditorWindow window, string title)
            {
                Document document = new Document(title, new Raster(7, 5));
                TabEntry entry = new TabEntry
                {
                    Id = document.Id,
                    Document = document,
                    Title = title,
                    IsCapture = true,
                    CaptureId = Guid.NewGuid().ToString("D"),
                    ArchivePath = Path.Combine(window.Profile, title + ".png"),
                };
                window.Entries.Add(entry);
                window.Activate(entry);
                return entry;
            }
            Window CloseDialog(EditorWindow window)
            {
                Pump();
                return window.OwnedWindows.Single(x => x.Title == "미저장 문서");
            }
            void ClickDialog(Window dialog, string id)
            {
                dialog
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump();
            }
            void WaitUi(Task task)
            {
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                while (!task.IsCompleted)
                {
                    if (watch.Elapsed > TimeSpan.FromSeconds(5))
                        throw new TimeoutException("headless UI 작업 대기 초과");
                    Pump();
                    System.Threading.Thread.Sleep(1);
                }
                Pump();
            }
            void ChooseTheme(EditorWindow window, string choice)
            {
                ContextMenu menu = window.BuildThemeMenu();
                MenuItem item = menu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, choice));
                item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Pump();
                var expected =
                    choice == "라이트" ? Avalonia.Styling.ThemeVariant.Light
                    : choice == "다크" ? Avalonia.Styling.ThemeVariant.Dark
                    : Avalonia.Styling.ThemeVariant.Default;
                if (
                    Application.Current.RequestedThemeVariant != expected
                    || window.RequestedThemeVariant != expected
                    || Skin.IsLight != (window.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light)
                )
                    throw new Exception("production Theme App/Window/Skin 동기화 실패: " + choice);
            }
            Action UseTheme(EditorWindow window, bool light)
            {
                var appTheme = Application.Current.RequestedThemeVariant;
                var windowTheme = window.RequestedThemeVariant;
                bool skinLight = Skin.IsLight;
                IBrush background = Read<ScrollViewer>(window, "scroll").Background;
                ChooseTheme(window, light ? "라이트" : "다크");
                return () =>
                {
                    Application.Current.RequestedThemeVariant = appTheme;
                    window.RequestedThemeVariant = windowTheme;
                    Skin.SetLight(skinLight);
                    Read<ScrollViewer>(window, "scroll").Background = background;
                    Pump();
                };
            }
            // 실제 렌더와 glyph만 숨긴 같은 버튼의 차분 경계를 잰다. 얇은 AA 획을 절대 RGB로 누락시키지 않는다.
            // 양쪽 raster 경계의 반 픽셀 오차 + 최대 .25 DIP 배치 양자화를 허용한다.
            object InspectInk(Button button, double scale, string file)
            {
                int width = (int)Math.Ceiling(button.Bounds.Width * scale),
                    height = (int)Math.Ceiling(button.Bounds.Height * scale);
                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                    new PixelSize(width, height),
                    new Vector(96 * scale, 96 * scale)
                );
                bitmap.Render(button);
                Raster image = Raster.FromBitmapSource(bitmap);
                using RenderTargetBitmap background = new RenderTargetBitmap(
                    new PixelSize(width, height),
                    new Vector(96 * scale, 96 * scale)
                );
                Control[] glyphs = button.Content is Control icon
                    ? new[] { icon }
                    : button
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(x => !String.IsNullOrWhiteSpace(x.Text))
                        .Cast<Control>()
                        .ToArray();
                if (glyphs.Length == 0)
                    throw new Exception("실제 줌 glyph visual 누락");
                double[] opacity = glyphs.Select(x => x.Opacity).ToArray();
                try
                {
                    foreach (Control glyph in glyphs)
                        glyph.Opacity = 0;
                    Pump();
                    background.Render(button);
                }
                finally
                {
                    for (int i = 0; i < glyphs.Length; i++)
                        glyphs[i].Opacity = opacity[i];
                    Pump();
                }
                Raster plain = Raster.FromBitmapSource(background);
                int left = width,
                    right = -1,
                    top = height,
                    bottom = -1,
                    pixels = 0;
                int inset = (int)Math.Ceiling(4 * scale);
                for (int y = inset; y < height - inset; y++)
                for (int x = inset; x < width - inset; x++)
                {
                    int p = (y * width + x) * 4;
                    int difference = Enumerable
                        .Range(0, 4)
                        .Max(channel => Math.Abs(image.Data[p + channel] - plain.Data[p + channel]));
                    if (difference < 8)
                        continue;
                    pixels++;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
                double dx = (left + right + 1) / (2 * scale) - button.Bounds.Width / 2,
                    dy = (top + bottom + 1) / (2 * scale) - button.Bounds.Height / 2,
                    tolerance = .5 / scale + .25;
                foreach (TextBlock block in glyphs.OfType<TextBlock>())
                {
                    FormattedText shaped = new FormattedText(
                        block.Text,
                        System.Globalization.CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(block.FontFamily, block.FontStyle, block.FontWeight),
                        block.FontSize,
                        Brushes.White
                    );
                    followupLayouts.Add(
                        new
                        {
                            kind = "ink-layout",
                            family = block.FontFamily.Name,
                            block.Text,
                            block = block.Bounds.ToString(),
                            transform = block.RenderTransform?.ToString(),
                            formattedWidth = shaped.Width,
                            formattedHeight = shaped.Height,
                            geometry = shaped.BuildGeometry(default(Point))?.Bounds.ToString(),
                            textLayoutHeight = block.TextLayout.Height,
                            lines = block
                                .TextLayout.TextLines.Select(l => new
                                {
                                    l.Height,
                                    l.Baseline,
                                    l.Start,
                                    runs = l
                                        .TextRuns.OfType<Avalonia.Media.TextFormatting.ShapedTextRun>()
                                        .Select(r => new
                                        {
                                            r.Baseline,
                                            origin = r.GlyphRun.BaselineOrigin.ToString(),
                                            geometry = r.GlyphRun.BuildGeometry()?.Bounds.ToString(),
                                            ink = r.GlyphRun.InkBounds.ToString(),
                                        })
                                        .ToArray(),
                                })
                                .ToArray(),
                        }
                    );
                }
                bitmap.Save(Path.Combine(root, file + ".png"), PngBitmapEncoderOptions.Default);
                background.Save(Path.Combine(root, file + "-background.png"), PngBitmapEncoderOptions.Default);
                var result = new
                {
                    id = Avalonia.Automation.AutomationProperties.GetAutomationId(button),
                    scale,
                    file = file + ".png",
                    backgroundFile = file + "-background.png",
                    mask = "actual glyph render versus same button with only glyph opacity zero; max RGBA difference >=8/255",
                    pixels,
                    inkBounds = new[] { left, top, right + 1, bottom + 1 },
                    centerDeltaX = dx,
                    centerDeltaY = dy,
                    toleranceDip = tolerance,
                    toleranceBasis = "0.5 device pixel / scale + 0.25 DIP placement quantization; actual foreground ink bbox",
                    scope = "Skia 자체 버튼 raster; 실제 OS DPI/물리 모니터 아님",
                };
                followupLayouts.Add(result);
                if (
                    pixels == 0
                    || left <= inset
                    || top <= inset
                    || right >= width - inset - 1
                    || bottom >= height - inset - 1
                    || Math.Abs(dx) > tolerance
                    || Math.Abs(dy) > tolerance
                )
                    throw new Exception("D02 실제 잉크 중심/잘림 실패: " + JsonSerializer.Serialize(result));
                return result;
            }
            void Render(Control content, string name, double scale = 1)
            {
                if (content.Bounds.Width <= 0 || content.Bounds.Height <= 0)
                    throw new Exception(name + " 실제 render bounds 없음");
                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                    new PixelSize(
                        (int)Math.Ceiling(content.Bounds.Width * scale),
                        (int)Math.Ceiling(content.Bounds.Height * scale)
                    ),
                    new Vector(96 * scale, 96 * scale)
                );
                bitmap.Render(content);
                bitmap.Save(Path.Combine(root, name + ".png"), PngBitmapEncoderOptions.Default);
            }
            Raster Snapshot(Control content)
            {
                Pump();
                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                    new PixelSize((int)Math.Ceiling(content.Bounds.Width), (int)Math.Ceiling(content.Bounds.Height)),
                    new Vector(96, 96)
                );
                bitmap.Render(content);
                return Raster.FromBitmapSource(bitmap);
            }
            Check("U04 미편집 캡처 닫기 취소는 탭과 문서를 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "capture-close-profile"), false);
                Window dialog = null;
                try
                {
                    TabEntry unrelated = w.Active;
                    Page unrelatedBefore = unrelated.Document.Page.Clone(),
                        before;
                    TabEntry capture = CaptureFixture(w, "취소 캡처 fixture");
                    before = capture.Document.Page.Clone();
                    w.Show();
                    Pump();
                    Task<bool> cancelled = w.CloseEntries(new[] { capture });
                    dialog = CloseDialog(w);
                    Button[] buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
                    if (
                        buttons
                            .Select(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x))
                            .OrderBy(x => x)
                            .SequenceEqual(
                                new[] { "dialog-button-0", "dialog-button-1", "dialog-button-2" }.OrderBy(x => x)
                            ) == false
                    )
                        throw new Exception("닫기 확인에 저장/폐기/취소 3개 선택이 없음");
                    ClickDialog(dialog, "dialog-button-2");
                    WaitUi(cancelled);
                    dialog = null;
                    if (
                        cancelled.GetAwaiter().GetResult()
                        || !w.Entries.Contains(capture)
                        || !capture.Document.Page.Same(before)
                        || !capture.IsCapture
                        || !w.Entries.Contains(unrelated)
                        || !unrelated.Document.Page.Same(unrelatedBefore)
                    )
                        throw new Exception("캡처 닫기 취소가 원본/다른 탭을 보존하지 않음");
                }
                finally
                {
                    dialog?.Close();
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("U04 캡처 첫 편집 후 Undo도 사용자 저장 전 확인", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "capture-close-edited-profile"), false);
                Window dialog = null;
                try
                {
                    TabEntry capture = CaptureFixture(w, "편집 후 Undo 캡처 fixture");
                    capture.Document.Change(p => p.Base.Data[0] = 37);
                    w.Changed();
                    capture.Document.Undo();
                    w.Changed();
                    if (!capture.Document.Dirty)
                        throw new Exception("첫 편집 후 원래 픽셀로 Undo한 캡처가 사용자 저장 전 상태를 유지하지 않음");
                    Page before = capture.Document.Page.Clone();
                    w.Show();
                    Pump();
                    Task<bool> cancelled = w.CloseEntries(new[] { capture });
                    dialog = CloseDialog(w);
                    ClickDialog(dialog, "dialog-button-2");
                    WaitUi(cancelled);
                    dialog = null;
                    if (
                        cancelled.GetAwaiter().GetResult()
                        || !w.Entries.Contains(capture)
                        || !capture.Document.Page.Same(before)
                    )
                        throw new Exception("첫 편집 후 Undo한 캡처의 닫기 취소가 탭/문서를 보존하지 않음");
                }
                finally
                {
                    dialog?.Close();
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("U04 캡처 archive 정리 실패 때 탭과 복구 예약 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "capture-close-cleanup-failure-profile"), false);
                Window dialog = null;
                try
                {
                    CaptureService service = new CaptureService(
                        new CaptureServiceConfig
                        {
                            LibraryDirectory = Path.Combine(w.Profile, "captures"),
                            Dispatcher = new CloseFixtureDispatcher(),
                            Backend = new CloseFixtureBackend(),
                            Hotkeys = new CloseFixtureHotkeys(),
                        }
                    );
                    typeof(EditorWindow)
                        .GetField(
                            "capture",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .SetValue(w, service);
                    w.Show();
                    Pump();
                    TabEntry capture = CaptureFixture(w, "정리 실패 캡처 fixture");
                    capture.CaptureId = "invalid-capture-fixture-id";
                    capture.Document.Change(p => p.Base.Data[0] = 73);
                    w.Changed();
                    Page before = capture.Document.Page.Clone();
                    Task<bool> close = w.CloseEntries(new[] { capture });
                    dialog = CloseDialog(w);
                    ClickDialog(dialog, "dialog-button-1");
                    WaitUi(close);
                    dialog = null;
                    Window error = w.OwnedWindows.Single(x => x.Title == "PickCanvas");
                    ClickDialog(error, "dialog-button-0");
                    HashSet<Guid> recoveryDirty = Read<HashSet<Guid>>(w, "recoveryDirty");
                    if (
                        close.GetAwaiter().GetResult()
                        || !w.Entries.Contains(capture)
                        || !capture.Document.Dirty
                        || !capture.Document.Page.Same(before)
                        || !recoveryDirty.Contains(capture.Id)
                    )
                        throw new Exception("캡처 정리 실패 후 탭/문서/복구 dirty 예약을 보존하지 않음");
                }
                finally
                {
                    dialog?.Close();
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("U04 여러 미편집 캡처의 폐기는 한 번 확인하고 대상만 닫음", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "capture-close-batch-profile"), false);
                Window dialog = null;
                try
                {
                    TabEntry unrelated = w.Active;
                    Page unrelatedBefore = unrelated.Document.Page.Clone();
                    TabEntry first = CaptureFixture(w, "일괄 캡처 A fixture"),
                        second = CaptureFixture(w, "일괄 캡처 B fixture");
                    w.Show();
                    Pump();
                    Task<bool> discarded = w.CloseEntries(new[] { first, second });
                    dialog = CloseDialog(w);
                    if (
                        w.OwnedWindows.Count(x => x.Title == "미저장 문서") != 1
                        || !dialog.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text.Contains("2개의"))
                    )
                        throw new Exception("두 캡처의 일괄 닫기 확인이 하나의 대화상자로 묶이지 않음");
                    ClickDialog(dialog, "dialog-button-1");
                    WaitUi(discarded);
                    dialog = null;
                    if (
                        !discarded.GetAwaiter().GetResult()
                        || w.Entries.Contains(first)
                        || w.Entries.Contains(second)
                        || !w.Entries.Contains(unrelated)
                        || !unrelated.Document.Page.Same(unrelatedBefore)
                    )
                        throw new Exception("명시적 모두 폐기가 대상 캡처만 닫고 다른 탭을 보존하지 않음");
                }
                finally
                {
                    dialog?.Close();
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V20 종료 때 저장하지 않기로 한 캡처는 보관함에서도 지움", () =>
            {
                string profile = Path.Combine(root, "v20-quit-capture");
                EditorWindow w = new EditorWindow(profile, false);
                Window dialog = null;
                bool closed = false;
                w.Closed += delegate
                {
                    closed = true;
                };
                try
                {
                    CaptureService service = new CaptureService(
                        new CaptureServiceConfig
                        {
                            LibraryDirectory = Path.Combine(profile, "captures"),
                            Dispatcher = new CloseFixtureDispatcher(),
                            Backend = new CloseFixtureBackend(),
                            Hotkeys = new CloseFixtureHotkeys(),
                        }
                    );
                    typeof(EditorWindow)
                        .GetField(
                            "capture",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .SetValue(w, service);
                    TabEntry capture = CaptureFixture(w, "종료 캡처 fixture");
                    capture.CaptureId = service
                        .Library.Store(new Raster(3, 2), CaptureKind.Screen, new CaptureSettings())
                        .Record.Id;
                    w.Show();
                    Pump();
                    w.Close();
                    dialog = CloseDialog(w);
                    ClickDialog(dialog, "dialog-button-2");
                    Pump();
                    if (
                        closed
                        || !w.Entries.Contains(capture)
                        || new CaptureLibrary(Path.Combine(profile, "captures")).Records.Length != 1
                    )
                        throw new Exception("종료 취소가 캡처를 보존하지 않음");
                    w.Close();
                    dialog = CloseDialog(w);
                    ClickDialog(dialog, "dialog-button-1");
                    dialog = null;
                    System.Diagnostics.Stopwatch wait = System.Diagnostics.Stopwatch.StartNew();
                    while (!closed && wait.ElapsedMilliseconds < 5000)
                    {
                        Pump();
                        System.Threading.Thread.Sleep(2);
                    }
                    if (!closed || new CaptureLibrary(Path.Combine(profile, "captures")).Records.Length != 0)
                        throw new Exception("저장하지 않기로 한 캡처가 다음 실행에 다시 열림");
                }
                finally
                {
                    if (!closed)
                    {
                        dialog?.Close();
                        foreach (Window owned in w.OwnedWindows.ToArray())
                            owned.Close();
                        Dispose(w);
                        w.Close();
                    }
                }
            });
            Check("U04 명시 PNG 저장 뒤 프로젝트 저장을 강제하지 않고 닫음", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "capture-close-saved-profile"), false);
                try
                {
                    TabEntry saved = CaptureFixture(w, "PNG 저장된 캡처 fixture");
                    saved.Document.Change(p => p.Base.Data[0] = 53);
                    w.Changed();
                    string image = Path.Combine(root, "capture-close-explicit-save.png");
                    Page snapshot = saved.Document.Page.Clone();
                    PageStore.SaveImage(snapshot, image, "PNG");
                    w.CompleteSavedSnapshot(saved, saved.Document, snapshot, image, false, false);
                    w.Show();
                    Pump();
                    Task<bool> closed = w.CloseEntries(new[] { saved });
                    WaitUi(closed);
                    if (
                        !closed.GetAwaiter().GetResult()
                        || w.Entries.Contains(saved)
                        || w.OwnedWindows.Any(x => x.Title == "미저장 문서")
                        || saved.ProjectPath != null
                    )
                        throw new Exception("합성 PNG 저장 후 편집 프로젝트 저장을 강제하지 않고 닫지 못함");
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("Mac 최소 작업대 실제 도구·목록 도달성 900x600/1280x860", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "minimum-access-profile"), false);
                try
                {
                    w.Active.Document.Change(p =>
                    {
                        for (int i = 0; i < 30; i++)
                            p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(10, 10, 30, 20) });
                    });
                    w.Changed();
                    w.Show();
                    Pump();
                    List<string> errors = new List<string>();
                    foreach (Size size in new[] { new Size(900, 600), new Size(1280, 860) })
                    {
                        w.Width = size.Width;
                        w.Height = size.Height;
                        Pump();
                        Control content = (Control)w.Content;
                        content.Measure(size);
                        content.Arrange(new Rect(size));
                        Pump();
                        void Reach(Control control, string name)
                        {
                            control.BringIntoView();
                            Pump();
                            Rect bounds = BoundsIn(control, content),
                                visible = bounds.Intersect(new Rect(content.Bounds.Size));
                            foreach (Visual ancestor in control.GetVisualAncestors())
                            {
                                if (ancestor == content)
                                    break;
                                if (ancestor.ClipToBounds || ancestor is DockPanel || ancestor is Grid)
                                    visible = visible.Intersect(BoundsIn(ancestor, content));
                            }
                            if (
                                control
                                    != w.GetVisualDescendants()
                                        .OfType<Button>()
                                        .Single(x =>
                                            Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "help-button"
                                        )
                                && control.GetVisualAncestors().Any(x => x is DockPanel)
                            )
                            {
                                Button help = w.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Single(x =>
                                        Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "help-button"
                                    );
                                Rect overlap = bounds.Intersect(BoundsIn(help, content));
                                if (overlap.Width > 0 && overlap.Height > 0)
                                    errors.Add(name + " 도움말과 겹침 " + overlap);
                            }
                            followupLayouts.Add(
                                new
                                {
                                    name,
                                    size = size.ToString(),
                                    bounds = bounds.ToString(),
                                    visible = visible.ToString(),
                                }
                            );
                            if (
                                bounds.Width <= 0
                                || bounds.Height <= 0
                                || visible.Width < bounds.Width - .5
                                || visible.Height < bounds.Height - .5
                            )
                                errors.Add(name + " / " + size + " / " + bounds + " visible " + visible);
                        }
                        foreach (
                            Button button in w.GetVisualDescendants()
                                .OfType<Button>()
                                .Where(x =>
                                    (Avalonia.Automation.AutomationProperties.GetAutomationId(x) ?? "").StartsWith(
                                        "tool-",
                                        StringComparison.Ordinal
                                    )
                                    || Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "help-button"
                                    || Avalonia.Automation.AutomationProperties.GetName(x)
                                        == "현재 캔버스에 이미지 삽입"
                                )
                                .ToArray()
                        )
                            Reach(button, "도구 " + Avalonia.Automation.AutomationProperties.GetName(button));
                        ListBox list = Read<ListBox>(w, "elements");
                        Reach(list, "문서 요소 목록");
                        Reach(
                            w.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(x =>
                                    Avalonia.Automation.AutomationProperties.GetAutomationId(x)
                                    == "canvas-size-inspector"
                                ),
                            "선택 정보 크기 버튼"
                        );
                        ListBoxItem last = list.Items.OfType<ListBoxItem>().Last();
                        list.ScrollIntoView(last);
                        Pump();
                        Reach(last, "마지막 요소 행");
                        Reach(last.GetVisualDescendants().OfType<Button>().Single(), "마지막 요소 삭제");
                        foreach (
                            string tool in new[]
                            {
                                "move",
                                "select",
                                "brush",
                                "highlighter",
                                "eraser",
                                "text",
                                "line",
                                "rectangle",
                                "ellipse",
                                "arrow",
                            }
                        )
                        {
                            Click(w, "tool-" + tool);
                            Pump();
                            Control options = w.GetVisualDescendants()
                                .OfType<Control>()
                                .Single(x =>
                                    Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "tool-options"
                                );
                            ScrollViewer canvasScroll = Read<ScrollViewer>(w, "scroll");
                            if (BoundsIn(options, content).Left < BoundsIn(canvasScroll, content).Right)
                                throw new Exception("도구 옵션이 캔버스 위에 남음: " + tool);
                            Grid tabRow = w.GetVisualDescendants()
                                .OfType<Grid>()
                                .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "tab-row");
                            if (Math.Abs(BoundsIn(canvasScroll, content).Top - 80) > .1 || tabRow.Bounds.Height > 40)
                                throw new Exception("메뉴40/탭40 높이 위반");
                            foreach (
                                Control input in options
                                    .GetVisualDescendants()
                                    .OfType<Control>()
                                    .Where(x =>
                                        x.IsEffectivelyVisible
                                        && (x is Button || x is Slider || x is TextBox)
                                        && !x.GetVisualAncestors()
                                            .TakeWhile(a => a != options)
                                            .Any(a => a is Button || a is Slider || a is TextBox)
                                    )
                                    .ToArray()
                            )
                                Reach(
                                    input,
                                    "우측 도구 옵션 "
                                        + tool
                                        + " "
                                        + Avalonia.Automation.AutomationProperties.GetAutomationId(input)
                                );
                            Slider strokeSlider = Read<Slider>(w, "widthSlider");
                            TextBox strokeField = Read<TextBox>(w, "widthBox");
                            if (
                                strokeSlider.IsEffectivelyVisible
                                != (tool != "move" && tool != "select" && tool != "text")
                            )
                                throw new Exception("두께 옵션 표시 불일치: " + tool);
                            if (
                                strokeSlider.IsEffectivelyVisible
                                && (
                                    BoundsIn(strokeSlider, content).Right > BoundsIn(strokeField, content).Left - .5
                                    || strokeField.Bounds.Width > 44.1
                                )
                            )
                                throw new Exception("우측 두께 슬라이더/44px 입력 겹침");
                            followupLayouts.Add(InspectPopup(options, "최소 작업대 " + tool, false));
                            Render(content, "minimum-tool-" + tool + "-" + (int)size.Width);
                        }
                        ScrollViewer beforeScroll = Read<ScrollViewer>(w, "scroll");
                        double expanded = beforeScroll.Bounds.Width;
                        Click(w, "inspector-toggle");
                        Pump();
                        if (beforeScroll.Bounds.Width < expanded + 239)
                            throw new Exception("패널 접기 후 캔버스 폭 미확보");
                        Click(w, "inspector-toggle");
                        Pump();
                        if (Math.Abs(beforeScroll.Bounds.Width - expanded) > .1)
                            throw new Exception("패널 복원 폭 변경");
                        Render(content, "minimum-workbench-" + (int)size.Width + "x" + (int)size.Height);
                    }
                    if (errors.Count > 0)
                        throw new Exception(String.Join("\n", errors));
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("같은 UI 코드의 1280/900 레이아웃·내장 글꼴·벡터 아이콘", () =>
            {
                EditorWindow window = new EditorWindow(Path.Combine(root, "layout-profile"), false);
                try
                {
                    window.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    foreach (int width in new[] { 1280, 900 })
                    {
                        window.Width = width;
                        window.Height = 800;
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        Control content = (Control)window.Content;
                        content.Measure(new Size(width, 800));
                        content.Arrange(new Rect(0, 0, width, 800));
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        using RenderTargetBitmap image = new RenderTargetBitmap(
                            new PixelSize(width, 800),
                            new Vector(96, 96)
                        );
                        image.Render(content);
                        image.Save(Path.Combine(root, $"layout-{width}.png"), PngBitmapEncoderOptions.Default);
                        if (window.Canvas.Bounds.Width <= 0)
                            throw new Exception("캔버스 레이아웃 실패");
                    }
                }
                finally
                {
                    Dispose(window);
                }
            });
            Check("탭별 Undo/Redo·선택·표시 순서 독립", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "tabs-profile"), false);
                try
                {
                    TabEntry first = w.Active;
                    first.Document.Change(p =>
                        p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(2, 4, 30, 20) })
                    );
                    w.PasteRaster(new Raster(31, 27), true);
                    TabEntry second = w.Active;
                    first.Document.Undo();
                    if (first.Document.Page.Elements.Count != 0 || second.Document.Page.W != 31)
                        throw new Exception("탭 독립성 실패");
                    first.Document.Redo();
                    w.MoveTab(first.Id, second.Id);
                    if (w.Entries.Last() != first)
                        throw new Exception("탭 순서 실패");
                    w.Activate(first);
                    if (first.Document.Page.Elements.Count != 1)
                        throw new Exception("Undo 복원 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("픽셀 선택 원크기 이동·한 제스처 한Undo·다른 탭 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "pixels-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        for (int y = 20; y < 22; y++)
                        for (int x = 20; x < 23; x++)
                        {
                            int i = (y * p.W + x) * 4;
                            p.Base.Data[i] = 200;
                            p.Base.Data[i + 1] = 20;
                            p.Base.Data[i + 2] = 30;
                        }
                        p.Selection = new Box(20, 20, 3, 2);
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    Document other = w.Entries[0].Document;
                    Page untouched = other.Page.Clone();
                    int otherUndo = other.UndoCount;
                    w.Canvas.FixtureGesture("move", new Point(21, 21), new Point(41, 51), KeyModifiers.Control);
                    if (
                        doc.UndoCount != undo + 1
                        || doc.Page.Selection.W != 3
                        || doc.Page.Selection.H != 2
                        || !doc
                            .Page.Base.Crop(new Box(40, 50, 3, 2))
                            .Data.SequenceEqual(before.Base.Crop(new Box(20, 20, 3, 2)).Data)
                    )
                        throw new Exception("픽셀 이동/크기/Undo 실패");
                    if (!other.Page.Same(untouched) || other.UndoCount != otherUndo)
                        throw new Exception("다른 탭 오염");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("픽셀 Undo 복원 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("이미지 모서리 비율·원본 래스터·clip·Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "image-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element el = new Element
                        {
                            Kind = "image",
                            Raster = new Raster(20, 30),
                            Box = new Box(50, 60, 20, 30),
                            Clip = new Box(50, 60, 10, 15),
                        };
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture("move", new Point(70, 90), new Point(90, 120), KeyModifiers.Control);
                    Element image = doc.Page.Elements.Last();
                    if (
                        image.Box.W != 40
                        || image.Box.H != 60
                        || image.Raster.W != 20
                        || image.Clip.W != 20
                        || image.Clip.H != 30
                        || doc.UndoCount != undo + 1
                    )
                        throw new Exception("모서리 비율/원본/clip 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("이미지 Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("캔버스 crop/whiteexpand 무재샘플링·잘린 내용 Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "crop-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    w.Canvas.FixtureGesture("move", new Point(200, 160), new Point(150, 110), KeyModifiers.None);
                    if (
                        doc.Page.W != 150
                        || doc.Page.H != 110
                        || !doc.Page.Base.Data.SequenceEqual(before.Base.Crop(new Box(0, 0, 150, 110)).Data)
                    )
                        throw new Exception("crop 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("잘린 내용 복원 실패");
                    w.Canvas.FixtureGesture("move", new Point(200, 160), new Point(240, 200), KeyModifiers.None);
                    if (
                        doc.Page.W != 240
                        || doc.Page.H != 200
                        || !doc.Page.Base.Crop(new Box(0, 0, 200, 160)).Same(before.Base)
                    )
                        throw new Exception("흰 확장/원본 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("확장 Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("펜 연속 경로 한Undo·독립 도형 생성", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "draw-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.Ink = new Ink(0, 0, 0);
                    w.Canvas.FixtureGesture(
                        "brush",
                        new[] { new Point(20, 20), new Point(40, 35), new Point(60, 25) },
                        KeyModifiers.None
                    );
                    if (
                        doc.UndoCount != undo + 1
                        || doc.Page.Render().Same(before.Render())
                        || w.Canvas.Tool != "brush"
                    )
                        throw new Exception("펜 합성 경로/Undo/연속도구 실패");
                    doc.Undo();
                    w.Canvas.FixtureGesture("rectangle", new Point(20, 30), new Point(70, 60), KeyModifiers.None);
                    if (
                        doc.Page.Elements.Count != 1
                        || doc.Page.Elements[0].Kind != "rectangle"
                        || w.Canvas.Tool != "rectangle"
                        || doc.Page.Selected != null
                    )
                        throw new Exception("독립 도형/생성후 도구유지·비선택 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("도형 Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("현재 캔버스 붙여넣기 원본·새 탭 미저장", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "paste-profile"), false);
                try
                {
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.PasteRaster(new Raster(1300, 900), false);
                    Element image = doc.Page.Elements.Last();
                    if (
                        image.Raster.W != 1300
                        || image.Box.W != 1300
                        || image.Box.H != 900
                        || doc.Page.W != 1300
                        || doc.Page.H != 900
                        || !doc.Dirty
                        || doc.UndoCount != undo + 1
                    )
                        throw new Exception("F17 현재 캔버스 1:1/확장/한Undo 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F17 확장+삽입 Undo 복원 실패");
                    w.PasteRaster(new Raster(7, 5), true);
                    if (!w.Active.Document.Dirty)
                        throw new Exception("새 탭 미저장 누락");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("기본 글꼴 저장/재시작·기존 문서 글꼴 보존", () =>
            {
                string profile = Path.Combine(root, "font-profile");
                EditorWindow w = new EditorWindow(profile, false);
                try
                {
                    w.Active.Document.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "기존 글꼴",
                                FontFamily = "Missing Fixture Font",
                                Box = new Box(1, 2, 120, 50),
                            }
                        )
                    );
                    string name = FontCatalog.Names().FirstOrDefault(x => x != FontCatalog.DefaultName)
                        ?? FontCatalog.DefaultName;
                    w.ApplyDefaultFont(name);
                    if (w.Active.Document.Page.Elements[0].FontFamily != "Missing Fixture Font")
                        throw new Exception("기존 지정 글꼴 변경");
                    EditorWindow reloaded = new EditorWindow(profile, false);
                    try
                    {
                        if (reloaded.FontFamily.Name != FontCatalog.Resolve(name).Name)
                            throw new Exception("글꼴 재시작 실패");
                    }
                    finally
                    {
                        Dispose(reloaded);
                    }
                }
                finally
                {
                    Dispose(w);
                    FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                }
            });
            Check("이미지 8핸들 자유 크기·clip 좌표/확장필드·원본·각 1Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "handles-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Raster source = new Raster(20, 30);
                        source.Data[0] = 17;
                        source.Data[source.Data.Length - 2] = 203;
                        source.Extra["original"] = "fixture";
                        Element el = new Element
                        {
                            Kind = "image",
                            Raster = source,
                            Box = new Box(60, 50, 40, 60),
                            Clip = new Box(65, 56, 20, 30),
                        };
                        el.Clip.Extra["future"] = "clip-v2";
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    Point[] handles =
                    {
                        new Point(60, 50),
                        new Point(80, 50),
                        new Point(100, 50),
                        new Point(60, 80),
                        new Point(100, 80),
                        new Point(60, 110),
                        new Point(80, 110),
                        new Point(100, 110),
                    };
                    Box[] boxes =
                    {
                        new Box(70, 56, 30, 54),
                        new Box(60, 56, 40, 54),
                        new Box(60, 56, 50, 54),
                        new Box(70, 50, 30, 60),
                        new Box(60, 50, 50, 60),
                        new Box(70, 50, 30, 66),
                        new Box(60, 50, 40, 66),
                        new Box(60, 50, 50, 66),
                    };
                    Box[] clips =
                    {
                        new Box(74, 61, 15, 27),
                        new Box(65, 61, 20, 27),
                        new Box(66, 61, 25, 27),
                        new Box(74, 56, 15, 30),
                        new Box(66, 56, 25, 30),
                        new Box(74, 57, 15, 33),
                        new Box(65, 57, 20, 33),
                        new Box(66, 57, 25, 33),
                    };
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    for (int i = 0; i < handles.Length; i++)
                    {
                        Point from = handles[i];
                        w.Canvas.FixtureGesture(
                            "move",
                            from,
                            new Point(from.X + 10, from.Y + 6),
                            KeyModifiers.Shift | KeyModifiers.Control
                        );
                        Element image = doc.Page.Elements.Single();
                        if (
                            !image.Box.Same(boxes[i])
                            || image.Clip.X != clips[i].X
                            || image.Clip.Y != clips[i].Y
                            || image.Clip.W != clips[i].W
                            || image.Clip.H != clips[i].H
                            || !Json.Equal(image.Clip.Extra, before.Elements[0].Clip.Extra)
                            || !image.Raster.Same(before.Elements[0].Raster)
                            || doc.UndoCount != undo + 1
                        )
                            throw new Exception("8핸들/clip/원본/Undo 실패: " + i);
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("8핸들 Undo 복원 실패: " + i);
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("이미지 네 모서리 비율 고정·Shift 자유 크기 대조", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "ratio-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element el = new Element
                        {
                            Kind = "image",
                            Raster = new Raster(40, 60),
                            Box = new Box(60, 50, 40, 60),
                        };
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    Page before = doc.Page.Clone();
                    Point[] corners =
                    {
                        new Point(60, 50),
                        new Point(100, 50),
                        new Point(60, 110),
                        new Point(100, 110),
                    };
                    Box[] expected =
                    {
                        new Box(70, 65, 30, 45),
                        new Box(60, 35, 50, 75),
                        new Box(70, 50, 30, 45),
                        new Box(60, 50, 50, 75),
                    };
                    foreach (int i in Enumerable.Range(0, 4))
                    {
                        Point from = corners[i];
                        w.Canvas.FixtureGesture("move", from, new Point(from.X + 10, from.Y + 6), KeyModifiers.Control);
                        if (!doc.Page.Elements[0].Box.Same(expected[i]))
                            throw new Exception("모서리 비율/반대편 고정 실패: " + i);
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("비율 Undo 실패: " + i);
                    }
                    w.Canvas.FixtureGesture(
                        "move",
                        new Point(100, 110),
                        new Point(120, 120),
                        KeyModifiers.Control | KeyModifiers.Shift
                    );
                    if (doc.Page.Elements[0].Box.W != 60 || doc.Page.Elements[0].Box.H != 70)
                        throw new Exception("Shift 자유 크기 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("Shift Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("캔버스 손잡이 무이동/원점복귀·clip/선택/이력 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "canvas-noop-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element el = new Element { Kind = "rectangle", Box = new Box(20, 30, 50, 30) };
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                        p.Selection = new Box(90, 50, 3, 2);
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture("move", new Point(200, 160), new Point(200, 160), KeyModifiers.None);
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("손잡이 클릭이 문서를 변경함");
                    w.Canvas.FixtureGesture(
                        "move",
                        new[] { new Point(200, 160), new Point(230, 180), new Point(200, 160) },
                        KeyModifiers.None
                    );
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || doc.Page.Elements[0].Clip != null)
                        throw new Exception("손잡이 원점복귀가 clip/선택/이력을 변경함");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("네 도형 재선택·clip 밖 선택 거절·선택만 변경시 Undo0", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "reselect-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    foreach (string kind in new[] { "rectangle", "ellipse", "line", "arrow" })
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element el = new Element
                            {
                                Kind = kind,
                                Box = new Box(20, 30, 50, 30),
                                Clip = new Box(20, 30, 20, 30),
                            };
                            p.Elements.Add(el);
                            p.Selected = null;
                            p.Selection = new Box(100, 100, 5, 5);
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        Guid id = doc.Page.Elements[0].Id;
                        w.Canvas.FixtureGesture("move", new Point(30, 40), new Point(30, 40), KeyModifiers.Control);
                        if (
                            doc.Page.Selected != id
                            || doc.Page.Selection != null
                            || !doc.Page.SameContent(before)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("도형 재선택/Undo0 실패: " + kind);
                        w.Canvas.FixtureGesture("move", new Point(60, 45), new Point(60, 45), KeyModifiers.Control);
                        if (doc.Page.Selected != null || !doc.Page.SameContent(before) || doc.UndoCount != undo)
                            throw new Exception("clip 밖 선택/Undo0 실패: " + kind);
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("스냅 원점복귀 실제 변경 1Undo·Ctrl 해제시 내용/Redo 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "snap-profile"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element el = new Element { Kind = "rectangle", Box = new Box(10, 10, 20, 20) };
                        p.Elements.Add(el);
                        p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(12, 80, 50, 20) });
                        p.Selected = el.Id;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    Point[] path = { new Point(20, 20), new Point(28, 25), new Point(20, 20) };
                    w.Canvas.FixtureGesture("move", path, KeyModifiers.None);
                    if (doc.Page.Elements[0].Box.X != 12 || doc.UndoCount != undo + 1)
                        throw new Exception("스냅 원점복귀 Undo 유실");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("스냅 Undo 실패");
                    int redo = doc.RedoCount;
                    w.Canvas.FixtureGesture("move", path, KeyModifiers.Control);
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || doc.RedoCount != redo)
                        throw new Exception("Ctrl 스냅 해제/무변경 이력 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("픽셀 선택 확장필드·드래그 중 탭전환 취소·양쪽 문서 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "cancel-profile"), false);
                try
                {
                    TabEntry other = w.Active;
                    Page untouched = other.Document.Page.Clone();
                    int otherUndo = other.Document.UndoCount;
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        p.Selection = new Box(20, 20, 3, 2);
                        p.Selection.Extra["future"] = "selection-v2";
                        p.Base.Data[(20 * p.W + 20) * 4] = 17;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture(
                        "move",
                        new[] { new Point(21, 21), new Point(31, 31), new Point(41, 51) },
                        KeyModifiers.Control
                    );
                    if (!Json.Equal(doc.Page.Selection.Extra, before.Selection.Extra) || doc.UndoCount != undo + 1)
                        throw new Exception("픽셀 선택 확장필드/한Undo 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("픽셀 확장필드 Undo 실패");
                    IEnumerable<Point> Interrupted()
                    {
                        yield return new Point(21, 21);
                        yield return new Point(31, 31);
                        w.Activate(other);
                        yield return new Point(41, 51);
                    }
                    w.Canvas.FixtureGesture("move", Interrupted(), KeyModifiers.Control);
                    if (
                        !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || !other.Document.Page.Same(untouched)
                        || other.Document.UndoCount != otherUndo
                        || w.Canvas.HasGesture
                        || w.Canvas.Document != other.Document
                        || Document.ExternalRetainedBytes != 0
                    )
                        throw new Exception("탭전환 중 취소/선택/Undo/예약 해제 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F01 글꼴 선택기 실제 Click·전체목록·검색·키보드·없는이름 보존", () =>
            {
                FontPicker picker = new FontPicker { Value = "PickCanvas Missing Font Fixture 794e3804", Width = 240 };
                Window host = new Window
                {
                    Content = picker,
                    Width = 320,
                    Height = 150,
                };
                int changed = 0;
                picker.Changed += _ => changed++;
                try
                {
                    host.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    string[] expectedNames = FontCatalog.Names().ToArray();
                    picker.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    string[] missing = expectedNames
                        .Except(picker.ItemNames, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (
                        !picker.IsListOpen
                        || missing.Length != 0
                        || !picker.ItemNames.Contains(picker.Value)
                        || changed != 0
                    )
                        throw new Exception(
                            "F01 클릭 즉시 전체목록/없는이름 유지 실패: open="
                                + picker.IsListOpen
                                + " count="
                                + picker.ItemCount
                                + " expected="
                                + expectedNames.Length
                                + " missing="
                                + String.Join(",", missing)
                                + " current="
                                + picker.Value
                                + " contains="
                                + picker.ItemNames.Contains(picker.Value)
                                + " changed="
                                + changed
                        );
                    picker.CloseList();
                    if (picker.Value != "PickCanvas Missing Font Fixture 794e3804" || changed != 0)
                        throw new Exception("F01 닫기 취소가 이름을 바꿈");
                    picker.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    picker.Search(FontCatalog.DefaultName);
                    if (picker.ItemCount != 1 || picker.ItemNames[0] != FontCatalog.DefaultName)
                        throw new Exception("F01 글꼴 검색 실패");
                    TextBox search = (TextBox)
                        typeof(FontPicker)
                            .GetField(
                                "search",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                            )
                            .GetValue(picker);
                    search.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Enter,
                            Source = search,
                        }
                    );
                    if (picker.Value != FontCatalog.DefaultName || picker.IsListOpen || changed != 1)
                        throw new Exception("F01 키보드 확정/중복변경 실패");
                }
                finally
                {
                    picker.CloseList();
                    host.Close();
                }
            });
            Check("F01 설정/텍스트 production 글꼴선택 열기·검색·취소는 문서/Undo 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-font-production"), false);
                Window dialog = null;
                try
                {
                    w.Active.Document.Change(p =>
                    {
                        Element text = new Element
                        {
                            Kind = "text",
                            Text = "한글 ABC",
                            FontFamily = "PickCanvas Missing Font Fixture 794e3804",
                            Box = new Box(30, 30, 160, 60),
                        };
                        p.Elements.Add(text);
                        p.Selected = text.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    bool dirty = doc.Dirty;
                    FontPicker picker = w.GetVisualDescendants()
                        .OfType<FontPicker>()
                        .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "text-font-picker");
                    picker.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    picker.Search("No Matching Font Fixture 6459");
                    if (picker.ItemCount != 0)
                        throw new Exception("F01 검색 결과 없음 표시 실패");
                    picker.CloseList();
                    if (
                        !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || doc.Dirty != dirty
                        || picker.Value != before.Elements[0].FontFamily
                    )
                        throw new Exception("F01 글꼴 검색/취소가 문서를 편집함");
                    typeof(EditorWindow)
                        .GetMethod(
                            "Settings",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        )
                        .Invoke(w, null);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    dialog = w.OwnedWindows.Single(x => x.Title == "환경설정");
                    FontPicker defaults = dialog
                        .GetVisualDescendants()
                        .OfType<FontPicker>()
                        .Single(x =>
                            Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "default-font-picker"
                        );
                    defaults.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    if (!defaults.IsListOpen || defaults.ItemCount == 0)
                        throw new Exception("F01 기본 글꼴 클릭 즉시 목록 실패");
                    defaults.CloseList();
                    dialog.Close();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    dialog = null;
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("F01 기본 글꼴 목록 열기가 문서를 변경함");
                }
                finally
                {
                    dialog?.Close();
                    Dispose(w);
                }
            });
            Check("F07 텍스트 focus/hover 배경·검정 template 제거·투명 저장/Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-text-focus"), false);
                try
                {
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.EditText(null, new Point(30, 30));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    TextBox editor = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    editor.Text = "한글 ABC123";
                    editor.Focus();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    foreach (
                        string key in new[]
                        {
                            "TextControlBackground",
                            "TextControlBackgroundPointerOver",
                            "TextControlBackgroundFocused",
                        }
                    )
                    {
                        if (editor.Resources[key] is not ISolidColorBrush brush || brush.Color.A != 0)
                            throw new Exception("F07 투명 편집배경 focus 리소스 실패: " + key);
                    }
                    if (
                        editor
                            .GetVisualDescendants()
                            .OfType<Border>()
                            .Any(x =>
                                x.Bounds.Width > editor.Bounds.Width * .8
                                && x.Bounds.Height > editor.Bounds.Height * .8
                                && x.Background is ISolidColorBrush fill
                                && fill.Color.A > 240
                                && fill.Color.R + fill.Color.G + fill.Color.B < 60
                            )
                    )
                        throw new Exception("F07 focus template 검정 배경 잔류");
                    using (
                        RenderTargetBitmap bitmap = new RenderTargetBitmap(
                            new PixelSize(
                                (int)Math.Ceiling(editor.Bounds.Width),
                                (int)Math.Ceiling(editor.Bounds.Height)
                            ),
                            new Vector(96, 96)
                        )
                    )
                    {
                        bitmap.Render(editor);
                        bitmap.Save(Path.Combine(root, "feedback-text-focused.png"), PngBitmapEncoderOptions.Default);
                    }
                    if (
                        !w.CommitText()
                        || doc.Page.Elements.Single().TextBackground != null
                        || doc.UndoCount != undo + 1
                    )
                        throw new Exception("F07 투명 text 확정/한Undo 실패");
                    string path = Path.Combine(root, "feedback-text-transparent.pickcanvas");
                    PageStore.SaveProject(doc.Page, path);
                    if (!PageStore.Load(path).Same(doc.Page))
                        throw new Exception("F07 투명 text 왕복 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F07 투명 text Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F07 기존 텍스트 배경색 draft 격리·Esc취소·확정/저장/Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-text-background"), false);
                try
                {
                    w.Active.Document.Change(p =>
                    {
                        Element text = new Element
                        {
                            Kind = "text",
                            Text = "기존 한글 ABC",
                            Ink = new Ink(.1, .1, .1),
                            TextBackground = new Ink(.8, .8, .7),
                            Box = new Box(30, 30, 170, 70),
                        };
                        text.TextBackground.Extra["future"] = "background-metadata";
                        p.Elements.Add(text);
                        p.Selected = text.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.EditText(doc.Page.Elements[0], new Point(30, 30));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Click(w, "text-background-button");
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    Hex(palette, "#33669980");
                    palette.Close(false);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("F07 draft palette가 확정 전 원본문서/Undo를 변경함");
                    TextBox editor = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    editor.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Escape,
                            Source = editor,
                        }
                    );
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("F07 기존 text Esc취소가 색/배경을 남김");
                    w.EditText(doc.Page.Elements[0], new Point(30, 30));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Click(w, "text-background-button");
                    Hex(palette, "#33669980");
                    palette.Close(false);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (
                        !w.CommitText()
                        || doc.Page.Elements[0].TextBackground == null
                        || Math.Abs(doc.Page.Elements[0].TextBackground.A - 128 / 255.0) > .002
                        || doc.UndoCount != undo + 1
                        || !Json.Equal(
                            doc.Page.Elements[0].TextBackground.Extra,
                            before.Elements[0].TextBackground.Extra
                        )
                    )
                        throw new Exception("F07 배경색/투명도/추가필드 확정/한Undo 실패");
                    Page applied = doc.Page.Clone();
                    string path = Path.Combine(root, "feedback-text-background.pickcanvas");
                    PageStore.SaveProject(applied, path);
                    Page reopened = PageStore.Load(path);
                    if (!reopened.Same(applied) || !reopened.Render().Same(applied.Render()))
                        throw new Exception("F07 text 배경 저장/재열기 결과 불일치");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F07 배경색 Undo 실패");
                    doc.Redo();
                    if (!doc.Page.Same(applied))
                        throw new Exception("F07 배경색 Redo 실패");
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                }
            });
            Check("F07 125% 기존text 편집 원본 이중표시 제거·모델/저장불변·취소복원", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-text-render"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element text = new Element
                        {
                            Kind = "text",
                            Text = "한글 ABC123",
                            Ink = new Ink(1, 0, 0),
                            FontSize = 30,
                            Box = new Box(30, 30, 150, 60),
                        };
                        p.Elements.Add(text);
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(190, 130, 25, 25),
                                Ink = new Ink(0, 0, 1),
                                LineWidth = 4,
                            }
                        );
                        p.Selected = text.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    w.Canvas.Zoom = 1.25;
                    w.Canvas.Refresh(true);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Raster Snapshot()
                    {
                        using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                            new PixelSize(
                                (int)Math.Ceiling(w.Canvas.Bounds.Width),
                                (int)Math.Ceiling(w.Canvas.Bounds.Height)
                            ),
                            new Vector(96, 96)
                        );
                        bitmap.Render(w.Canvas);
                        return Raster.FromBitmapSource(bitmap);
                    }
                    int Red(Raster image)
                    {
                        int n = 0;
                        for (int y = 70; y < 140; y++)
                        for (int x = 70; x < 255; x++)
                        {
                            int at = (y * image.W + x) * 4;
                            if (image.Data[at] > 160 && image.Data[at + 1] < 80 && image.Data[at + 2] < 80)
                                n++;
                        }
                        return n;
                    }
                    Page before = doc.Page.Clone();
                    Raster beforeCanvas = Snapshot(),
                        beforeSave = doc.Page.Render();
                    int undo = doc.UndoCount;
                    if (Red(beforeCanvas) < 20)
                        throw new Exception("F07 glyph 자체 표본이 생성되지 않음");
                    w.EditText(doc.Page.Elements[0], new Point(30, 30));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    Raster during = Snapshot();
                    if (
                        w.EditingTextElementId != before.Elements[0].Id
                        || Math.Abs(edit.FontSize - 37.5) > .01
                        || Red(during) != 0
                        || !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || !doc.Page.Render().Same(beforeSave)
                    )
                        throw new Exception("F07 편집중 원본 glyph 이중표시/줌/모델/저장 오염");
                    if (!during.Crop(new Box(265, 190, 40, 40)).Same(beforeCanvas.Crop(new Box(265, 190, 40, 40))))
                        throw new Exception("F07 편집중 다른 요소 렌더 변경");
                    edit.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Escape,
                            Source = edit,
                        }
                    );
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (
                        w.EditingTextElementId != null
                        || !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || !Snapshot().Same(beforeCanvas)
                    )
                        throw new Exception("F07 취소후 표시/모델/Undo 복원 실패");
                    w.EditText(doc.Page.Elements[0], new Point(30, 30));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.Text = "새 글자 ABC";
                    if (!w.CommitText() || w.EditingTextElementId != null || doc.UndoCount != undo + 1)
                        throw new Exception("F07 편집확정 표시/한Undo 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F07 텍스트 표시전용 숨김 뒤 Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F14 production flyout 색/알파 실제RGBA·한Undo·취소·대상삭제 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-color"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160, new byte[200 * 160 * 4]), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element element = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(30, 30, 80, 60),
                            LineWidth = 10,
                            Ink = new Ink(.8, .1, .1),
                        };
                        element.Ink.Extra["future"] = "ink-metadata";
                        p.Elements.Add(element);
                        p.Selected = element.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    Ink toolBefore = w.Canvas.Ink.Clone();
                    Click(w, "color-button");
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    if (!palette.IsOpen || w.OwnedWindows.Any())
                        throw new Exception("F14 flyout 대신 모달 창을 엶");
                    object popup = Read<object>(palette, "flyout");
                    Control panel = (Control)popup.GetType().GetProperty("Content").GetValue(popup);
                    Button swatch = panel
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(x =>
                            Avalonia.Automation.AutomationProperties.GetAutomationId(x)?.StartsWith("color-swatch-")
                            == true
                        );
                    swatch.Focus();
                    foreach (Key key in new[] { Key.Delete, Key.Left, Key.Right, Key.Z })
                    {
                        swatch.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = swatch,
                                Key = key,
                                KeyModifiers = key == Key.Z ? KeyModifiers.Control : KeyModifiers.None,
                            }
                        );
                        if (!palette.IsOpen || !doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("F14 popup 키가 문서 명령으로 누수됨: " + key);
                    }
                    Hex(palette, "#33669980");
                    Read<Slider>(palette, "alpha").Value = 60;
                    Read<Slider>(palette, "alpha").Value = 128 / 255.0 * 100;
                    palette.Close(false);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (
                        doc.UndoCount != undo + 1
                        || Math.Abs(doc.Page.Elements[0].Ink.A - 128 / 255.0) > .002
                        || !Json.Equal(doc.Page.Elements[0].Ink.Extra, before.Elements[0].Ink.Extra)
                    )
                        throw new Exception("F14 알파/추가필드/한Undo 실패");
                    Raster output = doc.Page.Render();
                    int pixel = (35 * output.W + 70) * 4;
                    if (
                        Math.Abs(output.Data[pixel] - 26) > 2
                        || Math.Abs(output.Data[pixel + 1] - 51) > 2
                        || Math.Abs(output.Data[pixel + 2] - 77) > 2
                        || Math.Abs(output.Data[pixel + 3] - 128) > 1
                    )
                        throw new Exception(
                            "F14 출력 premultiplied RGBA 실패: " + String.Join(",", output.Data.Skip(pixel).Take(4))
                        );
                    Page applied = doc.Page.Clone();
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F14 Undo 실패");
                    doc.Redo();
                    if (!doc.Page.Same(applied))
                        throw new Exception("F14 Redo 실패");
                    before = doc.Page.Clone();
                    undo = doc.UndoCount;
                    toolBefore = w.Canvas.Ink.Clone();
                    Click(w, "color-button");
                    Hex(palette, "#CC2255AA");
                    palette.Close(true);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (
                        !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || !w.Canvas.Ink.Same(toolBefore)
                        || Document.ExternalRetainedBytes != 0
                    )
                        throw new Exception("F14 취소가 문서/도구/이력을 변경함");
                    Click(w, "color-button");
                    Hex(palette, "#44AABB");
                    Guid id = doc.Page.Elements[0].Id;
                    doc.Change(p =>
                    {
                        p.Elements.RemoveAll(x => x.Id == id);
                        p.Selected = null;
                    });
                    Page deleted = doc.Page.Clone();
                    palette.Close(true);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (!doc.Page.Same(deleted))
                        throw new Exception("F14 취소가 삭제된 요소 또는 다른 편집을 부활/덮어씀");
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                }
            });
            Check("F14 palette 미리보기 뒤 펜/Delete 명령의 Undo 스냅샷 격리", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-color-interleave"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(30, 30, 80, 60),
                            Ink = new Ink(.8, .1, .1),
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    foreach (bool delete in new[] { false, true })
                    {
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        Click(w, "color-button");
                        Hex(palette, "#336699");
                        if (delete)
                            w.RaiseEvent(
                                new KeyEventArgs
                                {
                                    RoutedEvent = InputElement.KeyDownEvent,
                                    Source = w.Canvas,
                                    Key = Key.Delete,
                                }
                            );
                        else
                            w.Canvas.FixtureGesture(
                                "brush",
                                new Point(130, 110),
                                new Point(150, 120),
                                KeyModifiers.None
                            );
                        palette.Close(true);
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        if (doc.UndoCount != undo + 2)
                            throw new Exception("F14 색 확정/다음 명령 각각 1Undo 실패: " + delete);
                        doc.Undo();
                        if (doc.Page.Elements.Single().Ink.Color != Color.Parse("#336699"))
                            throw new Exception("F14 다음 명령 Undo의 색상 상태 오류");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("F14 팔레트 preview가 과거 스냅샷으로 누수됨: " + delete);
                    }
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                }
            });
            Check("F14 탭전환 후 원본문서/요소 고정·다른탭 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-color-target"), false);
                try
                {
                    TabEntry other = w.Active;
                    Page untouched = other.Document.Page.Clone();
                    int otherUndo = other.Document.UndoCount;
                    w.PasteRaster(new Raster(200, 160), true);
                    TabEntry target = w.Active;
                    target.Document.Change(p =>
                    {
                        Element e = new Element { Kind = "rectangle", Box = new Box(30, 30, 80, 60) };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    w.Changed();
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Click(w, "color-button");
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    Hex(palette, "#5588AA");
                    w.Activate(other);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    bool stillOpen = palette.IsOpen;
                    if (stillOpen)
                    {
                        Hex(palette, "#AA2255");
                        palette.Close(false);
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        if (target.Document.Page.Elements[0].Ink.Color.R != 170)
                            throw new Exception("F14 열기 당시 원본 요소 대신 다른 대상 사용");
                    }
                    if (
                        !other.Document.Page.Same(untouched)
                        || other.Document.UndoCount != otherUndo
                        || target.Document.UndoCount > 2
                    )
                        throw new Exception("F14 탭전환 색상 대상/Undo 오염");
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                }
            });
            Check("F02 CJK 버튼/입력 실제 glyph 윗여백·아랫여백 125~200%", () =>
            {
                Skin.SetLight(false);
                foreach (string family in new[] { FontCatalog.DefaultName, validationSystemFont })
                {
                    if (!FontCatalog.IsAvailable(family))
                        continue;
                    foreach (string kind in new[] { "button", "input" })
                    {
                        Control sample;
                        Button button = Skin.Button("가나다 ABC123", "CJK 기준선 자체 표본", () => { });
                        TextBox input = Skin.Field("가나다 ABC123", 220, "CJK 입력 자체 표본");
                        sample = kind == "button" ? button : input;
                        sample.Width = 220;
                        sample.Margin = new Thickness(0);
                        sample.Focusable = false;
                        Window host = new Window
                        {
                            Content = sample,
                            Width = 220,
                            Height = 30,
                            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
                            FontFamily = FontCatalog.Resolve(family),
                            FontSize = kind == "button" ? 12 : 13,
                            Background = Skin.Background,
                        };
                        try
                        {
                            host.Show();
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                            sample.Measure(new Size(220, 30));
                            sample.Arrange(new Rect(0, 0, 220, 30));
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                            {
                                int width = (int)Math.Ceiling(220 * scale),
                                    height = (int)Math.Ceiling(30 * scale);
                                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                                    new PixelSize(width, height),
                                    new Vector(96 * scale, 96 * scale)
                                );
                                bitmap.Render(sample);
                                Raster raster = Raster.FromBitmapSource(bitmap);
                                int top = height,
                                    bottom = -1;
                                for (int y = 2; y < height - 2; y++)
                                for (int x = (int)(12 * scale); x < width - (int)(12 * scale); x++)
                                {
                                    int p = (y * width + x) * 4;
                                    if (raster.Data[p] > 185 && raster.Data[p + 1] > 185 && raster.Data[p + 2] > 185)
                                    {
                                        top = Math.Min(top, y);
                                        bottom = Math.Max(bottom, y);
                                    }
                                }
                                double upper = top / scale,
                                    lower = (height - 1 - bottom) / scale;
                                string file =
                                    $"feedback-baseline-{(family == FontCatalog.DefaultName ? 0 : 1)}-{kind}-{(int)(scale * 100)}.png";
                                bitmap.Save(Path.Combine(root, file), PngBitmapEncoderOptions.Default);
                                feedbackLayouts.Add(
                                    new
                                    {
                                        family,
                                        kind,
                                        scale,
                                        file,
                                        glyphTop = upper,
                                        glyphBottom = lower,
                                        opticalOffset = (upper - lower) / 2,
                                        scope = "실제 template의 밝은 glyph 픽셀; 물리모니터 미검증",
                                    }
                                );
                                if (bottom < top || Math.Abs(upper - lower) > 4.1 || top <= 1 || bottom >= height - 2)
                                    throw new Exception(
                                        "F02 CJK 실제 glyph 중심/잘림 실패: "
                                            + family
                                            + " / "
                                            + kind
                                            + " / "
                                            + scale
                                            + " / top "
                                            + upper
                                            + " bottom "
                                            + lower
                                    );
                            }
                        }
                        finally
                        {
                            host.Close();
                        }
                    }
                }
            });
            Check("F02/F04/F05/F06/F11/F12 900/1280 CJK·125~200% 자체렌더·배치", () =>
            {
                string[] families = { FontCatalog.DefaultName, validationSystemFont };
                foreach (string family in families)
                {
                    if (!FontCatalog.IsAvailable(family))
                    {
                        feedbackLayouts.Add(
                            new
                            {
                                family,
                                status = "notRun",
                                reason = "요청한 글꼴이 이 검증 환경에 설치되지 않아 대체 글꼴 통과로 옮기지 않음",
                            }
                        );
                        continue;
                    }
                    EditorWindow w = new EditorWindow(
                        Path.Combine(root, "feedback-layout-" + Array.IndexOf(families, family)),
                        false
                    );
                    try
                    {
                        w.ApplyDefaultFont(family);
                        w.FixtureSmoke();
                        w.Active.Document.Page.Selected = w.Active.Document.Page.Elements.Last().Id;
                        w.Canvas.Tool = "text";
                        w.Changed();
                        w.Show();
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        foreach (int width in new[] { 900, 1280 })
                        foreach (double scale in width == 900 ? new[] { 1.0, 1.25, 1.5, 2.0 } : new[] { 1.0, 2.0 })
                        {
                            w.Width = width;
                            w.Height = 800;
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                            Control content = (Control)w.Content;
                            content.Measure(new Size(width, 800));
                            content.Arrange(new Rect(0, 0, width, 800));
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                            Click(w, "footer-zoom-fit");
                            if (w.Canvas.Zoom < .3)
                                throw new Exception("F02 자체 작업장면이 축소돼 검수 불가능함: " + w.Canvas.Zoom);
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                            var controls = w.GetVisualDescendants()
                                .OfType<Control>()
                                .Where(x => x.IsEffectivelyVisible)
                                .ToArray();
                            Button select = controls
                                .OfType<Button>()
                                .Single(x => Avalonia.Automation.AutomationProperties.GetName(x) == "픽셀 선택");
                            if (
                                Math.Abs(select.Bounds.Width - select.Bounds.Height) > .1
                                || select.CornerRadius.TopLeft <= 0
                                || select.HorizontalContentAlignment != Avalonia.Layout.HorizontalAlignment.Center
                                || select.VerticalContentAlignment != Avalonia.Layout.VerticalAlignment.Center
                            )
                                throw new Exception("F05 정사각형/라운드/중앙 실패");
                            ListBox list = controls.OfType<ListBox>().Single();
                            ListBoxItem[] rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
                            if (
                                rows.Length < 2
                                || rows.Any(x =>
                                    Math.Abs(x.Bounds.Height - rows[0].Bounds.Height) > .1
                                    || x.Padding != rows[0].Padding
                                )
                            )
                                throw new Exception("F11 바탕/요소 행 높이·패딩 불일치");
                            ListBoxItem selected = rows.FirstOrDefault(x => x.IsSelected);
                            if (selected == null)
                                throw new Exception("F12 선택 요소 행 누락");
                            ContentPresenter presenter = selected
                                .GetVisualDescendants()
                                .OfType<ContentPresenter>()
                                .FirstOrDefault(x => x.Name == "PART_ContentPresenter");
                            if (
                                presenter?.Background is not LinearGradientBrush selection
                                || selection.GradientStops.Last().Color.A != 0
                            )
                                throw new Exception("F12 Fluent 불투명 선택색이 부분gradient를 덮음");
                            Button zoom = controls
                                .OfType<Button>()
                                .Single(x => Avalonia.Automation.AutomationProperties.GetName(x) == "캔버스 맞춤");
                            Point? zoomPosition = zoom.TranslatePoint(new Point(0, 0), content);
                            if (!zoomPosition.HasValue || zoomPosition.Value.Y + zoom.Bounds.Height > 800 - 3)
                                throw new Exception("F06 하단 여백 없음");
                            Button size = controls
                                .OfType<Button>()
                                .Single(x =>
                                    Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "canvas-size-button"
                                );
                            Point? sizePosition = size.TranslatePoint(new Point(0, 0), content);
                            if (
                                !sizePosition.HasValue
                                || sizePosition.Value.Y < 650
                                || !w
                                    .Canvas.ContextMenu.Items.OfType<MenuItem>()
                                    .Any(x => Equals(x.Header, "캔버스 크기…"))
                            )
                                throw new Exception("F08 하단 크기명령/캔버스 문맥메뉴 누락");
                            string file =
                                $"feedback-layout-{Array.IndexOf(families, family)}-{width}-{(int)(scale * 100)}.png";
                            using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                                new PixelSize((int)(width * scale), (int)(800 * scale)),
                                new Vector(96 * scale, 96 * scale)
                            );
                            bitmap.Render(content);
                            bitmap.Save(Path.Combine(root, file), PngBitmapEncoderOptions.Default);
                            feedbackLayouts.Add(
                                new
                                {
                                    family,
                                    width,
                                    renderScale = scale,
                                    file,
                                    status = "rendered",
                                    scope = "CJK 실제 글꼴과 Skia 출력배율; 실제 OS DPI/물리 모니터 검증 아님",
                                    text = controls
                                        .OfType<TextBlock>()
                                        .Where(x => !String.IsNullOrWhiteSpace(x.Text))
                                        .Select(x => new
                                        {
                                            x.Text,
                                            font = x.FontFamily.Name,
                                            x.FontSize,
                                            width = x.Bounds.Width,
                                            height = x.Bounds.Height,
                                            shift = x.RenderTransform?.Value.M32 ?? 0,
                                        })
                                        .ToArray(),
                                }
                            );
                        }
                    }
                    finally
                    {
                        Dispose(w);
                        FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                    }
                }
            });
            Check("F03 영역드래그/전체화면/창 라벨·기존키매핑·세 독립옵션", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-capture-settings"), false);
                try
                {
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    CaptureSettings current = (CaptureSettings)
                        typeof(EditorWindow).GetField("captureSettings", flags).GetValue(w);
                    current.RegionHotkey = new CaptureHotkey(3, 0x41);
                    current.ScreenHotkey = new CaptureHotkey(3, 0x42);
                    current.WindowHotkey = new CaptureHotkey(3, 0x43);
                    StackPanel panel = new StackPanel();
                    typeof(EditorWindow).GetMethod("BuildPlatformSettings", flags).Invoke(w, new object[] { panel });
                    var controls = panel.GetLogicalDescendants().OfType<Control>().ToArray();
                    string[] names = { "영역 선택 (드래그) 단축키", "전체 화면 단축키", "창 선택 단축키" };
                    string[] values =
                    {
                        current.RegionHotkey.ToString(),
                        current.ScreenHotkey.ToString(),
                        current.WindowHotkey.ToString(),
                    };
                    for (int i = 0; i < names.Length; i++)
                    {
                        TextBox input = controls
                            .OfType<TextBox>()
                            .Single(x => Avalonia.Automation.AutomationProperties.GetName(x) == names[i]);
                        if (
                            input.Text != values[i]
                            || input.MinHeight < 36
                            || input.VerticalContentAlignment != Avalonia.Layout.VerticalAlignment.Center
                        )
                            throw new Exception("F03 라벨/기존키/행정렬 실패: " + names[i]);
                    }
                    CheckBox[] options = controls.OfType<CheckBox>().ToArray();
                    if (
                        options.Length != 3
                        || !options.Any(x => Equals(x.Content, "자동 복사"))
                        || !options.Any(x => Equals(x.Content, "PNG 자동 저장"))
                        || !options.Any(x => Equals(x.Content, "편집 창 활성화"))
                    )
                        throw new Exception("F03 독립 옵션 누락");
                    foreach (CheckBox option in options)
                    {
                        bool?[] initial = options.Select(x => x.IsChecked).ToArray();
                        option.IsChecked = option.IsChecked != true;
                        for (int i = 0; i < options.Length; i++)
                            if (options[i] != option && options[i].IsChecked != initial[i])
                                throw new Exception("F03 체크박스 독립성 실패");
                        option.IsChecked = initial[Array.IndexOf(options, option)];
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F13 승인 부분 그라데이션 수치·진행72% 이후 중립 픽셀", () =>
            {
                Skin.SetLight(false);
                LinearGradientBrush brush = (LinearGradientBrush)Skin.Surface(false);
                double[] offsets = { 0, .264, .72, 1 };
                Color[] colors =
                {
                    Color.FromRgb(77, 67, 74),
                    Color.FromRgb(59, 58, 62),
                    Color.FromRgb(48, 52, 55),
                    Color.FromRgb(48, 52, 55),
                };
                if (
                    brush.StartPoint.Point != new Point(0, 1)
                    || brush.EndPoint.Point != new Point(1, 0)
                    || brush.GradientStops.Count != 4
                )
                    throw new Exception("F13 방향/stop 개수 오류");
                for (int i = 0; i < 4; i++)
                    if (
                        Math.Abs(brush.GradientStops[i].Offset - offsets[i]) > 1e-9
                        || brush.GradientStops[i].Color != colors[i]
                    )
                        throw new Exception("F13 승인 stop 불일치: " + i);
                Border surface = new Border
                {
                    Background = brush,
                    Width = 200,
                    Height = 100,
                };
                surface.Measure(new Size(200, 100));
                surface.Arrange(new Rect(0, 0, 200, 100));
                using RenderTargetBitmap bitmap = new RenderTargetBitmap(new PixelSize(200, 100), new Vector(96, 96));
                bitmap.Render(surface);
                bitmap.Save(Path.Combine(root, "feedback-gradient.png"), PngBitmapEncoderOptions.Default);
                Raster pixels = Raster.FromBitmapSource(bitmap);
                // 상대 대각선의 진행 거리를 검사한다. 오른쪽 위의 면적 28%를 뜻하지 않는다.
                foreach (Point point in new[] { new Point(180, 10), new Point(190, 20), new Point(160, 5) })
                {
                    int at = ((int)point.Y * 200 + (int)point.X) * 4;
                    if (
                        Math.Abs(pixels.Data[at] - 48) > 1
                        || Math.Abs(pixels.Data[at + 1] - 52) > 1
                        || Math.Abs(pixels.Data[at + 2] - 55) > 1
                    )
                        throw new Exception("F13 진행72% 이후 색 번짐: " + point);
                }
                int rose = (90 * 200 + 10) * 4;
                if (pixels.Data[rose] <= pixels.Data[rose + 2] || pixels.Data[rose] <= 48)
                    throw new Exception("F13 왼쪽 아래 로즈 누락");
                LinearGradientBrush physical = (LinearGradientBrush)Skin.Surface45(new Size(400, 100), false);
                Vector axis = physical.EndPoint.Point - physical.StartPoint.Point;
                if (
                    physical.StartPoint.Unit != RelativeUnit.Absolute
                    || axis.X <= 0
                    || axis.Y >= 0
                    || Math.Abs(axis.X + axis.Y) > .001
                )
                    throw new Exception("F13 비정사각 실제45도 축 실패");
                Border card = Skin.CardPanel(new Border());
                card.Width = 400;
                card.Height = 100;
                card.Margin = new Thickness(0);
                Window host = new Window
                {
                    Content = card,
                    Width = 400,
                    Height = 100,
                };
                try
                {
                    host.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Grid layers = (Grid)card.Child;
                    if (
                        card.Background is not ISolidColorBrush basic
                        || basic.Color != Color.FromRgb(48, 52, 55)
                        || layers.Children.Count != 4
                    )
                        throw new Exception("F13 Mac 불투명 바탕/표면·내용·강조선 레이어 실패");
                    Border highlight = (Border)layers.Children[0],
                        wash = (Border)layers.Children[1],
                        content = (Border)layers.Children[2],
                        accentLine = (Border)layers.Children[3];
                    if (
                        Math.Abs(accentLine.Bounds.Width - 68) > .1
                        || Math.Abs(accentLine.Bounds.Height - 2) > .1
                        || accentLine.Background != Skin.Accent
                        || accentLine.OpacityMask == null
                        || accentLine.IsHitTestVisible
                    )
                        throw new Exception("카드 상단 강조선68x2/테마/마스크/입력통과 실패");
                    LinearGradientBrush actual = (LinearGradientBrush)wash.Background;
                    Vector actualAxis = actual.EndPoint.Point - actual.StartPoint.Point;
                    if (
                        actual.StartPoint.Unit != RelativeUnit.Absolute
                        || Math.Abs(actualAxis.X + actualAxis.Y) > .001
                        || actualAxis.X <= 0
                    )
                        throw new Exception("F13 실제 CardPanel 로즈층에45도 미적용");
                    for (int i = 0; i < 4; i++)
                    {
                        Color stop = actual.GradientStops[i].Color;
                        byte[] alphas = { 38, 15, 0, 0 };
                        if (
                            Math.Abs(actual.GradientStops[i].Offset - offsets[i]) > 1e-9
                            || stop.R != 246
                            || stop.G != 153
                            || stop.B != 183
                            || stop.A != alphas[i]
                        )
                            throw new Exception("F13 실제card 로즈 RGB/alpha/stop 불일치: " + i);
                    }
                    if (
                        highlight.Background is not LinearGradientBrush sheen
                        || sheen.GradientStops[0].Color.A != 9
                        || sheen.GradientStops.Last().Color.A != 0
                        || card.BorderThickness.Left != 1
                        || content.Padding.Left != 12
                        || highlight.Bounds.Width < card.Bounds.Width - 2.1
                        || highlight.Bounds.Height < card.Bounds.Height - 2.1
                        || wash.Bounds.Size != highlight.Bounds.Size
                    )
                        throw new Exception("F13 전체표면 하이라이트/로즈/테두리/내용패딩 실패");
                    using RenderTargetBitmap renderedCard = new RenderTargetBitmap(
                        new PixelSize(400, 100),
                        new Vector(96, 96)
                    );
                    renderedCard.Render(card);
                    renderedCard.Save(Path.Combine(root, "feedback-card-45.png"), PngBitmapEncoderOptions.Default);
                    Raster actualPixels = Raster.FromBitmapSource(renderedCard);
                    foreach (int x in new[] { 360, 380 })
                    {
                        int p = (80 * 400 + x) * 4;
                        if (
                            Math.Abs(actualPixels.Data[p] - 48) > 1
                            || Math.Abs(actualPixels.Data[p + 1] - 52) > 1
                            || Math.Abs(actualPixels.Data[p + 2] - 55) > 1
                        )
                            throw new Exception("F13 실제card 진행72% 뒤 중립 픽셀 실패");
                    }
                }
                finally
                {
                    host.Close();
                }
            });
            Check("F16 같은 선택 도구 cut-move·흰 원위치·원크기·취소·Redo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-select"), false);
                try
                {
                    w.PasteRaster(new Raster(160, 140), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        p.Base.Fill(new Box(20, 20, 5, 4));
                        for (int y = 20; y < 24; y++)
                        for (int x = 20; x < 25; x++)
                        {
                            int n = (y * p.W + x) * 4;
                            p.Base.Data[n] = 22;
                            p.Base.Data[n + 1] = 41;
                            p.Base.Data[n + 2] = 72;
                        }
                        p.Selection = new Box(20, 20, 5, 4);
                        p.Selection.Extra["future"] = "pixel-selection";
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture("select", new Point(22, 22), new Point(52, 62), KeyModifiers.None);
                    if (
                        doc.Page.Selection == null
                        || doc.Page.Selection.W != 5
                        || doc.Page.Selection.H != 4
                        || doc.Page.Selection.X != 50
                        || doc.Page.Selection.Y != 60
                        || doc.UndoCount != undo + 1
                        || !doc.Page.Base.Crop(new Box(50, 60, 5, 4)).Same(before.Base.Crop(new Box(20, 20, 5, 4)))
                        || !Json.Equal(doc.Page.Selection.Extra, before.Selection.Extra)
                    )
                        throw new Exception("F16 같은 도구 cut-move 실패");
                    if (doc.Page.Base.Crop(new Box(20, 20, 5, 4)).Data.Any(b => b != 255))
                        throw new Exception("F16 원래 자리가 흰색이 아님");
                    Page moved = doc.Page.Clone();
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F16 Undo 복원 실패");
                    doc.Redo();
                    if (!doc.Page.Same(moved))
                        throw new Exception("F16 Redo 실패");
                    doc.Undo();
                    IEnumerable<Point> Cancelled()
                    {
                        yield return new Point(22, 22);
                        yield return new Point(42, 42);
                        w.Canvas.Cancel();
                        yield return new Point(52, 62);
                    }
                    w.Canvas.FixtureGesture("select", Cancelled(), KeyModifiers.None);
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || Document.ExternalRetainedBytes != 0)
                        throw new Exception("F16 취소/예약 해제 실패");
                    w.Canvas.FixtureGesture("select", new Point(90, 90), new Point(110, 105), KeyModifiers.None);
                    if (
                        !doc.Page.Selection.Same(new Box(90, 90, 20, 15))
                        || !doc.Page.SameContent(before)
                        || doc.UndoCount != undo
                    )
                        throw new Exception("F16 바깥 새 선택/Undo0 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F16 겹친 반투명 픽셀 이동 미리보기/확정/PNG·독립요소 불변", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-alpha-pixels"), false);
                try
                {
                    w.PasteRaster(new Raster(140, 120), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        for (int y = 30; y < 34; y++)
                        for (int x = 30; x < 35; x++)
                        {
                            int at = (y * p.W + x) * 4;
                            p.Base.Data[at] = 64;
                            p.Base.Data[at + 1] = 20;
                            p.Base.Data[at + 2] = 8;
                            p.Base.Data[at + 3] = 128;
                        }
                        p.Selection = new Box(30, 30, 5, 4);
                        p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(80, 80, 20, 20) });
                    });
                    Page before = doc.Page.Clone();
                    Raster preview = null;
                    int undo = doc.UndoCount;
                    IEnumerable<Point> Path()
                    {
                        yield return new Point(32, 32);
                        yield return new Point(34, 33);
                        preview = doc.Page.Render();
                        yield return new Point(34, 33);
                    }
                    w.Canvas.FixtureGesture("select", Path(), KeyModifiers.None);
                    Raster result = doc.Page.Render();
                    if (
                        preview == null
                        || !preview.Same(result)
                        || !doc.Page.Elements[0].Same(before.Elements[0])
                        || doc.UndoCount != undo + 1
                        || !doc.Page.Base.Crop(new Box(32, 31, 5, 4)).Same(before.Base.Crop(new Box(30, 30, 5, 4)))
                    )
                        throw new Exception("F16 반투명/겹침 preview-confirm/바이트/타요소 실패");
                    string path = System.IO.Path.Combine(root, "feedback-alpha-cut.png");
                    PageStore.SaveImage(doc.Page, path, "PNG");
                    if (!PageStore.LoadImage(path).Same(result))
                        throw new Exception("F16 반투명 합성 PNG 불일치");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F16 반투명 Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F17 가로·세로 독립확장·기존 좌표·예산거절 원자성", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-paste"), false);
                try
                {
                    foreach (
                        PixelSize size in new[]
                        {
                            new PixelSize(820, 20),
                            new PixelSize(20, 620),
                            new PixelSize(820, 620),
                        }
                    )
                    {
                        w.PasteRaster(new Raster(600, 400), true);
                        Document doc = w.Active.Document;
                        doc.Change(p =>
                        {
                            p.Base.Data[(57 * p.W + 43) * 4] = 18;
                            p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(40, 50, 25, 35) });
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        Raster input = new Raster(size.Width, size.Height);
                        input.Data[0] = 71;
                        input.Extra["future"] = "original-image";
                        w.PasteRaster(input, false);
                        Page after = doc.Page;
                        Element image = after.Elements.Last();
                        if (
                            after.W != Math.Max(600, size.Width)
                            || after.H != Math.Max(400, size.Height)
                            || image.Box.W != size.Width
                            || image.Box.H != size.Height
                            || !image.Raster.Same(input)
                            || !after.Elements[0].Same(before.Elements[0])
                            || after.Base.Data[(57 * after.W + 43) * 4] != 18
                            || doc.UndoCount != undo + 1
                        )
                            throw new Exception("F17 각축max/1:1/기존좌표 실패: " + size);
                        Page inserted = after.Clone();
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("F17 Undo 실패");
                        doc.Redo();
                        if (!doc.Page.Same(inserted))
                            throw new Exception("F17 Redo 실패");
                    }
                    Document target = w.Active.Document;
                    Page unchanged = target.Page.Clone();
                    int oldUndo = target.UndoCount,
                        oldRedo = target.RedoCount;
                    long held = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 1024);
                    bool rejected = false;
                    try
                    {
                        w.PasteRaster(new Raster(3, 2), false);
                    }
                    catch (InvalidDataException)
                    {
                        rejected = true;
                    }
                    finally
                    {
                        w.ReleaseBytes(held);
                    }
                    if (
                        !rejected
                        || !target.Page.Same(unchanged)
                        || target.UndoCount != oldUndo
                        || target.RedoCount != oldRedo
                    )
                        throw new Exception("F17 예산 거절이 원자적이지 않음");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F09 선·화살표 양끝 교차/수평/수직·한Undo·저장 왕복", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-lines"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    foreach (string kind in new[] { "line", "arrow" })
                    foreach (
                        (Point a, Point b) pair in new[]
                        {
                            (new Point(40, 40), new Point(150, 110)),
                            (new Point(150, 40), new Point(40, 110)),
                            (new Point(150, 70), new Point(40, 70)),
                            (new Point(80, 140), new Point(80, 40)),
                        }
                    )
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element line = new Element { Kind = kind, LineWidth = 4 };
                            line.SetLineEndpoints(pair.a, pair.b);
                            line.Extra["future"] = "endpoint-contract";
                            p.Elements.Add(line);
                            p.Selected = line.Id;
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        foreach (int end in new[] { 0, 1 })
                        {
                            Point[] endpoints = doc.Page.Elements[0].LineEndpoints();
                            Point destination =
                                end == 0
                                    ? new Point(endpoints[1].X + 20, endpoints[1].Y + 15)
                                    : new Point(endpoints[0].X - 20, endpoints[0].Y + 25);
                            w.Canvas.FixtureGesture("move", endpoints[end], destination, KeyModifiers.Control);
                            Point[] result = doc.Page.Elements[0].LineEndpoints();
                            if (
                                result[end] != destination
                                || result[1 - end] != endpoints[1 - end]
                                || doc.UndoCount != undo + 1
                                || !Json.Equal(doc.Page.Elements[0].Extra, before.Elements[0].Extra)
                            )
                                throw new Exception(
                                    "F09  끝점/반대끝/한Undo 실패: " + kind + " / " + end + " / " + pair
                                );
                            string path = Path.Combine(root, "feedback-line.pickcanvas");
                            PageStore.SaveProject(doc.Page, path);
                            if (!PageStore.Load(path).Same(doc.Page))
                                throw new Exception("F09 방향 저장 왕복 실패");
                            Page edited = doc.Page.Clone();
                            doc.Undo();
                            if (!doc.Page.Same(before))
                                throw new Exception("F09 Undo 실패");
                            doc.Redo();
                            if (!doc.Page.Same(edited))
                                throw new Exception("F09 Redo 실패");
                            doc.Undo();
                        }
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F09 legacy nullable 방향 끝점 원점복귀/취소 무이력", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-line-noop"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element line = new Element
                        {
                            Kind = "line",
                            Box = new Box(40, 40, 100, 60),
                            Backwards = null,
                        };
                        p.Elements.Add(line);
                        p.Selected = line.Id;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture(
                        "move",
                        new[] { new Point(40, 40), new Point(160, 120), new Point(40, 40) },
                        KeyModifiers.Control
                    );
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("F09 legacy 끝점 원점복귀가 방향/Undo를 변경함");
                    IEnumerable<Point> Cancelled()
                    {
                        yield return new Point(40, 40);
                        yield return new Point(60, 80);
                        w.Canvas.Cancel();
                        yield return new Point(70, 90);
                    }
                    w.Canvas.FixtureGesture("move", Cancelled(), KeyModifiers.Control);
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || Document.ExternalRetainedBytes != 0)
                        throw new Exception("F09 끝점 취소/예약해제 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("U10 선택 목록 복사·투명 preview·보이는 중앙·독립 편집·한Undo/Redo·새탭초기화", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "u10-editable-visible"), false);
                try
                {
                    w.Width = 900;
                    w.Height = 650;
                    w.PasteRaster(new Raster(1600, 1200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Raster rgba = new Raster(12, 10);
                        for (int i = 0; i < rgba.Data.Length; i += 4)
                        {
                            rgba.Data[i] = 128;
                            rgba.Data[i + 1] = 0;
                            rgba.Data[i + 2] = 0;
                            rgba.Data[i + 3] = 128;
                        }
                        Element e = new Element
                        {
                            Kind = "image",
                            Raster = rgba,
                            Box = new Box(100, 80, 120, 100),
                            Clip = new Box(110, 90, 100, 80),
                            Text = "편집 snapshot",
                            TextBold = true,
                            TextItalic = null,
                            TextUnderline = false,
                            TextStrike = null,
                            FontSize = 29,
                            LineWidth = null,
                            Backwards = null,
                            TextBackground = new Ink(.2, .3, .4),
                        };
                        e.Extra["future"] = new Dictionary<string, object> { { "nested", "보존" } };
                        e.Box.Extra["box"] = 17;
                        e.Clip.Extra["clip"] = 19;
                        e.Raster.Extra["raster"] = "원본";
                        e.Erasures.Add(
                            new Erasure
                            {
                                AX = .5,
                                AY = .5,
                                BX = .5,
                                BY = .5,
                                RX = .08,
                                RY = .08,
                            }
                        );
                        e.Paints.Add(
                            PaintStroke.Create(
                                new[] { new Point(112, 94), new Point(130, 95) },
                                new Ink(0, 1, 0),
                                3,
                                false,
                                e.Box,
                                1
                            )
                        );
                        p.Elements.Add(e);
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(600, 500, 80, 60),
                                Ink = new Ink(0, 0, 1),
                            }
                        );
                    });
                    w.Changed();
                    w.Show();
                    Pump();
                    Invoke(w, "SetZoom", 1.0);
                    Pump();
                    ScrollViewer scroll = Read<ScrollViewer>(w, "scroll");
                    scroll.Offset = new Vector(430, 270);
                    Pump();
                    ListBox list = Read<ListBox>(w, "elements");
                    list.SelectedItem = list
                        .ItemsSource.Cast<ListBoxItem>()
                        .Single(x => x.Tag is Element e && e.Id == doc.Page.Elements[0].Id);
                    Pump();
                    Element copied = doc.Page.Elements[0].Clone();
                    Page beforeCopy = doc.Page.Clone();
                    int copyUndo = doc.UndoCount;
                    Raster preview = null;
                    Guid? token = null;
                    w.CopyToClipboardAsync(
                            (image, id, published) =>
                            {
                                preview = image;
                                token = id;
                                published();
                                return Task.CompletedTask;
                            }
                        )
                        .GetAwaiter()
                        .GetResult();
                    Box copyBounds = Document.CopyBounds(copied);
                    if (
                        !doc.Page.Same(beforeCopy)
                        || doc.UndoCount != copyUndo
                        || preview.W != copyBounds.W
                        || preview.H != copyBounds.H
                        || !Enumerable.Range(0, preview.W * preview.H).Any(i => preview.Data[i * 4 + 3] < 255)
                    )
                        throw new Exception("선택요소 복사가 모델변경/전체캔버스/흰합성이 됨");
                    ScrollContentPresenter viewport = scroll
                        .GetVisualDescendants()
                        .OfType<ScrollContentPresenter>()
                        .First();
                    Point origin = w.Canvas.TranslatePoint(new Point(CanvasView.Padding, CanvasView.Padding), viewport)
                        ?? throw new Exception("viewport 좌표 없음");
                    Point expected = new Point(
                        (viewport.Bounds.Width / 2 - origin.X) / w.Canvas.Zoom,
                        (viewport.Bounds.Height / 2 - origin.Y) / w.Canvas.Zoom
                    );
                    if (Math.Abs(expected.X - doc.Page.W / 2.0) < 1 && Math.Abs(expected.Y - doc.Page.H / 2.0) < 1)
                        throw new Exception("fixture가 실제 스크롤된 중앙을 만들지 못함");
                    doc.Change(p => p.Elements[0].Ink.R = .7);
                    Page beforePaste = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    IntegrationValidation.ClipboardFixture transfer = new IntegrationValidation.ClipboardFixture
                    {
                        Token = token,
                        ForbidBitmap = true,
                    };
                    if (
                        !w.PasteFromClipboardAsync(false, () => Task.FromResult<IAsyncDataTransfer>(transfer))
                            .GetAwaiter()
                            .GetResult()
                    )
                        throw new Exception("선택요소 붙여넣기 거절");
                    Element pasted = doc.Page.Elements.Last();
                    Box actual = Document.CopyBounds(pasted);
                    if (
                        transfer.BitmapReads != 0
                        || doc.UndoCount != undo + 1
                        || doc.Page.Selected != pasted.Id
                        || pasted.Id == copied.Id
                        || Math.Abs(actual.Rect.Center.X - expected.X) > .6
                        || Math.Abs(actual.Rect.Center.Y - expected.Y) > .6
                    )
                        throw new Exception("토큰우선/새UUID/visible중앙/한Undo 실패");
                    Element restored = pasted.Clone();
                    restored.Id = copied.Id;
                    int dx = copied.Box.X - restored.Box.X,
                        dy = copied.Box.Y - restored.Box.Y;
                    restored.Box.X += dx;
                    restored.Box.Y += dy;
                    restored.Clip.X += dx;
                    restored.Clip.Y += dy;
                    if (
                        !restored.Same(copied)
                        || ReferenceEquals(pasted.Raster, doc.Page.Elements[0].Raster)
                        || ReferenceEquals(pasted.Erasures[0], doc.Page.Elements[0].Erasures[0])
                        || ReferenceEquals(pasted.Paints[0].Points[0], doc.Page.Elements[0].Paints[0].Points[0])
                    )
                        throw new Exception("snapshot의 스타일/nullable/clip/원본raster/정규화마스크 깊은복제 손실");
                    Page after = doc.Page.Clone();
                    doc.Undo();
                    if (!doc.Page.Same(beforePaste))
                        throw new Exception("붙여넣기 Undo 원본 복원 실패");
                    doc.Redo();
                    if (!doc.Page.Same(after))
                        throw new Exception("붙여넣기 Redo 실패");
                    IntegrationValidation.ClipboardFixture next = new IntegrationValidation.ClipboardFixture
                    {
                        Token = token,
                        ForbidBitmap = true,
                    };
                    w.PasteFromClipboardAsync(true, () => Task.FromResult<IAsyncDataTransfer>(next))
                        .GetAwaiter()
                        .GetResult();
                    Document tab = w.Active.Document;
                    if (
                        tab == doc
                        || tab.UndoCount != 0
                        || !tab.RequiresInitialSave
                        || tab.Page.Elements.Count != 1
                        || tab.Page.Elements[0].Kind != "image"
                        || tab.Page.Elements[0].Id == pasted.Id
                        || tab.Page.W != copyBounds.W
                        || tab.Page.H != copyBounds.H
                        || next.BitmapReads != 0
                        || !doc.Page.Same(after)
                    )
                        throw new Exception("새탭 editable 초기content/Undo0/미저장/원본탭 보존 실패");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("U10 async 대상고정·다른활성탭 불변·삭제탭 거절·private adapter 분리", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "u10-target-private"), false);
                try
                {
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "text",
                            Text = "내부 복사",
                            Box = new Box(20, 30, 80, 50),
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    w.Changed();
                    long baseline = Document.ExternalRetainedBytes;
                    w.CopyToClipboardAsync(w.PublishPrivateClipboardAsync).GetAwaiter().GetResult();
                    Guid token = w.EditableClipboardToken.Value;
                    if (
                        !w.PasteFromClipboardAsync(false, w.ReadPrivateClipboardAsync).GetAwaiter().GetResult()
                        || doc.Page.Elements.Last().Kind != "text"
                    )
                        throw new Exception("private adapter가 편집 요소를 bitmap으로 바꿈");
                    TaskCompletionSource<IAsyncDataTransfer> read = new TaskCompletionSource<IAsyncDataTransfer>();
                    Task<bool> paste = w.PasteFromClipboardAsync(false, () => read.Task);
                    Point center = w.VisibleCanvasCenter(doc);
                    int undo = doc.UndoCount;
                    TabEntry owner = w.Active;
                    w.PasteRaster(new Raster(80, 60), true);
                    TabEntry other = w.Active;
                    Page otherBefore = other.Document.Page.Clone();
                    int otherUndo = other.Document.UndoCount;
                    string tool = w.Canvas.Tool;
                    read.SetResult(new IntegrationValidation.ClipboardFixture { Token = token, ForbidBitmap = true });
                    Pump();
                    if (
                        !paste.GetAwaiter().GetResult()
                        || w.Active != other
                        || !other.Document.Page.Same(otherBefore)
                        || other.Document.UndoCount != otherUndo
                        || w.Canvas.Tool != tool
                        || doc.UndoCount != undo + 1
                        || Math.Abs(Document.CopyBounds(doc.Page.Elements.Last()).Rect.Center.X - center.X) > .6
                    )
                        throw new Exception("await 뒤 활성탭/도구/대상중앙/Undo 오염");
                    w.Activate(owner);
                    TaskCompletionSource<IAsyncDataTransfer> removedRead =
                        new TaskCompletionSource<IAsyncDataTransfer>();
                    Task<bool> removed = w.PasteFromClipboardAsync(false, () => removedRead.Task);
                    Page beforeRemove = doc.Page.Clone();
                    undo = doc.UndoCount;
                    w.Entries.Remove(owner);
                    w.Activate(other);
                    removedRead.SetResult(
                        new IntegrationValidation.ClipboardFixture { Token = token, ForbidBitmap = true }
                    );
                    Pump();
                    if (
                        removed.GetAwaiter().GetResult()
                        || !doc.Page.Same(beforeRemove)
                        || doc.UndoCount != undo
                        || w.Active != other
                    )
                        throw new Exception("닫힌 타겟 문서에 지연 붙여넣기 적용");
                    doc.Release();
                    w.DisposeClipboardState();
                    if (w.EditableClipboardToken != null || Document.ExternalRetainedBytes != baseline)
                        throw new Exception("private 보드/cache lease 해제 실패");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("스포이드 합성 픽셀·알파·경계·무이력과 이동 손 커서", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "eyedropper-hand"), false);
                try
                {
                    w.PasteRaster(new Raster(40, 30), true);
                    Document doc = w.Active.Document;
                    doc.Page.Base.Data[0] = 128;
                    doc.Page.Base.Data[1] = 0;
                    doc.Page.Base.Data[2] = 0;
                    doc.Page.Base.Data[3] = 128;
                    Raster overlay = new Raster(8, 8);
                    for (int i = 0; i < overlay.Data.Length; i += 4)
                    {
                        overlay.Data[i] = 128;
                        overlay.Data[i + 1] = 0;
                        overlay.Data[i + 2] = 0;
                        overlay.Data[i + 3] = 128;
                    }
                    Element image = new Element
                    {
                        Kind = "image",
                        Box = new Box(10, 10, 8, 8),
                        Raster = overlay,
                    };
                    doc.Change(p =>
                    {
                        p.Elements.Add(image);
                        p.Selected = image.Id;
                    });
                    doc.MarkSaved();
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount,
                        redo = doc.RedoCount;
                    Raster rendered = doc.Page.Render();
                    Invoke(w, "SelectTool", "eyedropper");
                    if (
                        !Read<Dictionary<string, Button>>(w, "tools").TryGetValue("eyedropper", out Button eyedropper)
                        || Avalonia.Automation.AutomationProperties.GetAutomationId(eyedropper) != "tool-eyedropper"
                    )
                        throw new Exception("스포이드 도구 버튼 누락");
                    if (
                        w.Canvas.ImagePoint(new Point(CanvasView.Padding + 3.9, CanvasView.Padding + 4.9))
                        != new Point(3, 4)
                    )
                        throw new Exception("스포이드 픽셀 좌표 반올림");
                    foreach (Point point in new[] { new Point(0, 0), new Point(13, 13), new Point(39, 29) })
                    {
                        w.Canvas.FixtureGesture("eyedropper", point, point, KeyModifiers.None);
                        int offset = ((int)point.Y * rendered.W + (int)point.X) * 4;
                        byte alpha = rendered.Data[offset + 3];
                        Ink ink = w.Canvas.Ink;
                        if (
                            Math.Abs(ink.A - alpha / 255.0) > .005
                            || Math.Abs(
                                ink.R - (alpha == 0 ? 0 : Math.Clamp(rendered.Data[offset] / (double)alpha, 0, 1))
                            ) > .01
                            || Math.Abs(
                                ink.G - (alpha == 0 ? 0 : Math.Clamp(rendered.Data[offset + 1] / (double)alpha, 0, 1))
                            ) > .01
                        )
                            throw new Exception("스포이드 합성/알파 불일치");
                    }
                    Ink picked = w.Canvas.Ink.Clone();
                    w.Canvas.FixtureGesture("eyedropper", new Point(40, 30), new Point(40, 30), KeyModifiers.None);
                    if (
                        !w.Canvas.Ink.Same(picked)
                        || !doc.Page.SameContent(before)
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                        || doc.Dirty
                        || w.Canvas.HasGesture
                    )
                        throw new Exception("스포이드가 캔버스/경계/이력을 변경함");
                    typeof(CanvasView)
                        .GetMethod(
                            "UpdateCursor",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                        )
                        .Invoke(w.Canvas, new object[] { new Point(25, 15) });
                    Invoke(w, "SelectTool", "move");
                    if (w.Canvas.CurrentCursorType != StandardCursorType.Hand || !w.Canvas.CurrentCursorUsesBitmap)
                        throw new Exception("이동 기본 손 커서 누락");
                    doc.Page.Selected = image.Id;
                    typeof(CanvasView)
                        .GetMethod(
                            "UpdateCursor",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                        )
                        .Invoke(w.Canvas, new object[] { new Point(14, 14) });
                    Cursor openHand = w.Canvas.Cursor;
                    w.Canvas.FixtureBegin("move", new Point(14, 14));
                    if (
                        w.Canvas.CurrentCursorType != StandardCursorType.Hand
                        || ReferenceEquals(openHand, w.Canvas.Cursor)
                    )
                        throw new Exception("이동 드래그 손 커서 누락");
                    w.Canvas.Cancel();
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("F15 production hover/drag 커서·모서리/끝점/이동·취소복원", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-cursor"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    var update = typeof(CanvasView).GetMethod(
                        "UpdateCursor",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    );
                    void Hover(Point point, StandardCursorType expected)
                    {
                        update.Invoke(w.Canvas, new object[] { point });
                        if (
                            (
                                expected == StandardCursorType.SizeAll
                                || expected == StandardCursorType.TopLeftCorner
                                || expected == StandardCursorType.TopRightCorner
                            ) && !w.Canvas.CurrentCursorUsesBitmap
                        )
                            throw new Exception("Mac native cross 매핑 방지를 위한 이동/대각선 그림 커서 누락");
                        if (w.Canvas.CurrentCursorType != expected)
                            throw new Exception(
                                "F15 실제 Cursor 생성 타입 불일치: "
                                    + point
                                    + " / "
                                    + w.Canvas.CurrentCursorType
                                    + " / "
                                    + expected
                            );
                    }
                    w.Canvas.Tool = "move";
                    Hover(new Point(0, 0), StandardCursorType.TopLeftCorner);
                    Hover(new Point(100, 0), StandardCursorType.SizeNorthSouth);
                    Hover(new Point(0, 100), StandardCursorType.SizeWestEast);
                    doc.Change(p =>
                    {
                        Element element = new Element { Kind = "rectangle", Box = new Box(40, 40, 80, 60) };
                        p.Elements.Add(element);
                        p.Selected = element.Id;
                    });
                    Hover(new Point(120, 70), StandardCursorType.SizeWestEast);
                    Hover(new Point(80, 70), StandardCursorType.Hand);
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element line = new Element { Kind = "arrow" };
                        line.SetLineEndpoints(new Point(40, 40), new Point(140, 100));
                        p.Elements.Add(line);
                        p.Selected = line.Id;
                    });
                    Hover(new Point(40, 40), StandardCursorType.TopLeftCorner);
                    bool during = false;
                    IEnumerable<Point> Cancelled()
                    {
                        yield return new Point(40, 40);
                        yield return new Point(60, 70);
                        during = w.Canvas.CurrentCursorType == StandardCursorType.TopLeftCorner;
                        w.Canvas.Cancel();
                        yield return new Point(65, 75);
                    }
                    w.Canvas.FixtureGesture("move", Cancelled(), KeyModifiers.Control);
                    if (!during || w.Canvas.CurrentCursorType != StandardCursorType.Hand || w.Canvas.HasGesture)
                        throw new Exception("F15 끝점 드래그/취소 후 커서 복원 실패");
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount,
                        redo = doc.RedoCount;
                    Hover(new Point(200, 160), StandardCursorType.Hand);
                    Cursor brush = null,
                        highlighter = null;
                    foreach (string tool in new[] { "brush", "highlighter", "eraser", "text", "select", "move" })
                    {
                        Invoke(w, "SelectTool", tool);
                        StandardCursorType expected =
                            tool == "move" ? StandardCursorType.Hand
                            : tool == "text" ? StandardCursorType.Ibeam
                            : StandardCursorType.Cross;
                        if (w.Canvas.CurrentCursorType != expected || w.Canvas.CurrentCursorRole != tool)
                            throw new Exception("F15 포인터 이동 없는 도구 전환 커서 잔류: " + tool);
                        if (tool == "brush")
                            brush = w.Canvas.Cursor;
                        if (tool == "highlighter")
                            highlighter = w.Canvas.Cursor;
                        if (
                            tool == "eraser"
                            && (
                                ReferenceEquals(brush, highlighter)
                                || ReferenceEquals(brush, w.Canvas.Cursor)
                                || ReferenceEquals(highlighter, w.Canvas.Cursor)
                            )
                        )
                            throw new Exception("F15 펜/형광펜/지우개 그림 미구분");
                    }
                    Hover(new Point(-20, 80), StandardCursorType.Arrow);
                    Invoke(w, "SelectTool", "brush");
                    if (w.Canvas.CurrentCursorRole != "outside")
                        throw new Exception("F15 여백이 그리기 커서를 표시함");
                    Invoke(w, "SelectTool", "move");
                    doc.EditingLocked = true;
                    w.Canvas.Refresh(false);
                    if (w.Canvas.CurrentCursorType != StandardCursorType.No)
                        throw new Exception("F15 잠긴 문서 커서가 편집 가능 표시");
                    doc.EditingLocked = false;
                    w.Canvas.Refresh(false);
                    if (doc.Page.Selected.HasValue)
                        throw new Exception("F15 그리기 도구 전환이 이전 선택을 남김");
                    before.Selected = null;
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || doc.RedoCount != redo)
                        throw new Exception("F15 hover/도구/잠금 갱신이 문서·이력을 변경함");
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element box = new Element { Kind = "rectangle", Box = new Box(40, 40, 80, 60) };
                        p.Elements.Add(box);
                        p.Selected = box.Id;
                    });
                    before = doc.Page.Clone();
                    undo = doc.UndoCount;
                    foreach (
                        (Point origin, StandardCursorType cursor) in new[]
                        {
                            (new Point(120, 70), StandardCursorType.SizeWestEast),
                            (new Point(120, 100), StandardCursorType.TopLeftCorner),
                        }
                    )
                    {
                        Hover(origin, cursor);
                        w.Canvas.FixtureBegin("move", origin);
                        w.Canvas.FixtureMove(new Point(170, 130));
                        if (w.Canvas.CurrentCursorType != cursor)
                            throw new Exception("F15 resize 중 hover 위치로 방향 변경");
                        w.Canvas.Cancel();
                        if (!doc.Page.Same(before) || doc.UndoCount != undo || w.Canvas.HasGesture)
                            throw new Exception("F15 resize 취소 상태/Undo 변경");
                    }
                    Hover(new Point(120, 70), StandardCursorType.SizeWestEast);
                    w.Canvas.Zoom = 2;
                    if (w.Canvas.CurrentCursorType != StandardCursorType.Hand)
                        throw new Exception("F15 zoom 후 이전 hit 위치 잔류");
                    Hover(new Point(120, 70), StandardCursorType.SizeWestEast);
                    w.Canvas.Zoom = 1;
                    doc.Change(p => p.Elements[0].Box = new Box(0, 40, 80, 60));
                    before = doc.Page.Clone();
                    undo = doc.UndoCount;
                    Hover(new Point(0, 70), StandardCursorType.SizeWestEast);
                    if (w.Canvas.CurrentCursorRole != "resize")
                        throw new Exception("F15 캔버스 경계보다 선택 손잡이 우선 실패");
                    w.Canvas.FixtureBegin("move", new Point(0, 70));
                    if (w.Canvas.CurrentCursorRole != "resize")
                        throw new Exception("F15 hover와 press 손잡이 불일치");
                    w.Canvas.Cancel();
                    w.Canvas.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.LeftAlt,
                            KeyModifiers = KeyModifiers.Alt,
                            Source = w.Canvas,
                        }
                    );
                    if (w.Canvas.CurrentCursorRole != "canvas")
                        throw new Exception("F15 이동 없는 Alt 캔버스 경계 전환 실패");
                    w.Canvas.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyUpEvent,
                            Key = Key.LeftAlt,
                            Source = w.Canvas,
                        }
                    );
                    if (w.Canvas.CurrentCursorRole != "resize")
                        throw new Exception("F15 Alt 해제 후 선택 손잡이 복원 실패");
                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("F15 경계 커서 갱신이 문서를 변경함");
                    w.Show();
                    Pump();
                    w.EditText(null, new Point(130, 120));
                    Pump();
                    TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.ApplyTemplate();
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    presenter.PreeditText = "한";
                    Hover(new Point(80, 70), StandardCursorType.No);
                    presenter.PreeditText = "";
                    Invoke(w, "CancelText");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("F10 사각형·타원·텍스트 크기핸들·clip/확장필드·취소", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-shapes"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    foreach (string kind in new[] { "rectangle", "ellipse", "text" })
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element el = new Element
                            {
                                Kind = kind,
                                Box = new Box(40, 40, 80, 60),
                                Clip = new Box(50, 50, 40, 30),
                                Text = "한글 ABC",
                            };
                            el.Box.Extra["future"] = "box";
                            el.Clip.Extra["future"] = "clip";
                            p.Elements.Add(el);
                            p.Selected = el.Id;
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        w.Canvas.FixtureGesture(
                            "move",
                            new Point(120, 100),
                            new Point(140, 115),
                            KeyModifiers.Control | KeyModifiers.Shift
                        );
                        Element result = doc.Page.Elements[0];
                        if (
                            result.Box.W != 100
                            || result.Box.H != 75
                            || !result.Clip.Same(
                                CanvasView.ScaledClip(before.Elements[0].Box, before.Elements[0].Clip, result.Box)
                            )
                            || !Json.Equal(result.Box.Extra, before.Elements[0].Box.Extra)
                            || doc.UndoCount != undo + 1
                        )
                            throw new Exception("F10 도형 크기/clip/한Undo 실패: " + kind);
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("F10 Undo 실패: " + kind);
                        IEnumerable<Point> Cancelled()
                        {
                            yield return new Point(120, 100);
                            yield return new Point(140, 115);
                            w.Canvas.Cancel();
                            yield return new Point(150, 125);
                        }
                        w.Canvas.FixtureGesture("move", Cancelled(), KeyModifiers.Control | KeyModifiers.Shift);
                        if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("F10 취소 실패: " + kind);
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F09/F10 캔버스 경계와 겹친 요소핸들 우선·선 bbox 빈곳 선택 거절", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-edge-priority"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element element = new Element { Kind = "rectangle", Box = new Box(0, 40, 80, 60) };
                        p.Elements.Add(element);
                        p.Selected = element.Id;
                    });
                    Page before = doc.Page.Clone();
                    w.Canvas.FixtureGesture(
                        "move",
                        new Point(0, 70),
                        new Point(10, 70),
                        KeyModifiers.Control | KeyModifiers.Shift
                    );
                    if (
                        doc.Page.W != 240
                        || doc.Page.H != 200
                        || !doc.Page.Elements[0].Box.Same(new Box(10, 40, 70, 60))
                    )
                        throw new Exception("F10 요소핸들 대신 캔버스가 크기 변경됨");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F10 경계 핸들 Undo 실패");
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element line = new Element { Kind = "arrow", LineWidth = 3 };
                        line.SetLineEndpoints(new Point(0, 80), new Point(100, 140));
                        p.Elements.Add(line);
                        p.Selected = line.Id;
                    });
                    before = doc.Page.Clone();
                    w.Canvas.FixtureGesture("move", new Point(0, 80), new Point(15, 90), KeyModifiers.Control);
                    if (
                        doc.Page.W != 240
                        || doc.Page.H != 200
                        || doc.Page.Elements[0].LineEndpoints()[0] != new Point(15, 90)
                    )
                        throw new Exception("F09 끝점 대신 캔버스가 크기 변경됨");
                    doc.Undo();
                    doc.Page.Selected = null;
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture("move", new Point(20, 130), new Point(20, 130), KeyModifiers.Control);
                    if (doc.Page.Selected.HasValue || doc.UndoCount != undo || !doc.Page.SameContent(before))
                        throw new Exception("F09 대각선 bbox 빈 곳이 선을 선택함");
                    w.Canvas.FixtureGesture("move", new Point(50, 110), new Point(50, 110), KeyModifiers.Control);
                    if (doc.Page.Selected != before.Elements[0].Id || doc.UndoCount != undo)
                        throw new Exception("F09 실제 선분 hit-test 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F18 all/selected/base 실제 부분지우기·타요소/원본/추가필드·저장·Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-eraser"), false);
                try
                {
                    w.PasteRaster(new Raster(180, 150), true);
                    Document doc = w.Active.Document;
                    foreach (
                        EraserScope scope in new[] { EraserScope.All, EraserScope.SelectedElement, EraserScope.Base }
                    )
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            p.Base.Line(new Point(20, 60), new Point(150, 60), new Ink(.7, .1, .1), 16, false);
                            Raster source = new Raster(80, 60);
                            source.Line(new Point(0, 30), new Point(79, 30), new Ink(.1, .2, .7), 22, false);
                            source.Extra["future"] = "original";
                            Element image = new Element
                            {
                                Kind = "image",
                                Raster = source,
                                Box = new Box(30, 30, 80, 60),
                                Clip = new Box(30, 30, 80, 60),
                            };
                            image.Extra["future"] = "element";
                            image.Clip.Extra["future"] = "clip";
                            image.Ink.Extra["future"] = "ink";
                            Element other = new Element { Kind = "rectangle", Box = new Box(130, 90, 20, 20) };
                            other.Extra["future"] = "other";
                            p.Elements.Add(image);
                            p.Elements.Add(other);
                            p.Selected = image.Id;
                        });
                        Page before = doc.Page.Clone();
                        Raster renderBefore = before.Render();
                        int undo = doc.UndoCount;
                        w.Canvas.EraserScope = scope;
                        w.Canvas.StrokeWidth = 12;
                        w.Canvas.FixtureGesture("eraser", new Point(70, 50), new Point(70, 70), KeyModifiers.None);
                        Page after = doc.Page;
                        bool baseChanged = !after.Base.Same(before.Base),
                            elementChanged = !after.Elements[0].Same(before.Elements[0]);
                        if (
                            baseChanged != (scope != EraserScope.SelectedElement)
                            || elementChanged != (scope != EraserScope.Base)
                            || !after.Elements[1].Same(before.Elements[1])
                            || after.Elements[0].Kind != "image"
                            || !after.Elements[0].Raster.Same(before.Elements[0].Raster)
                            || !Json.Equal(after.Elements[0].Extra, before.Elements[0].Extra)
                            || !after.Elements[0].Clip.Same(before.Elements[0].Clip)
                            || doc.UndoCount != undo + 1
                        )
                            throw new Exception("F18 범위/원본/타요소/추가필드 실패: " + scope);
                        Raster rendered = after.Render();
                        int hole = (60 * rendered.W + 70) * 4,
                            outside = (60 * rendered.W + 40) * 4;
                        if (
                            scope != EraserScope.Base
                            && rendered.Data.Skip(hole).Take(3).SequenceEqual(renderBefore.Data.Skip(hole).Take(3))
                        )
                            throw new Exception("F18 요소 내부 구멍 미렌더: " + scope);
                        if (!rendered.Data.Skip(outside).Take(4).SequenceEqual(renderBefore.Data.Skip(outside).Take(4)))
                            throw new Exception("F18 스트로크 밖 픽셀 손상");
                        if (scope == EraserScope.All && rendered.Data.Skip(hole).Take(4).Any(b => b != 255))
                            throw new Exception("F18 전체 지우기 구멍이 흰색 아님");
                        string path = Path.Combine(root, "feedback-eraser.pickcanvas");
                        PageStore.SaveProject(after, path);
                        if (!PageStore.Load(path).Same(after) || !PageStore.Load(path).Render().Same(rendered))
                            throw new Exception("F18 저장/재열기 렌더 실패");
                        Page erased = after.Clone();
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("F18 Undo 실패");
                        doc.Redo();
                        if (!doc.Page.Same(erased))
                            throw new Exception("F18 Redo 실패");
                        doc.Undo();
                    }
                    doc.Page.Selected = null;
                    Page noSelection = doc.Page.Clone();
                    int count = doc.UndoCount;
                    w.Canvas.EraserScope = EraserScope.SelectedElement;
                    w.Canvas.FixtureGesture("eraser", new Point(70, 50), new Point(70, 70), KeyModifiers.None);
                    if (!doc.Page.Same(noSelection) || doc.UndoCount != count)
                        throw new Exception("F18 선택없는 선택요소 모드가 바탕/타요소를 변경함");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F18 부분마스크+crop clip 이동/크기·추가필드·스냅샷 격리", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-mask-transform"), false);
                try
                {
                    w.PasteRaster(new Raster(240, 200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Raster raster = new Raster(80, 60);
                        raster.Line(new Point(0, 30), new Point(79, 30), new Ink(.1, .2, .7), 60, false);
                        Element element = new Element
                        {
                            Kind = "image",
                            Box = new Box(30, 30, 80, 60),
                            Raster = raster,
                            Clip = new Box(40, 40, 60, 40),
                        };
                        element.Clip.Extra["future"] = "crop-clip";
                        p.Elements.Add(element);
                        p.Selected = element.Id;
                    });
                    w.Canvas.EraserScope = EraserScope.SelectedElement;
                    w.Canvas.StrokeWidth = 10;
                    w.Canvas.FixtureGesture("eraser", new Point(60, 60), new Point(80, 60), KeyModifiers.None);
                    doc.Change(p => p.Elements[0].Erasures[0].Extra["future"] = "eraser-stroke");
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture("move", new Point(50, 45), new Point(65, 55), KeyModifiers.Control);
                    Element moved = doc.Page.Elements[0];
                    if (
                        !moved.Box.Same(new Box(45, 40, 80, 60))
                        || !moved.Clip.Same(
                            new Box(55, 50, 60, 40) { Extra = Json.CloneMap(before.Elements[0].Clip.Extra) }
                        )
                        || moved.HitTest(new Point(85, 70))
                        || moved.Erasures.Count != before.Elements[0].Erasures.Count
                        || !moved.Erasures.Zip(before.Elements[0].Erasures, (a, b) => a.Same(b)).All(x => x)
                        || doc.UndoCount != undo + 1
                    )
                        throw new Exception("F18 이동에서 mask/clip/추가필드 손상");
                    Page movedPage = doc.Page.Clone();
                    w.Canvas.FixtureGesture(
                        "move",
                        new Point(125, 100),
                        new Point(165, 130),
                        KeyModifiers.Control | KeyModifiers.Shift
                    );
                    Element resized = doc.Page.Elements[0];
                    if (
                        resized.Box.W != 120
                        || resized.Box.H != 90
                        || resized.HitTest(new Point(105, 85))
                        || !resized.Clip.Same(
                            CanvasView.ScaledClip(movedPage.Elements[0].Box, movedPage.Elements[0].Clip, resized.Box)
                        )
                        || !Json.Equal(resized.Erasures[0].Extra, before.Elements[0].Erasures[0].Extra)
                        || !resized.Raster.Same(before.Elements[0].Raster)
                    )
                        throw new Exception("F18 resize에서 hole/clip/원본/추가필드 손상");
                    string path = Path.Combine(root, "feedback-mask-transform.pickcanvas");
                    PageStore.SaveProject(doc.Page, path);
                    Page loaded = PageStore.Load(path);
                    if (!loaded.Same(doc.Page) || loaded.Elements[0].HitTest(new Point(105, 85)))
                        throw new Exception("F18 변환 뒤 저장 mask 손실");
                    doc.Undo();
                    if (!doc.Page.Same(movedPage))
                        throw new Exception("F18 resize Undo 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("F18 mask 스냅샷 격리/Undo 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("내장 Regular/SemiBold/Bold 한글·영문 glyph·미설치 글꼴 대체", () =>
            {
                if (!FontCatalog.BundledGlyphsAvailable())
                    throw new Exception("내장 기본 glyph 누락");
                foreach (FontWeight weight in new[] { FontWeight.Normal, FontWeight.SemiBold, FontWeight.Bold })
                {
                    if (
                        !FontManager.Current.TryGetGlyphTypeface(
                            new Typeface(FontCatalog.Resolve(FontCatalog.DefaultName), FontStyle.Normal, weight),
                            out GlyphTypeface glyph
                        )
                    )
                        throw new Exception("내장 글꼴 face 누락: " + weight);
                    fontFaces.Add(
                        new
                        {
                            requestedWeight = (int)weight,
                            actualWeight = (int)glyph.Weight,
                            family = glyph.FamilyName,
                            typographicFamily = glyph.TypographicFamilyName,
                            hangulGlyph = glyph.CharacterToGlyphMap.GetGlyph('한'),
                            latinGlyph = glyph.CharacterToGlyphMap.GetGlyph('A'),
                        }
                    );
                    // SemiBold 원본의 nameID1은 IBM Plex Sans KR SmBld, nameID16은 IBM Plex Sans KR이다.
                    bool family =
                        String.Equals(glyph.FamilyName, FontCatalog.DefaultName, StringComparison.OrdinalIgnoreCase)
                        || String.Equals(
                            glyph.TypographicFamilyName,
                            FontCatalog.DefaultName,
                            StringComparison.OrdinalIgnoreCase
                        );
                    if (
                        !family
                        || glyph.Weight != weight
                        || glyph.CharacterToGlyphMap.GetGlyph('한') == 0
                        || glyph.CharacterToGlyphMap.GetGlyph('A') == 0
                    )
                        throw new Exception(
                            "내장 글꼴 family/weight/한글/영문 누락: "
                                + weight
                                + " / "
                                + glyph.FamilyName
                                + " / "
                                + glyph.TypographicFamilyName
                                + " / "
                                + glyph.Weight
                        );
                }
                const string missing = "PickCanvas Missing Font Fixture 794e3804";
                if (
                    FontCatalog.IsAvailable(missing)
                    || FontCatalog.Resolve(missing).Name != FontCatalog.Resolve(null).Name
                    || FontCatalog
                        .Names()
                        .Count(x => String.Equals(x, FontCatalog.DefaultName, StringComparison.OrdinalIgnoreCase)) != 1
                )
                    throw new Exception("미설치 글꼴 대체/목록 중복 실패");
            });
            Check("주입 preedit 상태의 확정/탭전환/저장/닫기/배율 차단·해제후 1Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "preedit-profile"), false);
                try
                {
                    TabEntry other = w.Active;
                    w.PasteRaster(new Raster(200, 160), true);
                    TabEntry target = w.Active;
                    Document doc = target.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    w.EditText(null, new Point(20, 20));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    edit.Text = "확정 ABC";
                    presenter.PreeditText = "한";
                    if (w.CommitText())
                        throw new Exception("preedit 중 확정을 허용함");
                    w.Activate(other);
                    if (w.Active != target)
                        throw new Exception("preedit 중 탭전환을 허용함");
                    var save = w.Save(target, true);
                    var close = w.CloseEntries(new[] { target });
                    if (
                        !save.IsCompletedSuccessfully
                        || save.Result
                        || !close.IsCompletedSuccessfully
                        || close.Result
                        || !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || !w.Entries.Contains(target)
                    )
                        throw new Exception("preedit 중 저장/닫기/문서변경을 허용함");
                    Button zoom = w.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(x => Avalonia.Automation.AutomationProperties.GetName(x) == "확대");
                    double oldZoom = w.Canvas.Zoom;
                    zoom.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    if (w.Canvas.Zoom != oldZoom || !doc.Page.Same(before))
                        throw new Exception("preedit 중 배율 변경을 허용함");
                    foreach (
                        Key key in new[] { Key.Back, Key.Delete, Key.Left, Key.Right, Key.Enter, Key.Escape, Key.Z }
                    )
                    {
                        edit.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = edit,
                                Key = key,
                                KeyModifiers = key == Key.Z ? KeyModifiers.Control : KeyModifiers.None,
                            }
                        );
                        if (
                            !doc.Page.Same(before)
                            || doc.UndoCount != undo
                            || w.Active != target
                            || !w.GetVisualDescendants().OfType<TextBox>().Any(x => x == edit)
                        )
                            throw new Exception("F07 preedit 키가 문서/삭제/Undo로 누수됨: " + key);
                    }
                    edit.Text = "확정 ABC";
                    presenter.PreeditText = "";
                    if (!w.CommitText() || doc.Page.Elements.Single().Text != "확정 ABC" || doc.UndoCount != undo + 1)
                        throw new Exception("preedit 해제후 확정/한Undo 실패");
                    zoom.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    if (w.Canvas.Zoom <= oldZoom || doc.UndoCount != undo + 1)
                        throw new Exception("확정후 배율 변경/이력 불변 실패");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("1280/900 중앙 배치 캔버스와 텍스트 편집 overlay 좌표 일치", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "overlay-profile"), false);
                try
                {
                    w.Width = 1280;
                    w.Height = 800;
                    w.Show();
                    foreach (int width in new[] { 1280, 900 })
                    {
                        w.Width = width;
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        w.EditText(null, new Point(20, 20));
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                        TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                        Point? position = presenter.TranslatePoint(new Point(0, 0), w.Canvas);
                        double expected = CanvasView.Padding + 20 * w.Canvas.Zoom;
                        if (
                            !position.HasValue
                            || Math.Abs(position.Value.X - expected) > .1
                            || Math.Abs(position.Value.Y - expected) > .1
                        )
                            throw new Exception(
                                "텍스트 편집 TextPresenter 내용 원점 불일치: "
                                    + width
                                    + " / "
                                    + position
                                    + " / expected "
                                    + expected
                            );
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("F19 확장문서 이미지 사본 저장·원본상태/이력/비동기 대상 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "feedback-export-copy"), false);
                Document detached = null;
                long asyncSaveLease = 0;
                try
                {
                    TabEntry target = w.Active;
                    Document doc = target.Document;
                    doc.Title = target.Title = "편집 원본";
                    target.ProjectPath = Path.Combine(root, "feedback-original.pickcanvas");
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(20, 20, 80, 60),
                            Ink = new Ink(.8, .2, .1) { A = .5 },
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    doc.Change(p => p.Base.Data[0] = 17);
                    doc.Undo();
                    PageStore.SaveProject(doc.Page, target.ProjectPath);
                    Page snapshot = doc.Page.Clone();
                    int undo = doc.UndoCount,
                        redo = doc.RedoCount;
                    bool dirty = doc.Dirty;
                    string title = doc.Title,
                        entryTitle = target.Title,
                        projectPath = target.ProjectPath;
                    w.PasteRaster(new Raster(7, 5), true);
                    TabEntry other = w.Active;
                    Page otherBefore = other.Document.Page.Clone();
                    int otherUndo = other.Document.UndoCount;
                    string copyPath = Path.Combine(root, "feedback-image-copy.png");
                    PageStore.SaveImage(snapshot, copyPath, "PNG");
                    w.CompleteSavedSnapshot(target, doc, snapshot, copyPath, false, true);
                    if (
                        !PageStore.LoadImage(copyPath).Same(snapshot.Render())
                        || !doc.Page.Same(snapshot)
                        || doc.Dirty != dirty
                        || doc.Title != title
                        || target.Title != entryTitle
                        || target.ProjectPath != projectPath
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                        || w.Active != other
                        || !other.Document.Page.Same(otherBefore)
                        || other.Document.UndoCount != otherUndo
                    )
                        throw new Exception("F19 이미지 사본이 편집 원본/이력/다른 탭을 저장완료 처리함");
                    string imagePath = Path.Combine(root, "feedback-normal-image.png");
                    asyncSaveLease = w.HoldBytes(snapshot.MemoryBytes);
                    System.Threading.Tasks.Task imageWrite = PageStore.SaveImageAsync(snapshot, imagePath, "PNG");
                    doc.Change(p => p.Elements.Add(new Element { Kind = "ellipse", Box = new Box(120, 30, 40, 30) }));
                    Page newer = doc.Page.Clone();
                    undo = doc.UndoCount;
                    redo = doc.RedoCount;
                    w.CompleteSavedSnapshot(target, doc, snapshot, copyPath, false, true);
                    if (
                        !doc.Page.Same(newer)
                        || !doc.Dirty
                        || doc.Title != title
                        || target.ProjectPath != projectPath
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                    )
                        throw new Exception("F19 늦은 사본 완료가 새 편집을 덮음");
                    System.Diagnostics.Stopwatch saveWatch = System.Diagnostics.Stopwatch.StartNew();
                    while (!imageWrite.IsCompleted)
                    {
                        if (saveWatch.Elapsed > TimeSpan.FromSeconds(10))
                            throw new TimeoutException("S04 비동기 이미지 저장 대기");
                        Pump();
                        System.Threading.Thread.Sleep(1);
                    }
                    imageWrite.GetAwaiter().GetResult();
                    w.ReleaseBytes(asyncSaveLease);
                    asyncSaveLease = 0;
                    if (!PageStore.LoadImage(imagePath).Same(snapshot.Render()))
                        throw new Exception("S04 비동기 저장이 이후 편집을 읽음");
                    w.CompleteSavedSnapshot(target, doc, snapshot, imagePath, false, false);
                    if (
                        !doc.Page.Same(newer)
                        || !doc.Dirty
                        || doc.Title != Path.GetFileName(imagePath)
                        || target.Title != doc.Title
                        || target.ProjectPath != projectPath
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                        || w.Active != other
                        || !other.Document.Page.Same(otherBefore)
                    )
                        throw new Exception("F19 일반 저장의 snapshot 기준/대상/미저장 계약 변경");
                    string savedProject = Path.Combine(root, "feedback-normal-project.pickcanvas");
                    PageStore.SaveProject(newer, savedProject);
                    w.CompleteSavedSnapshot(target, doc, newer, savedProject, true, false);
                    if (
                        doc.Dirty
                        || target.ProjectPath != savedProject
                        || doc.Title != Path.GetFileName(savedProject)
                        || !doc.Page.Same(newer)
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                    )
                        throw new Exception("F19 일반 프로젝트 완료 계약 실패");
                    doc.Change(p => p.Base.Data[0] = 38);
                    Page closed = doc.Page.Clone();
                    string closedTitle = doc.Title;
                    w.Entries.Remove(target);
                    detached = doc;
                    w.CompleteSavedSnapshot(target, doc, snapshot, copyPath, true, false);
                    if (
                        !doc.Page.Same(closed)
                        || !doc.Dirty
                        || doc.Title != closedTitle
                        || target.ProjectPath != savedProject
                        || !other.Document.Page.Same(otherBefore)
                    )
                        throw new Exception("F19 이미 닫힌 저장 대상이 현재 문서/경로를 변경함");
                }
                finally
                {
                    if (asyncSaveLease != 0)
                        w.ReleaseBytes(asyncSaveLease);
                    detached?.Release();
                    Dispose(w);
                }
            });
            Check("변경 없는 자체 창은 첫 닫기 요청으로 닫힘", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "close-profile"), false);
                try
                {
                    w.Show();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    w.Close();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    if (w.IsVisible)
                        throw new Exception("동기 완료한 종료 흐름의 재진입으로 창이 남음");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("문서 탭 단축키: 순환·ShiftTab·번호·입력/모달 보호·이력 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "tab-shortcuts"), false);
                try
                {
                    for (int i = 0; i < 11; i++)
                        w.PasteRaster(new Raster(40 + i, 30), true);
                    w.Show();
                    Pump();
                    TabEntry[] tabs = w.Entries.ToArray();
                    void Key(Control target, Key key, KeyModifiers modifiers)
                    {
                        target.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = target,
                                Key = key,
                                KeyModifiers = modifiers,
                            }
                        );
                        Pump();
                    }
                    w.Canvas.Focus();
                    Key(w.Canvas, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    if (w.Active != tabs[0])
                        throw new Exception("다음 탭 순환 실패");
                    Key(w.Canvas, Avalonia.Input.Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
                    if (w.Active != tabs[^1])
                        throw new Exception("이전 탭 순환 실패");
                    Key(w.Canvas, Avalonia.Input.Key.Tab, KeyModifiers.Shift);
                    if (w.Active != tabs[^2])
                        throw new Exception("캔버스 ShiftTab 누락");
                    var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                    Key(w.Canvas, Avalonia.Input.Key.D2, command);
                    if (w.Active != tabs[1])
                        throw new Exception("번호 탭 선택 실패");
                    Key(w.Canvas, Avalonia.Input.Key.D9, command);
                    if (w.Active != tabs[^1])
                        throw new Exception("마지막 탭 선택 실패");
                    Page before = w.Active.Document.Page.Clone();
                    int undo = w.Active.Document.UndoCount;
                    w.ModalDepth++;
                    Key(w.Canvas, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    w.ModalDepth--;
                    if (w.Active != tabs[^1])
                        throw new Exception("모달 중 탭 이동");
                    TextBox input = Read<TextBox>(w, "widthBox");
                    Key(input, Avalonia.Input.Key.Tab, KeyModifiers.Shift);
                    if (w.Active != tabs[^1])
                        throw new Exception("입력의 일반 포커스 이동이 문서 전환됨");
                    input.Focus();
                    Key(input, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    if (w.Active != tabs[0])
                        throw new Exception("두께 입력 포커스에서 CtrlTab 전환 차단");
                    Slider slider = Read<Slider>(w, "widthSlider");
                    slider.Focus();
                    Key(slider, Avalonia.Input.Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
                    if (w.Active != tabs[^1])
                        throw new Exception("슬라이더 포커스에서 CtrlShiftTab 전환 차단");
                    Key(w.Canvas, Avalonia.Input.Key.B, KeyModifiers.None);
                    if (w.Canvas.Tool != "brush")
                        throw new Exception("도구 키 누락");
                    Key(w.Canvas, Avalonia.Input.Key.V, KeyModifiers.None);
                    if (w.Canvas.Tool != "move")
                        throw new Exception("이동 키 누락");
                    Key(w.Canvas, Avalonia.Input.Key.OemPlus, command);
                    if (w.Canvas.Zoom <= 1)
                        throw new Exception("확대 키 누락");
                    Key(w.Canvas, Avalonia.Input.Key.D0, command);
                    if (w.Canvas.Zoom != 1)
                        throw new Exception("100% 키 누락");
                    if (!w.Active.Document.Page.Same(before) || w.Active.Document.UndoCount != undo)
                        throw new Exception("탭/도구/확대 키가 문서 이력을 바꿈");
                    TabEntry owner = tabs[^1],
                        other = tabs[0];
                    owner.Document.Change(p =>
                    {
                        Element box = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(10, 10, 20, 10),
                            LineWidth = 4,
                        };
                        p.Elements.Add(box);
                        p.Selected = box.Id;
                    });
                    other.Document.Change(p =>
                    {
                        Element box = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(10, 10, 20, 10),
                            LineWidth = 6,
                        };
                        p.Elements.Add(box);
                        p.Selected = box.Id;
                    });
                    w.Changed();
                    input.Focus();
                    input.Text = "17";
                    Key(input, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    if (
                        w.Active != other
                        || owner.Document.Page.Elements.Single().LineWidth != 17
                        || other.Document.Page.Elements.Single().LineWidth != 6
                    )
                        throw new Exception("LostFocus 두께가 전환 대상 탭에 누수됨");
                    w.Activate(owner);
                    w.EditText(null, new Point(10, 10));
                    Pump();
                    TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.ApplyTemplate();
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    edit.Text = "탭 전환 확정";
                    presenter.PreeditText = "한";
                    Key(edit, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    if (w.Active != owner || w.EditingTextElementId == null)
                        throw new Exception("한글 조합 중 탭 전환/초안 소실");
                    presenter.PreeditText = "";
                    undo = owner.Document.UndoCount;
                    Key(edit, Avalonia.Input.Key.Tab, KeyModifiers.Control);
                    if (
                        w.Active != other
                        || owner.Document.Page.Elements.Last().Text != "탭 전환 확정"
                        || owner.Document.UndoCount != undo + 1
                        || w.EditingTextElementId != null
                    )
                        throw new Exception("텍스트 확정 후 탭 전환/한Undo 실패");
                    if (OperatingSystem.IsMacOS())
                    {
                        NativeMenu native = NativeMenu.GetMenu(w);
                        NativeMenu commands = ((NativeMenuItem)native.Items.Single()).Menu;
                        KeyGesture next = ((NativeMenuItem)commands.Items[0]).Gesture,
                            previous = ((NativeMenuItem)commands.Items[1]).Gesture;
                        if (
                            commands.Items.Count != 2
                            || next?.Key != Avalonia.Input.Key.Tab
                            || next.KeyModifiers != KeyModifiers.Control
                            || previous?.Key != Avalonia.Input.Key.Tab
                            || previous.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)
                        )
                            throw new Exception("Mac native CtrlTab 메뉴 연결 누락");
                    }
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("S02 생산 삭제 키: Delete·Mac Back 선택요소/픽셀·한Undo·입력보호", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "s02-delete-profile"), false);
                try
                {
                    foreach (Key key in new[] { Key.Delete, Key.Back })
                    foreach (bool pixels in new[] { false, true })
                    {
                        Document doc = w.Active.Document;
                        doc.Change(p =>
                        {
                            Array.Fill(p.Base.Data, (byte)80);
                            p.Elements.Clear();
                            p.Selection = pixels ? new Box(2, 3, 7, 5) : null;
                            Element element = new Element { Kind = "rectangle", Box = new Box(10, 10, 20, 20) };
                            p.Elements.Add(element);
                            p.Selected = pixels ? null : element.Id;
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        KeyEventArgs Press(Control source, KeyModifiers modifiers = KeyModifiers.None)
                        {
                            KeyEventArgs e = new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = source,
                                Key = key,
                                KeyModifiers = modifiers,
                            };
                            Invoke(w, "KeyDownHandler", w, e);
                            return e;
                        }
                        TextBox field = Read<TextBox>(w, "widthBox");
                        Press(field);
                        if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("입력 필드 삭제키가 문서로 누수됨");
                        if (key == Key.Back)
                        {
                            Press(w.Canvas, KeyModifiers.Alt);
                            if (!doc.Page.Same(before) || doc.UndoCount != undo)
                                throw new Exception("수정키 Back가 문서를 삭제함");
                        }
                        KeyEventArgs pressed = Press(w.Canvas);
                        bool supported = key == Key.Delete || OperatingSystem.IsMacOS();
                        if (!supported)
                        {
                            if (!doc.Page.Same(before) || pressed.Handled)
                                throw new Exception("Windows Back 계약 변경");
                            continue;
                        }
                        if (
                            !pressed.Handled
                            || doc.UndoCount != undo + 1
                            || (
                                pixels
                                    ? doc.Page.Selection != null
                                        || doc.Page.Base.Crop(before.Selection).Data.Any(x => x != 255)
                                    : doc.Page.Elements.Count != 0 || doc.Page.Selected != null
                            )
                        )
                            throw new Exception("선택 삭제/픽셀 흰 채움/한Undo 실패: " + key);
                        Page after = doc.Page.Clone();
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("삭제 Undo 원본/선택 복원 실패");
                        doc.Redo();
                        if (!doc.Page.Same(after))
                            throw new Exception("삭제 Redo 실패");
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("영역 선택 안내: 대기 표시·선택 영역 가림 방지·빈 공간에서 유지", () =>
            {
                var surface = new AvaloniaSelectionUi.RegionSurface(2);
                surface.Measure(new Size(400, 280));
                surface.Arrange(new Rect(0, 0, 400, 280));
                Raster Draw() => Raster.Draw(400, 280, dc => surface.Render(dc));
                int Alpha(Raster image) => image.Data[(32 * image.W + 200) * 4 + 3];
                if (Alpha(Draw()) < 200)
                    throw new Exception("드래그 전 안내 누락");
                surface.BeginSelection(new Point(0, 0));
                surface.UpdateSelection(new Point(399, 70));
                if (Alpha(Draw()) > 50)
                    throw new Exception("안내가 선택 영역의 원래 화면을 가림");
                surface.BeginSelection(new Point(50, 100));
                surface.UpdateSelection(new Point(260, 220));
                if (Alpha(Draw()) < 200)
                    throw new Exception("겹치지 않는 안내까지 숨김");
            });
            Check("R04 production HotkeyField 실제 press/release·수정키·해제·취소·누수차단", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "r04-hotkey-profile"), false);
                try
                {
                    w.Show();
                    Pump();
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount,
                        tabs = w.Entries.Count;
                    CaptureSettings settings = Read<CaptureSettings>(w, "captureSettings").Snapshot();
                    object task = Invoke(w, "Settings");
                    Pump();
                    Window dialog = w.OwnedWindows.Single();
                    HotkeyField[] fields = dialog.GetVisualDescendants().OfType<HotkeyField>().ToArray();
                    if (fields.Length != 3 || fields.Any(x => !x.IsReadOnly))
                        throw new Exception("직접 타이핑을 금지한 세 실제 HotkeyField 누락");
                    HotkeyField field = fields[0];
                    string original = field.Value.ToString();
                    string[] others = fields.Skip(1).Select(x => x.Value.ToString()).ToArray();
                    int leaked = 0;
                    dialog.AddHandler(
                        InputElement.KeyDownEvent,
                        (_, __) => leaked++,
                        Avalonia.Interactivity.RoutingStrategies.Bubble
                    );
                    dialog.AddHandler(
                        InputElement.KeyUpEvent,
                        (_, __) => leaked++,
                        Avalonia.Interactivity.RoutingStrategies.Bubble
                    );
                    KeyEventArgs KeyPress(Key key, KeyModifiers modifiers, bool up = false)
                    {
                        KeyEventArgs e = new KeyEventArgs
                        {
                            RoutedEvent = up ? InputElement.KeyUpEvent : InputElement.KeyDownEvent,
                            Source = field,
                            Key = key,
                            KeyModifiers = modifiers,
                        };
                        field.RaiseEvent(e);
                        Pump();
                        if (!e.Handled)
                            throw new Exception("기록키가 consume되지 않음: " + key + " / up=" + up);
                        return e;
                    }
                    field.Focus();
                    Pump();
                    if (!field.IsRecording)
                        throw new Exception("포커스 뒤 기록상태 누락");
                    KeyPress(Key.LeftCtrl, KeyModifiers.Control);
                    if (field.Value.ToString() != original)
                        throw new Exception("수정키만으로 완성 조합이 바뀜");
                    KeyPress(Key.LeftCtrl, KeyModifiers.None, true);
                    KeyPress(Key.S, KeyModifiers.Control | KeyModifiers.Shift);
                    KeyPress(Key.S, KeyModifiers.Control | KeyModifiers.Shift, true);
                    if (
                        field.Value.VirtualKey != 0x53
                        || field.Value.Modifiers != (HotkeyModifiers.Ctrl | HotkeyModifiers.Shift)
                    )
                        throw new Exception("실제 완성 조합 기록 실패");
                    CaptureHotkey detached = field.Value;
                    detached.VirtualKey = 0x41;
                    if (field.Value.VirtualKey != 0x53)
                        throw new Exception("Value snapshot 격리 실패");
                    KeyPress(Key.Space, KeyModifiers.None);
                    if (
                        OperatingSystem.IsMacOS() && (!field.Hint.Contains("Command") || !field.Hint.Contains("Option"))
                    )
                        throw new Exception("Mac 보조 키 안내 누락");
                    KeyPress(Key.Escape, KeyModifiers.None);
                    if (field.Value.ToString() != original)
                        throw new Exception("Esc 취소로 이전 값 미복원");
                    foreach (
                        (Key key, KeyModifiers modifiers) in new[]
                        {
                            (Key.Delete, KeyModifiers.None),
                            (Key.Z, KeyModifiers.Control),
                            (Key.W, KeyModifiers.Control),
                            (Key.N, KeyModifiers.Control),
                        }
                    )
                    {
                        KeyPress(key, modifiers);
                        KeyPress(key, modifiers, true);
                        if (!doc.Page.Same(before) || doc.UndoCount != undo || w.Entries.Count != tabs)
                            throw new Exception("입력중 문서명령 누수: " + key);
                    }
                    Button clear = dialog
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(x =>
                            (Avalonia.Automation.AutomationProperties.GetName(x) ?? "").EndsWith(
                                "단축키 해제",
                                StringComparison.Ordinal
                            )
                        );
                    clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Pump();
                    if (field.Value.Enabled)
                        throw new Exception("실제 해제 버튼 실패");
                    if (leaked != 0 || !fields.Skip(1).Select(x => x.Value.ToString()).SequenceEqual(others))
                        throw new Exception("키 press/release가 부모나 다른 필드로 누수됨");
                    if (
                        Read<CaptureSettings>(w, "captureSettings").RegionHotkey.ToString()
                            != settings.RegionHotkey.ToString()
                        || Read<CaptureSettings>(w, "captureSettings").ScreenHotkey.ToString()
                            != settings.ScreenHotkey.ToString()
                        || Read<CaptureSettings>(w, "captureSettings").WindowHotkey.ToString()
                            != settings.WindowHotkey.ToString()
                    )
                        throw new Exception("저장 전 실제 설정 변경");
                    dialog.Close();
                    Pump();
                    if (field.IsRecording)
                        throw new Exception("창 닫힘 뒤 기록상태/전역키 억제 잔류");
                    if (task is System.Threading.Tasks.Task pending && !pending.IsCompleted)
                        throw new Exception("설정 취소 작업 미완료");
                }
                finally
                {
                    foreach (Window dialog in w.OwnedWindows.ToArray())
                        dialog.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("R06 production livepreview 문서/Base참조/Undo 불변·표시변화·drop한Undo·취소", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "r06-preview"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        for (int y = 20; y < 40; y++)
                        for (int x = 20; x < 40; x++)
                            Array.Clear(p.Base.Data, (y * p.W + x) * 4, 4);
                    });
                    w.Canvas.Zoom = 1;
                    w.Canvas.Refresh(true);
                    w.Show();
                    Pump();
                    Raster LocalCanvas() =>
                        Raster.Draw((int)Math.Ceiling(w.Canvas.Width), (int)Math.Ceiling(w.Canvas.Height), dc =>
                            w.Canvas.Render(dc)
                        );
                    Page before = doc.Page.Clone();
                    Raster original = doc.Page.Base,
                        display = LocalCanvas();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureBegin("move", new Point(200, 160));
                    foreach (Point point in new[] { new Point(220, 180), new Point(240, 200) })
                    {
                        w.Canvas.FixtureMove(point);
                        Pump();
                        Box preview = w.Canvas.PreviewCanvasBox;
                        Raster visible = LocalCanvas();
                        bool pageSame = doc.Page.Same(before),
                            referenceSame = Object.ReferenceEquals(doc.Page.Base, original),
                            transparentSame = visible
                                .Crop(new Box(57, 57, 5, 5))
                                .Same(display.Crop(new Box(57, 57, 5, 5))),
                            white = visible.Crop(new Box(242, 202, 3, 3)).Data.All(x => x == 255);
                        followupLayouts.Add(
                            new
                            {
                                name = "R06 local production Canvas.Render",
                                point = point.ToString(),
                                pageSame,
                                referenceSame,
                                transparentSame,
                                white,
                                undo,
                                actualUndo = doc.UndoCount,
                                transform = w.Canvas.RenderTransform?.Value.ToString(),
                            }
                        );
                        if (
                            preview == null
                            || preview.W != (int)point.X
                            || preview.H != (int)point.Y
                            || !pageSame
                            || !referenceSame
                            || doc.UndoCount != undo
                            || Math.Abs(w.Canvas.Width - (preview.W + CanvasView.Padding * 2)) > .1
                            || Math.Abs(w.Canvas.Height - (preview.H + CanvasView.Padding * 2)) > .1
                            || visible.Same(display)
                            || !transparentSame
                            || !white
                        )
                            throw new Exception(
                                "미리보기 표시/기존투명영역/신규흰여백/원본참조/한Undo 경계 실패: "
                                    + point
                                    + " page="
                                    + pageSame
                                    + " ref="
                                    + referenceSame
                                    + " transparent="
                                    + transparentSame
                                    + " white="
                                    + white
                            );
                    }
                    using (Bitmap local = LocalCanvas().ToBitmapSource())
                        local.Save(
                            Path.Combine(root, "followup-canvas-livepreview.png"),
                            PngBitmapEncoderOptions.Default
                        );
                    w.Canvas.FixtureEnd(new Point(240, 200));
                    Pump();
                    if (
                        doc.Page.W != 240
                        || doc.Page.H != 200
                        || doc.UndoCount != undo + 1
                        || !doc.Page.Base.Crop(new Box(0, 0, 200, 160)).Same(before.Base)
                        || doc.Page.Base.Crop(new Box(205, 165, 20, 20)).Data.Any(x => x != 255)
                    )
                        throw new Exception("drop 확장/흰여백/원본/한Undo 실패");
                    doc.Undo();
                    w.Changed();
                    Pump();
                    if (!doc.Page.Same(before))
                        throw new Exception("drop Undo 원본 복원 실패");
                    int redo = doc.RedoCount;
                    Raster restored = doc.Page.Base;
                    w.Canvas.FixtureBegin("move", new Point(200, 160));
                    w.Canvas.FixtureMove(new Point(150, 110));
                    Pump();
                    if (
                        !Object.ReferenceEquals(doc.Page.Base, restored)
                        || !doc.Page.Same(before)
                        || w.Canvas.PreviewCanvasBox.W != 150
                    )
                        throw new Exception("자름 preview가 문서를 변경함");
                    w.Canvas.Cancel();
                    Pump();
                    if (
                        !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || doc.RedoCount != redo
                        || w.Canvas.PreviewCanvasBox != null
                        || w.Canvas.HasGesture
                        || Document.ExternalRetainedBytes != 0
                    )
                        throw new Exception("취소/Redo/예약 불변 실패");
                    w.Canvas.FixtureGesture(
                        "move",
                        new[] { new Point(200, 160), new Point(240, 200), new Point(200, 160) },
                        KeyModifiers.None
                    );
                    if (!doc.Page.Same(before) || doc.UndoCount != undo || doc.RedoCount != redo)
                        throw new Exception("원점복귀가 Undo를 만듦");
                    Point anchored = CanvasView.AnchoredPoint(
                        new Point(0, 0),
                        new Point(-900, 80),
                        new Point(-940, 50),
                        1.25
                    );
                    if (anchored != new Point(-32, -24))
                        throw new Exception("음수 원점/zoom anchor 계약 실패");
                }
                finally
                {
                    w.Canvas.Cancel();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("R06 실제 centered stage 네 모서리 root좌표·pointer anchor·cancel 복원", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "r06-stage-anchor"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    w.Show();
                    Pump();
                    foreach (int width in new[] { 900, 1280 })
                    foreach (double zoom in new[] { 1.0, 1.25 })
                    foreach (bool overflow in new[] { false, true })
                    foreach (
                        Point corner in new[]
                        {
                            new Point(0, 0),
                            new Point(200, 0),
                            new Point(0, 160),
                            new Point(200, 160),
                        }
                    )
                    {
                        w.Width = width;
                        w.Canvas.Zoom = zoom;
                        w.Canvas.Refresh(true);
                        Pump();
                        Document doc = w.Active.Document;
                        Page original = doc.Page.Clone();
                        Raster baseReference = doc.Page.Base;
                        int undo = doc.UndoCount;
                        Vector delta = new Vector(
                            (corner.X == 0 ? -1 : 1) * (overflow ? 900 : 20),
                            (corner.Y == 0 ? -1 : 1) * (overflow ? 800 : 16)
                        );
                        Point oldHandle = w.Canvas.TranslatePoint(
                            new Point(CanvasView.Padding + corner.X * zoom, CanvasView.Padding + corner.Y * zoom),
                            w
                        ) ?? throw new Exception("시작 handle 실제좌표 없음");
                        w.Canvas.FixtureBegin("move", corner);
                        w.Canvas.FixtureMove(corner + delta);
                        Pump();
                        Box box = w.Canvas.PreviewCanvasBox ?? throw new Exception("anchor preview 누락");
                        Point actual = w.Canvas.TranslatePoint(
                            new Point(
                                CanvasView.Padding + (corner.X == 0 ? 0 : box.W) * zoom,
                                CanvasView.Padding + (corner.Y == 0 ? 0 : box.H) * zoom
                            ),
                            w
                        ) ?? throw new Exception("preview handle 실제좌표 없음");
                        Point expected = oldHandle + delta * zoom;
                        followupLayouts.Add(
                            new
                            {
                                name = "R06 root handle",
                                width,
                                zoom,
                                overflow,
                                corner = corner.ToString(),
                                expected = expected.ToString(),
                                actual = actual.ToString(),
                            }
                        );
                        if (
                            Math.Abs(actual.X - expected.X) > .6
                            || Math.Abs(actual.Y - expected.Y) > .6
                            || !Object.ReferenceEquals(baseReference, doc.Page.Base)
                            || !doc.Page.Same(original)
                            || doc.UndoCount != undo
                        )
                            throw new Exception(
                                "center stage 재배치로 실제 handle이 pointer delta를 벗어남: "
                                    + width
                                    + " / "
                                    + zoom
                                    + " / "
                                    + corner
                                    + " expected="
                                    + expected
                                    + " actual="
                                    + actual
                            );
                        w.Canvas.Cancel();
                        Pump();
                        Point restored = w.Canvas.TranslatePoint(
                            new Point(CanvasView.Padding + corner.X * zoom, CanvasView.Padding + corner.Y * zoom),
                            w
                        ) ?? throw new Exception("cancel handle 실제좌표 없음");
                        ScrollViewer viewport = Read<ScrollViewer>(w, "scroll");
                        bool samePage = doc.Page.Same(original);
                        followupLayouts.Add(
                            new
                            {
                                name = "R06 cancel handle",
                                width,
                                zoom,
                                overflow,
                                corner = corner.ToString(),
                                oldHandle = oldHandle.ToString(),
                                restored = restored.ToString(),
                                samePage,
                                undo,
                                actualUndo = doc.UndoCount,
                                canvasBounds = w.Canvas.Bounds.ToString(),
                                canvasWidth = w.Canvas.Width,
                                canvasHeight = w.Canvas.Height,
                                transform = w.Canvas.RenderTransform?.Value.ToString(),
                                scrollOffset = viewport.Offset.ToString(),
                            }
                        );
                        if (
                            Math.Abs(restored.X - oldHandle.X) > .6
                            || Math.Abs(restored.Y - oldHandle.Y) > .6
                            || !samePage
                            || doc.UndoCount != undo
                        )
                            throw new Exception(
                                "cancel stage 기준점/문서 복원 실패: old="
                                    + oldHandle
                                    + " restored="
                                    + restored
                                    + " page="
                                    + samePage
                                    + " undo="
                                    + undo
                                    + "/"
                                    + doc.UndoCount
                                    + " transform="
                                    + w.Canvas.RenderTransform?.Value
                                    + " offset="
                                    + viewport.Offset
                            );
                    }
                }
                finally
                {
                    w.Canvas.Cancel();
                    Dispose(w);
                    w.Close();
                }
            });
            foreach (PaintScope scope in new[] { PaintScope.All, PaintScope.SelectedElement, PaintScope.Base })
            foreach (string tool in new[] { "brush", "highlighter" })
                Check("R08 실제 Canvas 합성 위아래·preview불변·저장/Undo " + scope + " / " + tool, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "r08-" + scope + "-" + tool), false);
                    try
                    {
                        w.PasteRaster(new Raster(100, 100), true);
                        Document doc = w.Active.Document;
                        doc.Change(p =>
                        {
                            Raster green = new Raster(80, 80);
                            for (int n = 0; n < green.Data.Length; n += 4)
                            {
                                green.Data[n] = 0;
                                green.Data[n + 1] = 200;
                                green.Data[n + 2] = 0;
                            }
                            Element target = new Element
                            {
                                Kind = "image",
                                Raster = green,
                                Box = new Box(10, 10, 80, 80),
                                Clip = new Box(15, 15, 60, 60),
                            };
                            p.Elements.Add(target);
                            Raster blue = new Raster(30, 30);
                            for (int n = 0; n < blue.Data.Length; n += 4)
                            {
                                blue.Data[n] = 0;
                                blue.Data[n + 1] = 0;
                                blue.Data[n + 2] = 200;
                            }
                            p.Elements.Add(
                                new Element
                                {
                                    Kind = "image",
                                    Raster = blue,
                                    Box = new Box(40, 30, 30, 30),
                                }
                            );
                            p.Selected = target.Id;
                        });
                        w.Canvas.Zoom = 1;
                        w.Canvas.PaintScope = scope;
                        w.Canvas.Ink = new Ink(1, 0, 0);
                        w.Canvas.StrokeWidth = 10;
                        w.Changed();
                        w.Show();
                        Pump();
                        Page before = doc.Page.Clone();
                        Raster baseReference = doc.Page.Base,
                            display = Snapshot(w.Canvas);
                        int undo = doc.UndoCount;
                        w.Canvas.FixtureBegin(tool, new Point(20, 45));
                        w.Canvas.FixtureMove(new Point(80, 45));
                        w.Canvas.FixtureMove(new Point(20, 45));
                        Pump();
                        Raster during = Snapshot(w.Canvas);
                        if (
                            !doc.Page.Same(before)
                            || !Object.ReferenceEquals(baseReference, doc.Page.Base)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("brush preview가 원본문서/Undo를 변경함");
                        w.Canvas.FixtureEnd(new Point(20, 45));
                        Pump();
                        Raster final = Snapshot(w.Canvas);
                        int At(int x, int y) => (y * final.W + x) * 4;
                        int top = At(82, 77),
                            selected = At(57, 77),
                            basePixel = At(112, 77);
                        bool topChanged = !final.Data.Skip(top).Take(4).SequenceEqual(display.Data.Skip(top).Take(4)),
                            selectedChanged =
                                !final.Data.Skip(selected).Take(4).SequenceEqual(display.Data.Skip(selected).Take(4));
                        followupLayouts.Add(
                            new
                            {
                                scope = scope.ToString(),
                                tool,
                                topChanged,
                                selectedChanged,
                                beforeBase = display.Data.Skip(basePixel).Take(4).ToArray(),
                                previewBase = during.Data.Skip(basePixel).Take(4).ToArray(),
                                finalBase = final.Data.Skip(basePixel).Take(4).ToArray(),
                            }
                        );
                        {
                            int maximum = 0;
                            for (int y = 76; y < 79; y++)
                            for (int x = 110; x < 114; x++)
                            for (int c = 0; c < 4; c++)
                                maximum = Math.Max(
                                    maximum,
                                    Math.Abs(during.Data[At(x, y) + c] - final.Data[At(x, y) + c])
                                );
                            bool exposedChanged = !final
                                .Data.Skip(basePixel)
                                .Take(4)
                                .SequenceEqual(display.Data.Skip(basePixel).Take(4));
                            if (
                                maximum > (scope == PaintScope.Base && tool == "highlighter" ? 1 : 0)
                                || exposedChanged != (scope != PaintScope.SelectedElement)
                            )
                                throw new Exception(
                                    "실제 노출획/선택clip 밖 preview-confirm 불일치: 최대 채널차=" + maximum
                                );
                        }
                        if (
                            topChanged != (scope == PaintScope.All)
                            || selectedChanged != (scope != PaintScope.Base)
                            || !during.Crop(new Box(55, 76, 12, 3)).Same(final.Crop(new Box(55, 76, 12, 3)))
                            || !during.Crop(new Box(78, 76, 12, 3)).Same(final.Crop(new Box(78, 76, 12, 3)))
                            || doc.UndoCount != undo + 1
                            || w.Canvas.Tool != tool
                        )
                            throw new Exception("실제 가림/preview-confirm/한Undo/연속그리기 실패");
                        if (tool == "highlighter" && scope != PaintScope.Base)
                        {
                            Raster composed = doc.Page.Render();
                            int at = (45 * composed.W + (scope == PaintScope.All ? 50 : 25)) * 4;
                            if (Math.Abs(composed.Data[at] - 77) > 2)
                                throw new Exception(
                                    "형광펜 같은 경로 왕복의 자체 겹침 농도가 누적됨: " + composed.Data[at]
                                );
                        }
                        if (
                            !doc.Page.Elements[1].Same(before.Elements[1])
                            || (scope != PaintScope.Base && !doc.Page.Base.Same(before.Base))
                            || (
                                scope == PaintScope.SelectedElement
                                && (
                                    !doc.Page.Elements[0].Raster.Same(before.Elements[0].Raster)
                                    || !doc.Page.Elements[0].Clip.Same(before.Elements[0].Clip)
                                )
                            )
                        )
                            throw new Exception("다른 요소/바탕/원래 이미지/clip 손상");
                        if (scope == PaintScope.Base && doc.Page.Base.Same(before.Base))
                            throw new Exception("바탕 scope가 바탕을 변경하지 않음");
                        if (scope == PaintScope.All && doc.Page.Elements.Count != before.Elements.Count + 1)
                            throw new Exception("all 독립 stroke 누락");
                        string file = "followup-brush-" + scope + "-" + tool;
                        Render(w.Canvas, file);
                        Page after = doc.Page.Clone();
                        string path = Path.Combine(root, file + ".pickcanvas");
                        PageStore.SaveProject(after, path);
                        Page loaded = PageStore.Load(path);
                        if (
                            !loaded.Same(after)
                            || !loaded.Render().Same(after.Render())
                            || (scope != PaintScope.Base && !loaded.CompatibilityWarnings().Any())
                        )
                            throw new Exception("새 브러시 형식/합성 왕복/호환경고 누락");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("brush Undo 실패");
                        doc.Redo();
                        if (!doc.Page.Same(after))
                            throw new Exception("brush Redo 실패");
                    }
                    finally
                    {
                        w.Canvas.Cancel();
                        Dispose(w);
                        w.Close();
                    }
                });
            Check("R09 네 도형 생성 뒤 도구유지·새텍스트 생성 뒤 move·취소/빈입력/기존편집 예외", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "r09-creation"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    w.Show();
                    Pump();
                    Document doc = w.Active.Document;
                    foreach (string tool in new[] { "line", "arrow", "rectangle", "ellipse" })
                    {
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        w.Canvas.FixtureGesture(tool, new Point(30, 30), new Point(90, 70), KeyModifiers.None);
                        if (
                            w.Canvas.Tool != tool
                            || doc.Page.Elements.Count != before.Elements.Count + 1
                            || doc.Page.Selected != null
                            || doc.UndoCount != undo + 1
                            || w.Canvas.HasGesture
                        )
                            throw new Exception("유효 도형 생성/비선택/도구유지/cleanup 실패: " + tool);
                        doc.Undo();
                        w.Canvas.FixtureGesture(tool, new Point(30, 30), new Point(30, 30), KeyModifiers.None);
                        if (w.Canvas.Tool != tool || !doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("무이동 도형이 생성/도구전환함: " + tool);
                        w.Canvas.FixtureBegin(tool, new Point(30, 30));
                        w.Canvas.FixtureMove(new Point(90, 70));
                        w.Canvas.Cancel();
                        if (!doc.Page.Same(before) || doc.UndoCount != undo || w.Canvas.Tool != tool)
                            throw new Exception("취소 도형이 생성/도구전환함: " + tool);
                    }
                    Page empty = doc.Page.Clone();
                    int oldUndo = doc.UndoCount;
                    w.Canvas.Tool = "text";
                    w.EditText(null, new Point(30, 30));
                    Pump();
                    TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.Text = "   ";
                    if (!w.CommitText() || w.Canvas.Tool != "text" || !doc.Page.Same(empty) || doc.UndoCount != oldUndo)
                        throw new Exception("빈 텍스트 생성/이력/도구전환");
                    w.EditText(null, new Point(30, 30));
                    Pump();
                    edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.Text = "새 한글 ABC";
                    if (
                        !w.CommitText()
                        || w.Canvas.Tool != "move"
                        || doc.Page.Selected != doc.Page.Elements.Single().Id
                        || doc.UndoCount != oldUndo + 1
                    )
                        throw new Exception("신규 텍스트 확정/move/선택 실패");
                    Element existing = doc.Page.Elements.Single();
                    w.Canvas.Tool = "text";
                    w.EditText(existing, new Point(30, 30));
                    Pump();
                    edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                    edit.Text = "기존 수정";
                    if (!w.CommitText() || w.Canvas.Tool != "text" || doc.Page.Elements.Count != 1)
                        throw new Exception("기존 편집에 신규전환 적용/요소 중복");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("R02 production 크기 Slider/숫자/ratio·invalid·취소불변·적용한Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "r02-size"), false);
                try
                {
                    w.PasteRaster(new Raster(200, 160), true);
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Show();
                    Pump();
                    foreach (bool apply in new[] { false, true })
                    {
                        object pending = Invoke(w, "ResizeCanvas");
                        Pump();
                        Window dialog = w.OwnedWindows.Single();
                        Control content = (Control)dialog.Content;
                        T Find<T>(string id)
                            where T : Control =>
                            content
                                .GetVisualDescendants()
                                .OfType<T>()
                                .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id);
                        Slider width = Find<Slider>("size-width-slider"),
                            height = Find<Slider>("size-height-slider");
                        TextBox widthBox = Find<TextBox>("size-width-box"),
                            heightBox = Find<TextBox>("size-height-box");
                        CheckBox ratio = Find<CheckBox>("size-ratio");
                        ratio.IsChecked = true;
                        width.Value = 300;
                        Pump();
                        if (
                            widthBox.Text != "300"
                            || heightBox.Text != "240"
                            || height.Value != 240
                            || !doc.Page.Same(before)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("Slider→숫자/비율/원본문서 불변 실패");
                        heightBox.Text = "200";
                        Pump();
                        if (width.Value != 250 || height.Value != 200 || widthBox.Text != "250")
                            throw new Exception("숫자→Slider/비율 실패");
                        widthBox.Focus();
                        widthBox.Text = "0";
                        Pump();
                        if (
                            Find<Button>("size-apply").IsEnabled
                            || String.IsNullOrWhiteSpace(Find<TextBlock>("size-error").Text)
                        )
                            throw new Exception("invalid크기 적용금지/오류 누락");
                        widthBox.Text = "250";
                        Pump();
                        if (!Find<Button>("size-apply").IsEnabled)
                            throw new Exception("유효값 복구 실패");
                        ratio.IsChecked = false;
                        width.Value = 12000;
                        height.Value = 12000;
                        Pump();
                        if (width.Value * height.Value * 4 > 128L * 1024 * 1024 || width.Value < 1 || height.Value < 1)
                            throw new Exception("래스터 메모리 상한 위반");
                        width.Value = 250;
                        height.Value = 200;
                        Pump();
                        InspectPopup(content, "R02 size");
                        Click(content, apply ? "size-apply" : "size-cancel");
                        Pump();
                        if (pending is System.Threading.Tasks.Task task && !task.IsCompleted)
                            throw new Exception("크기 명령이 닫힌 뒤 미완료");
                        if (apply)
                        {
                            if (
                                doc.Page.W != 250
                                || doc.Page.H != 200
                                || doc.UndoCount != undo + 1
                                || !doc.Page.Base.Crop(new Box(0, 0, 200, 160)).Same(before.Base)
                            )
                                throw new Exception("최종 크기/한Undo/원본 실패");
                            doc.Undo();
                            if (!doc.Page.Same(before))
                                throw new Exception("크기 Undo 실패");
                        }
                        else if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("크기 취소가 문서를 변경함");
                    }
                }
                finally
                {
                    foreach (Window dialog in w.OwnedWindows.ToArray())
                        dialog.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("D01 production 설정 설명 제거·실제 저장·내장 glyph·기존 문서 보존", () =>
            {
                string profile = Path.Combine(root, "density-settings");
                EditorWindow w = new EditorWindow(profile, false);
                try
                {
                    if (
                        !FontCatalog.BundledGlyphsAvailable()
                        || !Equals(
                            FontCatalog.Resolve(FontCatalog.DefaultName).Key?.Source,
                            new Uri("avares://PickCanvas/Fonts")
                        )
                    )
                        throw new Exception("내장 Plex URI/glyph 누락");
                    w.Active.Document.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "기존 지정",
                                FontFamily = "Missing Fixture Font",
                                Box = new Box(10, 10, 80, 40),
                            }
                        )
                    );
                    Page before = w.Active.Document.Page.Clone();
                    int undo = w.Active.Document.UndoCount;
                    w.Show();
                    Pump();
                    object task = Invoke(w, "Settings");
                    Pump();
                    Window dialog = w.OwnedWindows.Single();
                    string text = String.Join(
                        "\n",
                        dialog.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text)
                    );
                    foreach (
                        string unwanted in new[]
                        {
                            "IBM Plex Sans KR 내장",
                            "OS 글꼴 설치 불필요",
                            "목록을 열어 검색·방향키·Enter",
                            "현재 이름은 그대로 유지됩니다.",
                            "기존 문서의 지정 글꼴은 변경하지 않습니다.",
                        }
                    )
                        if (text.Contains(unwanted, StringComparison.Ordinal))
                            throw new Exception("D01 제거할 설정 설명이 남음: " + unwanted);
                    FontPicker picker = dialog
                        .GetVisualDescendants()
                        .OfType<FontPicker>()
                        .Single(x =>
                            Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "default-font-picker"
                        );
                    picker.Value = FontCatalog.IsAvailable(validationSystemFont)
                        ? validationSystemFont
                        : FontCatalog.DefaultName;
                    string chosen = picker.Value;
                    InspectPopup((Control)dialog.Content, "D01 settings");
                    Click(dialog, "settings-save");
                    Pump();
                    if (task is System.Threading.Tasks.Task pending && !pending.IsCompleted)
                        throw new Exception("설정 저장 완료 누락");
                    if (!w.Active.Document.Page.Same(before) || w.Active.Document.UndoCount != undo)
                        throw new Exception("설정 저장이 기존 문서/이력 변경");
                    EditorWindow loaded = new EditorWindow(profile, false);
                    try
                    {
                        if (loaded.FontFamily.Name != FontCatalog.Resolve(chosen).Name)
                            throw new Exception("production 설정 저장/재시작 미반영");
                    }
                    finally
                    {
                        Dispose(loaded);
                        loaded.Close();
                    }
                }
                finally
                {
                    foreach (Window dialog in w.OwnedWindows.ToArray())
                        dialog.Close();
                    Dispose(w);
                    w.Close();
                    FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                }
            });
            foreach (string route in new[] { "trash", "menu", "key" })
                Check("D07 production " + route + " UUID고정·한Undo·저장·오래된행/탭이탈 안전", () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "density-delete-" + route), false);
                    try
                    {
                        TabEntry untouched = w.Active;
                        Page untouchedPage = untouched.Document.Page.Clone();
                        int untouchedUndo = untouched.Document.UndoCount;
                        w.PasteRaster(new Raster(200, 160), true);
                        TabEntry owner = w.Active;
                        Document doc = owner.Document;
                        doc.Change(p =>
                        {
                            Element target = new Element
                            {
                                Kind =
                                    route == "menu" ? "line"
                                    : route == "key" ? "text"
                                    : "rectangle",
                                Text = "삭제 fixture",
                                Box = new Box(20, 30, 70, 40),
                            };
                            target.Extra["future"] = "uuid-delete";
                            p.Elements.Add(target);
                            p.Elements.Add(new Element { Kind = "ellipse", Box = new Box(100, 90, 30, 30) });
                            p.Selected = route == "key" ? target.Id : p.Elements.Last().Id;
                        });
                        w.Changed();
                        w.Show();
                        Pump();
                        Guid id = doc.Page.Elements[0].Id,
                            otherId = doc.Page.Elements[1].Id;
                        ListBoxItem row = w.GetVisualDescendants()
                            .OfType<ListBoxItem>()
                            .Single(x => x.Tag is Element e && e.Id == id);
                        Button trash = row.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(x =>
                                Avalonia.Automation.AutomationProperties.GetAutomationId(x)
                                == "element-delete-" + id.ToString("N")
                            );
                        ContextMenu menu = row.ContextMenu ?? throw new Exception("요소 목록 문맥메뉴 누락");
                        MenuItem remove = menu
                            .Items.OfType<MenuItem>()
                            .Single(x =>
                                Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "element-menu-delete"
                            );
                        ListBoxItem baseRow = w.GetVisualDescendants().OfType<ListBoxItem>().Single(x => x.Tag == null);
                        if (
                            baseRow
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Any(x =>
                                    (Avalonia.Automation.AutomationProperties.GetAutomationId(x) ?? "").StartsWith(
                                        "element-delete-",
                                        StringComparison.Ordinal
                                    )
                                )
                        )
                            throw new Exception("바탕에 요소 휴지통이 생김");
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        void PressTrash()
                        {
                            trash.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                            Pump();
                        }
                        void PressMenu()
                        {
                            remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                            Pump();
                        }
                        if (route == "trash")
                            PressTrash();
                        else if (route == "menu")
                            PressMenu();
                        else
                        {
                            w.RaiseEvent(
                                new KeyEventArgs
                                {
                                    RoutedEvent = InputElement.KeyDownEvent,
                                    Source = w.Canvas,
                                    Key = Key.Delete,
                                }
                            );
                            Pump();
                        }
                        if (
                            doc.Page.Elements.Any(x => x.Id == id)
                            || doc.Page.Elements.Count != 1
                            || doc.Page.Elements[0].Id != otherId
                            || doc.UndoCount != undo + 1
                            || doc.Page.Selected != (route == "key" ? (Guid?)null : otherId)
                        )
                            throw new Exception("대상 UUID/다른선택 보존/한Undo 실패");
                        Page deleted = doc.Page.Clone();
                        int afterUndo = doc.UndoCount;
                        PressTrash();
                        PressMenu();
                        w.DeleteElement(owner, doc, Guid.NewGuid());
                        if (!doc.Page.Same(deleted) || doc.UndoCount != afterUndo)
                            throw new Exception("삭제된 UUID/오래된 행이 다른 요소나 이력 변경");
                        string path = Path.Combine(root, "density-delete-" + route + ".pickcanvas");
                        PageStore.SaveProject(deleted, path);
                        if (!PageStore.Load(path).Same(deleted))
                            throw new Exception("삭제 후 실제 저장/재열기 실패");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("삭제 Undo가 요소/선택/추가필드 복원 못함");
                        doc.Redo();
                        if (!doc.Page.Same(deleted))
                            throw new Exception("삭제 Redo 실패");
                        doc.Undo();
                        w.Changed();
                        Pump();
                        Page restored = doc.Page.Clone();
                        int restoredUndo = doc.UndoCount,
                            restoredRedo = doc.RedoCount;
                        void AssertNoChange(string reason)
                        {
                            if (
                                !doc.Page.Same(restored)
                                || doc.UndoCount != restoredUndo
                                || doc.RedoCount != restoredRedo
                                || !untouched.Document.Page.Same(untouchedPage)
                                || untouched.Document.UndoCount != untouchedUndo
                            )
                                throw new Exception(reason + "에서 문서/이력/다른 탭 변경");
                        }
                        w.Activate(untouched);
                        PressTrash();
                        PressMenu();
                        w.DeleteElement(owner, doc, id);
                        AssertNoChange("다른 탭");
                        w.Activate(owner);
                        doc.EditingLocked = true;
                        try
                        {
                            PressTrash();
                            PressMenu();
                            w.DeleteElement(owner, doc, id);
                            AssertNoChange("EditingLocked");
                        }
                        finally
                        {
                            doc.EditingLocked = false;
                        }
                        Document replacement = new Document("교체 fixture", new Raster(17, 13));
                        try
                        {
                            owner.Document = replacement;
                            PressTrash();
                            PressMenu();
                            w.DeleteElement(owner, doc, id);
                            AssertNoChange("문서 교체");
                            if (replacement.Page.Elements.Count != 0 || replacement.UndoCount != 0)
                                throw new Exception("교체 문서 변경");
                        }
                        finally
                        {
                            owner.Document = doc;
                            replacement.Release();
                        }
                        int index = w.Entries.IndexOf(owner);
                        w.Entries.Remove(owner);
                        try
                        {
                            PressTrash();
                            PressMenu();
                            w.DeleteElement(owner, doc, id);
                            AssertNoChange("Entries 이탈");
                        }
                        finally
                        {
                            w.Entries.Insert(index, owner);
                        }
                        w.EditText(null, new Point(20, 20));
                        Pump();
                        TextBox edit = w.GetVisualDescendants().OfType<TextBox>().Single(x => x.AcceptsReturn);
                        TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                        presenter.PreeditText = "한";
                        PressTrash();
                        PressMenu();
                        w.DeleteElement(owner, doc, id);
                        AssertNoChange("미확정 IME");
                        presenter.PreeditText = "";
                        Invoke(w, "CancelText");
                        Pump();
                        followupLayouts.Add(
                            new
                            {
                                name = "D07 deletion",
                                route,
                                target = id,
                                other = otherId,
                                undoDelta = afterUndo - undo,
                                file = Path.GetFileName(path),
                                guards = new[]
                                {
                                    "removed UUID",
                                    "inactive tab",
                                    "editing locked",
                                    "replaced document",
                                    "detached owner",
                                    "preedit",
                                },
                            }
                        );
                    }
                    finally
                    {
                        Dispose(w);
                        w.Close();
                    }
                });
            foreach (string family in new[] { FontCatalog.DefaultName, validationSystemFont })
            {
                if (!FontCatalog.IsAvailable(family))
                {
                    followupLayouts.Add(
                        new
                        {
                            family,
                            status = "notRun",
                            reason = "실제 요청 글꼴 미설치; fallback 통과 금지",
                        }
                    );
                    continue;
                }
                Check("R10 실제 요청 글꼴 face·CJK glyph fallback 금지 " + family, () =>
                {
                    if (
                        !FontManager.Current.TryGetGlyphTypeface(
                            new Typeface(FontCatalog.Resolve(family)),
                            out GlyphTypeface face
                        )
                        || (
                            !String.Equals(face.FamilyName, family, StringComparison.OrdinalIgnoreCase)
                            && !String.Equals(face.TypographicFamilyName, family, StringComparison.OrdinalIgnoreCase)
                        )
                        || face.CharacterToGlyphMap.GetGlyph('한') == 0
                        || face.CharacterToGlyphMap.GetGlyph('A') == 0
                    )
                        throw new Exception("요청 글꼴의 실제 face/한글·영문 glyph를 관측하지 못함: " + family);
                    fontFaces.Add(
                        new
                        {
                            requestedFamily = family,
                            actualFamily = face.FamilyName,
                            typographicFamily = face.TypographicFamilyName,
                            hangulGlyph = face.CharacterToGlyphMap.GetGlyph('한'),
                            latinGlyph = face.CharacterToGlyphMap.GetGlyph('A'),
                            scope = "요청 face 직접 glyph 관측; 자동 fallback의 가시성을 통과로 쓰지 않음",
                        }
                    );
                });
                foreach (bool light in new[] { false, true })
                    Check("D03~06 production 밀도·고정카드 " + family + " / " + light, () =>
                    {
                        EditorWindow w = new EditorWindow(
                            Path.Combine(
                                root,
                                "density-layout-" + (family == FontCatalog.DefaultName ? 0 : 1) + "-" + light
                            ),
                            false
                        );
                        Action restoreTheme = null;
                        try
                        {
                            restoreTheme = UseTheme(w, light);
                            w.ApplyDefaultFont(family);
                            w.Height = 800;
                            w.Show();
                            Pump();
                            T Find<T>(string id)
                                where T : Control =>
                                w.GetVisualDescendants()
                                    .OfType<T>()
                                    .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id);
                            Document doc = w.Active.Document;
                            doc.Change(p =>
                            {
                                Element line = new Element { Kind = "line" };
                                line.SetLineEndpoints(new Point(20, 40), new Point(100, 40));
                                p.Elements.Add(line);
                                p.Elements.Add(
                                    new Element
                                    {
                                        Kind = "text",
                                        Text = "한글 ABC",
                                        Box = new Box(30, 70, 100, 40),
                                    }
                                );
                                p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(50, 130, 40, 30) });
                            });
                            w.Changed();
                            Pump();
                            double? cardHeight = null;
                            foreach (int width in new[] { 900, 1280 })
                            {
                                w.Width = width;
                                Pump();
                                Control toolbar = Find<Control>("tool-toolbar");
                                Grid footer = Find<Grid>("footer-row");
                                Control content = (Control)w.Content;
                                Rect bar = BoundsIn(toolbar, content),
                                    canvasView = BoundsIn(Read<ScrollViewer>(w, "scroll"), content);
                                if (
                                    Math.Abs(bar.Height - 44) > .1
                                    || Math.Abs(footer.Bounds.Height - 44) > .1
                                    || Math.Abs(bar.Center.X - canvasView.Center.X) > .5
                                    || bar.Top < canvasView.Bottom - .1
                                    || bar.Left < canvasView.Left
                                    || bar.Right > canvasView.Right
                                )
                                    throw new Exception(
                                        "D04/05 하단 도구모음44/가운데/캔버스 가림/푸터44 위반: "
                                            + bar
                                            + " / "
                                            + canvasView
                                            + " / "
                                            + footer.Bounds
                                    );
                                foreach (
                                    string tool in new[]
                                    {
                                        "move",
                                        "select",
                                        "brush",
                                        "highlighter",
                                        "eraser",
                                        "text",
                                        "line",
                                        "rectangle",
                                        "ellipse",
                                        "arrow",
                                    }
                                )
                                {
                                    Button button = Find<Button>("tool-" + tool);
                                    if (
                                        Math.Abs(button.Bounds.Width - 30) > .1
                                        || Math.Abs(button.Bounds.Height - 30) > .1
                                        || button.HorizontalContentAlignment
                                            != Avalonia.Layout.HorizontalAlignment.Center
                                        || button.VerticalContentAlignment != Avalonia.Layout.VerticalAlignment.Center
                                    )
                                        throw new Exception("D04 정사각30/중앙 위반: " + tool + " / " + button.Bounds);
                                    doc.Page.Selected = null;
                                    Invoke(w, "SelectTool", tool);
                                    Pump();
                                    Border options = Find<Border>("tool-options");
                                    Control wrap = options.Child;
                                    double needed = Math.Max(
                                        42,
                                        wrap.DesiredSize.Height
                                            + options.Padding.Top
                                            + options.Padding.Bottom
                                            + options.BorderThickness.Top
                                            + options.BorderThickness.Bottom
                                    );
                                    if (Math.Abs(options.Bounds.Height - needed) > .6)
                                        throw new Exception(
                                            "D03 옵션 최소필요높이 위반: "
                                                + tool
                                                + " / "
                                                + width
                                                + " actual="
                                                + options.Bounds.Height
                                                + " needed="
                                                + needed
                                        );
                                    followupLayouts.Add(
                                        new
                                        {
                                            name = "D03 options",
                                            family,
                                            light,
                                            width,
                                            tool,
                                            height = options.Bounds.Height,
                                            needed,
                                            geometry = InspectPopup(options, "D03 options", false),
                                        }
                                    );
                                }
                                foreach (
                                    Guid? id in new Guid?[] { null }.Concat(doc.Page.Elements.Select(x => (Guid?)x.Id))
                                )
                                {
                                    doc.Page.Selected = id;
                                    w.RefreshInfo();
                                    Pump();
                                    Control card = Find<Control>("selection-info-card");
                                    if (cardHeight.HasValue && Math.Abs(card.Bounds.Height - cardHeight.Value) > .1)
                                        throw new Exception(
                                            "D06 선택 카드 높이가 선택/글꼴/창너비에 따라 바뀜: "
                                                + id
                                                + " / "
                                                + cardHeight
                                                + " -> "
                                                + card.Bounds.Height
                                        );
                                    cardHeight = card.Bounds.Height;
                                    InspectPopup(card, "D06 selection card");
                                    followupLayouts.Add(
                                        new
                                        {
                                            name = "D06 card",
                                            family,
                                            light,
                                            width,
                                            selection = id,
                                            height = card.Bounds.Height,
                                        }
                                    );
                                }
                                foreach (
                                    Control child in footer.Children.SelectMany(x =>
                                        x is Panel panel ? panel.Children.Cast<Control>() : new[] { x }
                                    )
                                )
                                {
                                    Rect rendered = BoundsIn(child, footer),
                                        bounds = rendered;
                                    if (child.RenderTransform is TranslateTransform shift)
                                        bounds = new Rect(
                                            bounds.X - shift.X,
                                            bounds.Y - shift.Y,
                                            bounds.Width,
                                            bounds.Height
                                        );
                                    followupLayouts.Add(
                                        new
                                        {
                                            name = "D05 footer layout",
                                            family,
                                            light,
                                            width,
                                            control = child.GetType().Name,
                                            layout = bounds.ToString(),
                                            rendered = rendered.ToString(),
                                            height = footer.Bounds.Height,
                                            layoutCenterDelta = bounds.Center.Y - footer.Bounds.Height / 2,
                                            scope = "배치 여백은 광학 TranslateTransform 전 linebox; 실제 잉크는 D02 raster와 기존 R03 검사",
                                        }
                                    );
                                    if (
                                        Math.Abs(bounds.Top - (footer.Bounds.Height - bounds.Bottom)) > .5
                                        || bounds.Top < -.5
                                        || bounds.Bottom > footer.Bounds.Height + .5
                                    )
                                        throw new Exception(
                                            "D05 footer layout 상하여백 비대칭/clip: " + bounds + " / " + footer.Bounds
                                        );
                                }
                                Render(
                                    (Control)w.Content,
                                    "density-layout-"
                                        + (family == FontCatalog.DefaultName ? 0 : 1)
                                        + "-"
                                        + light
                                        + "-"
                                        + width
                                );
                            }
                        }
                        finally
                        {
                            restoreTheme?.Invoke();
                            Dispose(w);
                            w.Close();
                            FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                        }
                    });
                foreach (bool light in new[] { false, true })
                    Check("D02 production 실제 줌 잉크·명령 " + family + " / " + light, () =>
                    {
                        EditorWindow w = new EditorWindow(
                            Path.Combine(
                                root,
                                "density-ink-" + (family == FontCatalog.DefaultName ? 0 : 1) + "-" + light
                            ),
                            false
                        );
                        Action restoreTheme = null;
                        try
                        {
                            restoreTheme = UseTheme(w, light);
                            w.ApplyDefaultFont(family);
                            w.Show();
                            Pump();
                            List<string> inkErrors = new List<string>();
                            foreach (
                                string id in new[]
                                {
                                    "footer-zoom-out",
                                    "footer-zoom-in",
                                    "footer-zoom-100",
                                    "footer-zoom-fit",
                                }
                            )
                            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                                try
                                {
                                    Button button = w.GetVisualDescendants()
                                        .OfType<Button>()
                                        .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id);
                                    InspectInk(
                                        button,
                                        scale,
                                        "density-ink-"
                                            + (family == FontCatalog.DefaultName ? 0 : 1)
                                            + "-"
                                            + light
                                            + "-"
                                            + id
                                            + "-"
                                            + (int)(scale * 100)
                                    );
                                }
                                catch (Exception error)
                                {
                                    inkErrors.Add(error.Message);
                                }
                            foreach (double zoom in new[] { .05, 16.0 })
                            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                                try
                                {
                                    Invoke(w, "SetZoom", zoom);
                                    Pump();
                                    Button button = w.GetVisualDescendants()
                                        .OfType<Button>()
                                        .Single(x =>
                                            Avalonia.Automation.AutomationProperties.GetAutomationId(x)
                                            == "footer-zoom-100"
                                        );
                                    InspectInk(
                                        button,
                                        scale,
                                        "density-dynamic-"
                                            + (family == FontCatalog.DefaultName ? 0 : 1)
                                            + "-"
                                            + light
                                            + "-"
                                            + (int)(zoom * 100)
                                            + "-"
                                            + (int)(scale * 100)
                                    );
                                }
                                catch (Exception error)
                                {
                                    inkErrors.Add(error.Message);
                                }
                            w.Canvas.Zoom = 1;
                            w.Canvas.Refresh(true);
                            Click(w, "footer-zoom-in");
                            if (Math.Abs(w.Canvas.Zoom - 1.25) > 1e-9)
                                throw new Exception("D02 실제 확대 명령 실패");
                            Click(w, "footer-zoom-out");
                            if (Math.Abs(w.Canvas.Zoom - 1) > 1e-9)
                                throw new Exception("D02 실제 축소 명령 실패");
                            w.Canvas.Zoom = 2;
                            Click(w, "footer-zoom-100");
                            if (w.Canvas.Zoom != 1)
                                throw new Exception("D02 실제100%명령 실패");
                            if (inkErrors.Count > 0)
                                throw new Exception(String.Join("\n", inkErrors));
                        }
                        finally
                        {
                            restoreTheme?.Invoke();
                            Dispose(w);
                            w.Close();
                            FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                        }
                    });
                Check("R03/R10 footer 실제 내용중심·production Font/Theme " + family, () =>
                {
                    EditorWindow w = new EditorWindow(
                        Path.Combine(root, "r03-r10-" + (family == FontCatalog.DefaultName ? 0 : 1)),
                        false
                    );
                    Avalonia.Styling.ThemeVariant originalTheme = Application.Current.RequestedThemeVariant,
                        originalWindowTheme = w.RequestedThemeVariant;
                    bool originalLight = Skin.IsLight;
                    try
                    {
                        w.ApplyDefaultFont(family);
                        w.Show();
                        Pump();
                        foreach (int width in new[] { 900, 1280 })
                        {
                            w.Width = width;
                            Pump();
                            Grid footer = w.GetVisualDescendants()
                                .OfType<Grid>()
                                .Single(x =>
                                    Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "footer-row"
                                );
                            double center = footer.Bounds.Height / 2;
                            Control[] children = footer
                                .Children.SelectMany(x => x is Panel p ? p.Children.Cast<Control>() : new[] { x })
                                .ToArray();
                            foreach (Control child in children)
                            {
                                Rect bounds = BoundsIn(child, footer);
                                if (
                                    Math.Abs(bounds.Center.Y - center) > 3
                                    || bounds.Top < -.5
                                    || bounds.Bottom > footer.Bounds.Height + .5
                                )
                                    throw new Exception(
                                        "footer 실제 내용 중심/여백 불균형: "
                                            + child.GetType().Name
                                            + " / "
                                            + bounds
                                            + " footer "
                                            + footer.Bounds
                                    );
                                foreach (TextBlock label in child.GetVisualDescendants().OfType<TextBlock>())
                                {
                                    Rect text = BoundsIn(label, footer);
                                    if (Math.Abs(text.Center.Y - center) > 3)
                                        throw new Exception(
                                            "footer 버튼 내부 glyph 배치 중심 불균형: " + label.Text + " / " + text
                                        );
                                }
                            }
                            followupLayouts.Add(
                                new
                                {
                                    family,
                                    width,
                                    footer = footer.Bounds.ToString(),
                                    children = children.Select(x => BoundsIn(x, footer).ToString()).ToArray(),
                                }
                            );
                        }
                        FontPicker picker = Read<FontPicker>(w, "fonts");
                        picker.OpenList();
                        Pump();
                        Control fontPanel = (Control)
                            Read<object>(picker, "flyout")
                                .GetType()
                                .GetProperty("Content")
                                .GetValue(Read<object>(picker, "flyout"));
                        Control fontRoot = fontPanel.GetVisualAncestors().OfType<Control>().LastOrDefault()
                            ?? throw new Exception("실제 Font popup root 없음");
                        if (picker.ItemCount < 1)
                            throw new Exception("실제 설치 Font 목록 없음");
                        followupLayouts.Add(InspectPopup(fontRoot, "R10 Font", false));
                        Render(fontRoot, "followup-font-list-" + (family == FontCatalog.DefaultName ? 0 : 1));
                        picker.Search("PickCanvas no matching font fixture 394705");
                        Pump();
                        if (picker.ItemCount != 0)
                            throw new Exception("글꼴 빈검색 결과 오류");
                        Render(fontRoot, "followup-font-empty-" + (family == FontCatalog.DefaultName ? 0 : 1));
                        picker.CloseList();
                        Pump();
                        foreach (string choice in new[] { "라이트", "다크", "시스템 설정" })
                        {
                            ContextMenu menu = w.BuildThemeMenu();
                            menu.Open(w);
                            Pump();
                            MenuItem[] items = menu.Items.OfType<MenuItem>().ToArray();
                            if (items.Length != 3 || !items.Any(x => Equals(x.Header, choice)))
                                throw new Exception("production Theme 항목 누락");
                            Control menuRoot = menu.GetVisualAncestors().OfType<Control>().LastOrDefault()
                                ?? throw new Exception("실제 Theme popup root 없음");
                            foreach (MenuItem item in items)
                            {
                                Rect bounds = BoundsIn(item, menuRoot);
                                if (
                                    bounds.Width <= 0
                                    || bounds.Height <= 0
                                    || bounds.Top < -.5
                                    || bounds.Left < -.5
                                    || bounds.Right > menuRoot.Bounds.Width + .5
                                    || bounds.Bottom > menuRoot.Bounds.Height + .5
                                )
                                    throw new Exception("Theme 실제 항목 clipping: " + item.Header + " / " + bounds);
                            }
                            Render(
                                menuRoot,
                                "followup-theme-"
                                    + Array.IndexOf(new[] { "라이트", "다크", "시스템 설정" }, choice)
                                    + "-"
                                    + (family == FontCatalog.DefaultName ? 0 : 1)
                            );
                            items
                                .Single(x => Equals(x.Header, choice))
                                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                            menu.Close();
                            Pump();
                            Avalonia.Styling.ThemeVariant expected =
                                choice == "라이트" ? Avalonia.Styling.ThemeVariant.Light
                                : choice == "다크" ? Avalonia.Styling.ThemeVariant.Dark
                                : Avalonia.Styling.ThemeVariant.Default;
                            if (w.RequestedThemeVariant != expected)
                                throw new Exception("실제 Theme 선택 미반영");
                        }
                    }
                    finally
                    {
                        Read<FontPicker>(w, "fonts").CloseList();
                        Application.Current.RequestedThemeVariant = originalTheme;
                        w.RequestedThemeVariant = originalWindowTheme;
                        Skin.SetLight(originalLight);
                        Dispose(w);
                        w.Close();
                        FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                    }
                });
                foreach (bool background in new[] { false, true })
                foreach (bool light in new[] { false, true })
                    Check(
                        "R07 두 production palette 실제 track/thumb/label/value "
                            + background
                            + " / "
                            + family
                            + " / "
                            + light,
                        () =>
                        {
                            EditorWindow w = new EditorWindow(
                                Path.Combine(
                                    root,
                                    "r07-"
                                        + background
                                        + "-"
                                        + light
                                        + "-"
                                        + (family == FontCatalog.DefaultName ? 0 : 1)
                                ),
                                false
                            );
                            Action restoreTheme = null;
                            try
                            {
                                restoreTheme = UseTheme(w, light);
                                w.ApplyDefaultFont(family);
                                w.Active.Document.Change(p =>
                                {
                                    Element text = new Element
                                    {
                                        Kind = "text",
                                        Text = "팔레트 fixture",
                                        Box = new Box(30, 30, 140, 60),
                                    };
                                    p.Elements.Add(text);
                                    p.Selected = text.Id;
                                });
                                w.Changed();
                                w.Show();
                                Pump();
                                Click(w, background ? "text-background-button" : "color-button");
                                ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                                Control panel = (Control)
                                    Read<object>(palette, "flyout")
                                        .GetType()
                                        .GetProperty("Content")
                                        .GetValue(Read<object>(palette, "flyout"));
                                Control popup = panel.GetVisualAncestors().OfType<Control>().LastOrDefault()
                                    ?? throw new Exception("실제 popup root 없음");
                                Control[] controls = panel.GetVisualDescendants().OfType<Control>().ToArray();
                                Button[] swatches = controls
                                    .OfType<Button>()
                                    .Where(x =>
                                        (Avalonia.Automation.AutomationProperties.GetAutomationId(x) ?? "").StartsWith(
                                            "color-swatch-",
                                            StringComparison.Ordinal
                                        )
                                    )
                                    .ToArray();
                                if (swatches.Length != 40)
                                    throw new Exception("실제40색 누락");
                                foreach (
                                    string id in new[]
                                    {
                                        "color-hex",
                                        "color-old",
                                        "color-new",
                                        "color-cancel",
                                        "color-apply",
                                    }
                                )
                                    if (
                                        !controls.Any(x =>
                                            Avalonia.Automation.AutomationProperties.GetAutomationId(x) == id
                                        )
                                    )
                                        throw new Exception("palette 내부 항목 누락: " + id);
                                foreach (Slider slider in controls.OfType<Slider>())
                                foreach (
                                    double value in new[]
                                    {
                                        slider.Minimum,
                                        (slider.Minimum + slider.Maximum) / 2,
                                        slider.Maximum,
                                    }
                                )
                                {
                                    slider.Value = value;
                                    Pump();
                                    object geometry = InspectSlider(slider, "R07 palette");
                                    if (slider.Orientation == Avalonia.Layout.Orientation.Vertical)
                                    {
                                        TextBlock label = Read<TextBlock>(palette, "hueText");
                                        Grid column = label.GetVisualAncestors().OfType<Grid>().First();
                                        Rect text = BoundsIn(label, column),
                                            axis = BoundsIn(slider, column);
                                        if (
                                            text.Top < axis.Bottom - .5
                                            || text.Bottom > column.Bounds.Height + .5
                                            || text.Left < -.5
                                            || text.Right > column.Bounds.Width + .5
                                        )
                                            throw new Exception("세로 색조 값 label clipping: " + text);
                                        followupLayouts.Add(
                                            new
                                            {
                                                family,
                                                light,
                                                background,
                                                geometry,
                                                label = label.Text,
                                                bounds = text.ToString(),
                                            }
                                        );
                                    }
                                    else
                                    {
                                        Grid row = slider.GetVisualAncestors().OfType<Grid>().First();
                                        TextBlock[] labels = row.Children.OfType<TextBlock>().ToArray();
                                        if (labels.Length != 2)
                                            throw new Exception("Slider label/value 실제 행 누락");
                                        double center = BoundsIn(slider, row).Center.Y;
                                        foreach (TextBlock label in labels)
                                        {
                                            Rect text = BoundsIn(label, row);
                                            if (
                                                Math.Abs(text.Center.Y - center) > 3
                                                || text.Top < -.5
                                                || text.Bottom > row.Bounds.Height + .5
                                            )
                                                throw new Exception(
                                                    "Slider 실제 label/value중심/clip: "
                                                        + label.Text
                                                        + " / "
                                                        + text
                                                        + " axis "
                                                        + center
                                                );
                                        }
                                        followupLayouts.Add(
                                            new
                                            {
                                                family,
                                                light,
                                                background,
                                                geometry,
                                                labels = labels
                                                    .Select(x => new { x.Text, bounds = BoundsIn(x, row).ToString() })
                                                    .ToArray(),
                                            }
                                        );
                                    }
                                }
                                Slider hue = controls
                                    .OfType<Slider>()
                                    .Single(x =>
                                        Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-hue"
                                    );
                                hue.Focus();
                                double old = hue.Value;
                                hue.RaiseEvent(
                                    new KeyEventArgs
                                    {
                                        RoutedEvent = InputElement.KeyDownEvent,
                                        Source = hue,
                                        Key = Key.Up,
                                    }
                                );
                                Pump();
                                if (hue.Value >= old)
                                    throw new Exception("Slider 실제 키보드 값이 변하지 않음");
                                foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                                {
                                    string file =
                                        "followup-palette-"
                                        + (background ? "background" : "foreground")
                                        + "-"
                                        + (family == FontCatalog.DefaultName ? 0 : 1)
                                        + "-"
                                        + (light ? "light" : "dark")
                                        + "-"
                                        + (int)(scale * 100);
                                    Render(popup, file, scale);
                                    followupLayouts.Add(
                                        new
                                        {
                                            family,
                                            background,
                                            light,
                                            scale,
                                            file = file + ".png",
                                            geometry = InspectPopup(popup, "R07 palette"),
                                        }
                                    );
                                }
                                palette.Close(true);
                                Pump();
                            }
                            finally
                            {
                                Read<ColorFlyout>(w, "colorFlyout").Close(true);
                                restoreTheme?.Invoke();
                                Dispose(w);
                                w.Close();
                                FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                            }
                        }
                    );
                foreach (bool light in new[] { false, true })
                foreach (
                    string popupName in new[]
                    {
                        "Help",
                        "Settings",
                        "SizeDialog",
                        "NewImage",
                        "Prompt",
                        "Message",
                        "Unsaved",
                        "Compatibility",
                        "Error",
                        "ExportQuality",
                        "ExportWebp",
                    }
                )
                    Check(
                        "R01/R02/R10 production 팝업 내부 "
                            + popupName
                            + " / "
                            + family
                            + " / "
                            + (light ? "light" : "dark"),
                        () =>
                        {
                            EditorWindow w = new EditorWindow(
                                Path.Combine(
                                    root,
                                    "r10-"
                                        + popupName
                                        + "-"
                                        + (light ? 1 : 0)
                                        + "-"
                                        + (family == FontCatalog.DefaultName ? 0 : 1)
                                ),
                                false
                            );
                            Action restoreTheme = null;
                            try
                            {
                                restoreTheme = UseTheme(w, light);
                                w.ApplyDefaultFont(family);
                                w.Show();
                                Pump();
                                object task;
                                switch (popupName)
                                {
                                    case "ExportQuality":
                                    case "ExportWebp":
                                        task = Invoke(w, "ExportQuality", popupName == "ExportWebp");
                                        break;
                                    case "SizeDialog":
                                        task = Invoke(w, "SizeDialog", "캔버스 크기", 640, 480, false);
                                        break;
                                    case "Prompt":
                                        task = Invoke(
                                            w,
                                            "Prompt",
                                            "탭 이름 변경",
                                            String.Concat(Enumerable.Repeat("긴 한글 이름 ABC ", 12))
                                        );
                                        break;
                                    case "Message":
                                        task = w.Message(
                                            "긴 안내 fixture",
                                            String.Join(
                                                "\n",
                                                Enumerable.Repeat(
                                                    "한글 안내와 긴 경로 C:/fixture/generated/example.pickcanvas · 원본은 보존됩니다.",
                                                    16
                                                )
                                            ),
                                            new[] { "첫 번째 선택", "두 번째 선택", "취소" }
                                        );
                                        break;
                                    case "Unsaved":
                                        w.Active.Document.Change(p => p.Base.Data[0] = 17);
                                        task = w.CloseEntries(new[] { w.Active });
                                        break;
                                    case "Compatibility":
                                        w.Active.Document.Change(p =>
                                            p.Elements.Add(
                                                new Element
                                                {
                                                    Kind = "rectangle",
                                                    Box = new Box(20, 20, 30, 30),
                                                    Ink = new Ink(1, 0, 0) { A = .5 },
                                                }
                                            )
                                        );
                                        task = w.Save(w.Active, true);
                                        break;
                                    case "Error":
                                        w.ShowError(
                                            new InvalidDataException(
                                                String.Join(
                                                    "\n",
                                                    Enumerable.Repeat(
                                                        "자체 fixture 오류: 한글 ABC 경로와 저장 실패 설명입니다.",
                                                        16
                                                    )
                                                )
                                            )
                                        );
                                        task = null;
                                        break;
                                    default:
                                        task = Invoke(w, popupName);
                                        break;
                                }
                                Pump();
                                Window dialog = w.OwnedWindows.Single();
                                Control content = (Control)dialog.Content;
                                if (popupName == "Help")
                                {
                                    string text = String
                                        .Concat(content.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text))
                                        .Replace(" ", "");
                                    if (OperatingSystem.IsWindows() && (text.Contains("⌘") || text.Contains("Command")))
                                        throw new Exception("Windows 도움말 Mac 키 표기 누수");
                                    foreach (
                                        string key in new[]
                                        {
                                            "Ctrl+N",
                                            "Ctrl+O",
                                            "Ctrl+V",
                                            "Ctrl+Shift+V",
                                            "Ctrl+S",
                                            "Ctrl+Shift+S",
                                            "Ctrl+Z",
                                            "Ctrl+W",
                                            "Ctrl+Enter",
                                        }
                                    )
                                        if (OperatingSystem.IsWindows() && !text.Contains(key))
                                            throw new Exception("완전한 도움말 조합 누락: " + key);
                                }
                                foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                                {
                                    string file =
                                        "followup-"
                                        + popupName
                                        + "-"
                                        + (family == FontCatalog.DefaultName ? 0 : 1)
                                        + "-"
                                        + (light ? "light" : "dark")
                                        + "-"
                                        + (int)(scale * 100);
                                    Render(dialog, file, scale);
                                    followupLayouts.Add(
                                        new
                                        {
                                            family,
                                            light,
                                            popupName,
                                            scale,
                                            file = file + ".png",
                                            geometry = InspectPopup(content, popupName),
                                        }
                                    );
                                }
                                dialog.Close();
                                Pump();
                                if (task is System.Threading.Tasks.Task pending && !pending.IsCompleted)
                                    throw new Exception(popupName + " 닫은 뒤 modal 작업 미완료");
                            }
                            finally
                            {
                                foreach (Window dialog in w.OwnedWindows.ToArray())
                                    dialog.Close();
                                restoreTheme?.Invoke();
                                Dispose(w);
                                w.Close();
                                FontCatalog.DefaultTextName = FontCatalog.DefaultName;
                            }
                        }
                    );
            }
            Check("L01 신규 텍스트 즉시 목록·입력행 유지·모델 격리·Esc·목록 클릭 확정 한Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-text-new"), false);
                try
                {
                    w.PasteRaster(new Raster(320, 240), true);
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Show();
                    Pump();
                    w.Canvas.Tool = "text";
                    w.EditText(null, new Point(30, 30));
                    Pump();
                    ListBox list = Read<ListBox>(w, "elements");
                    ListBoxItem[] Rows() => list.ItemsSource.Cast<ListBoxItem>().ToArray();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    ListBoxItem draft = Rows().Last();
                    Guid id = ((Element)draft.Tag).Id;
                    TextBlock label = ((Grid)draft.Content).Children.OfType<TextBlock>().Single();
                    if (
                        Rows().Length != 2
                        || !label.Text.Contains("입력 중")
                        || doc.Page.Elements.Count != 0
                        || doc.UndoCount != undo
                        || Read<TextBlock>(w, "count").Text != "문서 요소 · 1개"
                    )
                        throw new Exception("입력 전 초안 행·개수·모델 격리 실패");
                    edit.Text = "한글 ABC";
                    Pump();
                    if (
                        !ReferenceEquals(draft, Rows().Last())
                        || !label.Text.Contains("한글 ABC")
                        || !doc.Page.Same(before)
                    )
                        throw new Exception("입력중 라벨 즉시갱신/행교체/원본 불변 실패");
                    doc.Page.Validate();
                    Render((Control)w.Content, "live-text-draft");
                    edit.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Source = edit,
                            Key = Key.Escape,
                        }
                    );
                    Pump();
                    if (Rows().Length != 1 || !doc.Page.Same(before) || doc.UndoCount != undo)
                        throw new Exception("Esc 초안 목록·이력 복원 실패");
                    w.DeleteElement(w.Active, doc, id);
                    if (!doc.Page.Same(before))
                        throw new Exception("취소한 초안의 오래된 삭제가 문서 변경");
                    w.EditText(null, new Point(30, 30));
                    Pump();
                    edit = Read<TextBox>(w, "textEditor");
                    edit.Text = "목록 확정";
                    Pump();
                    Point? click = Rows()[0].TranslatePoint(new Point(14, 17), w);
                    if (!click.HasValue)
                        throw new Exception("목록 실제 클릭 좌표 누락");
                    Avalonia.Headless.HeadlessWindowExtensions.MouseMove(
                        w,
                        click.Value,
                        Avalonia.Input.RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                        w,
                        click.Value,
                        MouseButton.Left,
                        Avalonia.Input.RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                        w,
                        click.Value,
                        MouseButton.Left,
                        Avalonia.Input.RawInputModifiers.None
                    );
                    Pump();
                    if (
                        w.EditingTextElementId != null
                        || doc.Page.Elements.Single().Text != "목록 확정"
                        || doc.UndoCount != undo + 1
                        || doc.Page.Selected.HasValue
                    )
                        throw new Exception("내부 포인터 바탕 행 클릭이 한 번 확정·바탕 선택 실패");
                    doc.Undo();
                    if (!doc.Page.Same(before))
                        throw new Exception("입력 확정 한Undo 원본 복원 실패");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("L01 기존 텍스트 live행 대체·스타일 보존·IME 목록/삭제 차단·초안 삭제", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-text-existing"), false);
                try
                {
                    w.PasteRaster(new Raster(320, 240), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "text",
                            Text = "원래",
                            Box = new Box(30, 30, 150, 60),
                            FontSize = 24,
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Show();
                    Pump();
                    w.EditText(doc.Page.Elements[0], new Point(30, 30));
                    Pump();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    edit.Text = "입력 중 새 내용";
                    Invoke(w, "ToggleStyle", "B");
                    w.RefreshInfo();
                    Pump();
                    ListBox list = Read<ListBox>(w, "elements");
                    ListBoxItem[] rows = list.ItemsSource.Cast<ListBoxItem>().ToArray();
                    if (
                        rows.Length != 2
                        || !((Grid)rows[1].Content).Children.OfType<TextBlock>().Single().Text.Contains("새 내용")
                        || edit.FontWeight != FontWeight.Bold
                        || !doc.Page.Same(before)
                    )
                        throw new Exception("기존행 live대체/입력스타일 보존 실패");
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    presenter.PreeditText = "한";
                    list.SelectedItem = rows[0];
                    Pump();
                    w.DeleteElement(w.Active, doc, before.Elements[0].Id);
                    if (
                        !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || w.EditingTextElementId != before.Elements[0].Id
                    )
                        throw new Exception("IME 중 목록 선택·삭제 누수");
                    presenter.PreeditText = "";
                    Invoke(w, "CancelText");
                    Pump();
                    if (!doc.Page.Same(before))
                        throw new Exception("기존 입력 취소가 모델 변경");
                    w.EditText(null, new Point(200, 120));
                    Pump();
                    Guid id = w.EditingTextElementId.Value;
                    edit = Read<TextBox>(w, "textEditor");
                    edit.Text = "미확정 삭제";
                    Pump();
                    w.DeleteElement(w.Active, doc, id);
                    Pump();
                    if (
                        w.EditingTextElementId != null
                        || !doc.Page.Same(before)
                        || doc.UndoCount != undo
                        || list.ItemsSource.Cast<ListBoxItem>().Count() != 2
                    )
                        throw new Exception("새 초안 삭제가 생성/삭제 이력을 남기거나 목록 잔존");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            foreach (
                string tool in new[]
                {
                    "move",
                    "select",
                    "brush",
                    "highlighter",
                    "eraser",
                    "text",
                    "line",
                    "rectangle",
                    "ellipse",
                    "arrow",
                }
            )
                Check("L02 모든 도구 선택 프레임 이동·크기·끝점·커서·한Undo " + tool, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "live-frame-" + tool), false);
                    try
                    {
                        w.PasteRaster(new Raster(320, 240), true);
                        Document doc = w.Active.Document;
                        doc.Change(p =>
                        {
                            Element e = new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(40, 40, 100, 80),
                                Clip = new Box(50, 50, 80, 60),
                            };
                            p.Elements.Add(e);
                            p.Selected = e.Id;
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        var hover = typeof(CanvasView).GetMethod(
                            "UpdateCursor",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                        );
                        w.Canvas.Tool = tool;
                        hover.Invoke(w.Canvas, new object[] { new Point(140, 120) });
                        if (w.Canvas.CurrentCursorType != StandardCursorType.TopLeftCorner)
                            throw new Exception("도구별 resize 커서 누락");
                        w.Canvas.FixtureGesture(
                            tool,
                            new Point(140, 120),
                            new Point(160, 140),
                            KeyModifiers.Control | KeyModifiers.Shift
                        );
                        if (
                            !doc.Page.Elements[0].Box.Same(new Box(40, 40, 120, 100))
                            || doc.UndoCount != undo + 1
                            || w.Canvas.Tool != tool
                            || doc.Page.W != 320
                        )
                            throw new Exception("도구별 resize가 새 도형 생성/바탕 변경/도구 변경");
                        doc.Undo();
                        hover.Invoke(w.Canvas, new object[] { new Point(70, 50) });
                        if (w.Canvas.CurrentCursorType != StandardCursorType.Hand)
                            throw new Exception("보이는 clip 테두리 이동 커서 누락");
                        w.Canvas.FixtureGesture(tool, new Point(70, 50), new Point(85, 60), KeyModifiers.Control);
                        if (
                            !doc.Page.Elements[0].Box.Same(new Box(55, 50, 100, 80))
                            || !doc.Page.Elements[0].Clip.Same(new Box(65, 60, 80, 60))
                            || doc.UndoCount != undo + 1
                            || w.Canvas.Tool != tool
                        )
                            throw new Exception("도구별 테두리 이동/clip/한Undo 실패");
                        doc.Undo();
                        w.Canvas.FixtureBegin(tool, new Point(140, 120));
                        w.Canvas.FixtureMove(new Point(160, 140));
                        w.Canvas.Cancel();
                        if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("도구별 resize 취소 복원 실패");
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element line = new Element { Kind = "arrow" };
                            line.SetLineEndpoints(new Point(40, 40), new Point(140, 100));
                            p.Elements.Add(line);
                            p.Selected = line.Id;
                        });
                        before = doc.Page.Clone();
                        undo = doc.UndoCount;
                        w.Canvas.FixtureGesture(tool, new Point(140, 100), new Point(155, 125), KeyModifiers.Control);
                        if (
                            doc.Page.Elements.Single().LineEndpoints()[1] != new Point(155, 125)
                            || doc.UndoCount != undo + 1
                            || w.Canvas.Tool != tool
                        )
                            throw new Exception("도구별 선 끝점 수정 실패");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("끝점 Undo 실패");
                    }
                    finally
                    {
                        Dispose(w);
                    }
                });
            Check("L02 도구 안쪽 생성·그리기 보존과 저배율 작은 요소 프레임", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-frame-interior"), false);
                try
                {
                    w.PasteRaster(new Raster(320, 240), true);
                    Document doc = w.Active.Document;
                    foreach (
                        string tool in new[]
                        {
                            "brush",
                            "highlighter",
                            "eraser",
                            "select",
                            "rectangle",
                            "ellipse",
                            "line",
                            "arrow",
                            "text",
                        }
                    )
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element e = new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(40, 40, 100, 100),
                                Ink = new Ink(1, 0, 0),
                            };
                            p.Elements.Add(e);
                            p.Selected = e.Id;
                        });
                        Element original = doc.Page.Elements[0].Clone();
                        int undo = doc.UndoCount;
                        w.Canvas.FixtureGesture(tool, new Point(80, 80), new Point(100, 100), KeyModifiers.Control);
                        if (tool == "text")
                        {
                            if (w.EditingTextElementId == null)
                                throw new Exception("텍스트 안쪽 생성 가로챔");
                            Invoke(w, "CancelText");
                        }
                        else if (tool == "select")
                        {
                            if (doc.Page.Selection == null || doc.UndoCount != undo)
                                throw new Exception("픽셀 선택 안쪽 가로챔");
                        }
                        else if (tool != "eraser" && (doc.Page.Elements.Count != 2 || doc.UndoCount != undo + 1))
                            throw new Exception("안쪽 생성/획 누락: " + tool);
                        if (!doc.Page.Elements[0].Box.Same(original.Box))
                            throw new Exception("안쪽 도구가 기존 요소를 이동/resize: " + tool);
                    }
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element e = new Element { Kind = "rectangle", Box = new Box(40, 40, 12, 12) };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    w.Canvas.Zoom = .25;
                    w.Canvas.FixtureGesture("brush", new Point(46, 46), new Point(47, 47), KeyModifiers.Control);
                    if (doc.Page.Elements.Count != 2 || !doc.Page.Elements[0].Box.Same(new Box(40, 40, 12, 12)))
                        throw new Exception("저배율 작은 요소 내부를 손잡이가 전부 가로챔");
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("L02 캔버스 겹침 경계·Alt·최상단 선택·잠금 커서", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-canvas-overlap"), false);
                try
                {
                    w.PasteRaster(new Raster(320, 240), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element e = new Element
                        {
                            Kind = "image",
                            Box = new Box(0, 0, 320, 240),
                            Raster = new Raster(1, 1),
                        };
                        p.Elements.Add(e);
                        p.Selected = e.Id;
                    });
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureGesture(
                        "rectangle",
                        new Point(320, 120),
                        new Point(340, 120),
                        KeyModifiers.Control
                    );
                    if (doc.Page.W != 320 || doc.Page.Elements[0].Box.W != 340 || doc.UndoCount != undo + 1)
                        throw new Exception("겹친 정확한 핸들의 선택 요소 우선 실패");
                    doc.Undo();
                    foreach (
                        var step in new[]
                        {
                            (new Point(321, 120), new Point(341, 120), KeyModifiers.Control),
                            (new Point(320, 120), new Point(340, 120), KeyModifiers.Control | KeyModifiers.Alt),
                        }
                    )
                    {
                        w.Canvas.FixtureGesture("rectangle", step.Item1, step.Item2, step.Item3);
                        if (doc.Page.W != 340 || doc.Page.Elements[0].Box.W != 320 || doc.UndoCount != undo + 1)
                            throw new Exception("바깥 경계/Alt 캔버스 접근 실패");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("캔버스 겹침 조절 Undo 실패");
                    }
                    doc.Change(p =>
                    {
                        p.Elements.Clear();
                        Element bottom = new Element { Kind = "rectangle", Box = new Box(40, 40, 100, 80) };
                        p.Elements.Add(bottom);
                        p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(70, 30, 40, 40) });
                        p.Selected = bottom.Id;
                    });
                    w.Canvas.FixtureGesture("move", new Point(75, 40), new Point(85, 50), KeyModifiers.Control);
                    if (
                        !doc.Page.Elements[0].Box.Same(new Box(40, 40, 100, 80))
                        || !doc.Page.Elements[1].Box.Same(new Box(80, 40, 40, 40))
                    )
                        throw new Exception("아래 선택 요소 프레임이 위 요소 이동을 가로챔");
                    before = doc.Page.Clone();
                    undo = doc.UndoCount;
                    doc.EditingLocked = true;
                    try
                    {
                        typeof(CanvasView)
                            .GetMethod(
                                "UpdateCursor",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                            )
                            .Invoke(w.Canvas, new object[] { new Point(120, 80) });
                        w.Canvas.FixtureGesture("text", new Point(120, 80), new Point(140, 100), KeyModifiers.Control);
                        if (
                            w.Canvas.CurrentCursorType != StandardCursorType.No
                            || !doc.Page.Same(before)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("잠금 중 조절/커서 누수");
                    }
                    finally
                    {
                        doc.EditingLocked = false;
                    }
                }
                finally
                {
                    Dispose(w);
                }
            });
            Check("L01 긴 입력 목록 라벨 제한·원문 보존·자기 행 확정·픽셀 선택 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-text-long"), false);
                try
                {
                    w.Show();
                    Pump();
                    Document doc = w.Active.Document;
                    ListBox list = Read<ListBox>(w, "elements");
                    w.EditText(null, new Point(20, 20));
                    Pump();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    string longText = new string('가', 79) + "🌱\r\n" + new string('나', 10000);
                    edit.Text = longText;
                    Pump();
                    ListBoxItem row = list.ItemsSource.Cast<ListBoxItem>().Last();
                    string caption = ((Grid)row.Content).Children.OfType<TextBlock>().Single().Text;
                    if (
                        caption.Length > 90
                        || caption.Contains('\r')
                        || caption.Contains('\n')
                        || char.IsHighSurrogate(caption[^2])
                    )
                        throw new Exception("미리보기 라벨 무제한/줄바꿈/잘린 surrogate");
                    list.SelectedItem = null;
                    list.SelectedItem = row;
                    Pump();
                    if (
                        w.EditingTextElementId != null
                        || doc.Page.Elements.Single().Text != longText
                        || w.Canvas.Tool != "move"
                    )
                        throw new Exception("초안 자기 행 확정/원문 보존 실패");
                    doc.Page.Selection = new Box(10, 10, 20, 20);
                    w.RefreshInfo();
                    list.SelectedItem = list.ItemsSource.Cast<ListBoxItem>().First();
                    Pump();
                    if (doc.Page.Selected.HasValue || doc.Page.Selection == null)
                        throw new Exception("바탕 선택에서 픽셀 선택 소실");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("L03 많은 탭 가림 없는 탐색·활성 탭 노출 900/1280", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-tabs"), false);
                try
                {
                    for (int i = 0; i < 14; i++)
                        w.PasteRaster(new Raster(16, 16), true);
                    w.Show();
                    Pump();
                    ScrollViewer tabsView = Read<ScrollViewer>(w, "tabScroll");
                    Button previous = Read<Button>(w, "tabPrevious"),
                        next = Read<Button>(w, "tabNext");
                    foreach (int width in new[] { 900, 1280 })
                    {
                        w.Width = width;
                        w.Activate(w.Entries.Last());
                        Pump();
                        if (
                            tabsView.HorizontalScrollBarVisibility != ScrollBarVisibility.Hidden
                            || tabsView
                                .GetVisualDescendants()
                                .OfType<ScrollBar>()
                                .Any(x =>
                                    x.Orientation == Avalonia.Layout.Orientation.Horizontal && x.IsEffectivelyVisible
                                )
                        )
                            throw new Exception("탭을 가리는 수평 스크롤바 잔존");
                        Control tile = Read<StackPanel>(w, "tabs").Children.Single(x => x.Tag == w.Active);
                        Rect visible = BoundsIn(tile, tabsView);
                        if (
                            visible.Left < -.5
                            || visible.Right > tabsView.Bounds.Width + .5
                            || visible.Top < -.5
                            || visible.Bottom > tabsView.Bounds.Height + .5
                        )
                            throw new Exception("활성 탭 실제 가림: " + visible);
                        double old = tabsView.Offset.X;
                        previous.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                        Pump();
                        if (tabsView.Offset.X >= old)
                            throw new Exception("이전 탭 탐색 실패");
                        next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                        Pump();
                        w.Activate(w.Entries.First());
                        Pump();
                        if (tabsView.Offset.X > .5 || previous.IsEnabled)
                            throw new Exception("첫 탭 가시성/이전버튼 상태 실패");
                        Render((Control)w.Content, "live-tabs-" + width);
                    }
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("N01 캔버스 휠·가로 이동·포인터 기준 확대·손바닥 이동", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "canvas-navigation"), false);
                try
                {
                    w.Width = 900;
                    w.Height = 650;
                    w.PasteRaster(new Raster(1600, 1200), true);
                    w.Show();
                    Pump();
                    Invoke(w, "SetZoom", 1.0);
                    Pump();
                    ScrollViewer view = Read<ScrollViewer>(w, "scroll");
                    view.Offset = new Vector(200, 200);
                    Pump();
                    Point cursor = view.TranslatePoint(
                        new Point(view.Viewport.Width / 2, view.Viewport.Height / 2),
                        w
                    ).Value;
                    Page before = w.Active.Document.Page.Clone();
                    int undo = w.Active.Document.UndoCount;
                    void Wheel(Vector delta, RawInputModifiers modifiers)
                    {
                        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(w, cursor, RawInputModifiers.None);
                        Avalonia.Headless.HeadlessWindowExtensions.MouseWheel(w, cursor, delta, modifiers);
                        Pump();
                    }
                    Vector old = view.Offset;
                    Wheel(new Vector(0, -1), RawInputModifiers.None);
                    if (view.Offset.Y <= old.Y || Math.Abs(view.Offset.X - old.X) > .5)
                        throw new Exception("일반 휠 세로 스크롤 실패");
                    old = view.Offset;
                    Wheel(new Vector(0, -1), RawInputModifiers.Shift);
                    if (view.Offset.X <= old.X || Math.Abs(view.Offset.Y - old.Y) > .5)
                        throw new Exception("Shift+휠 가로 이동 실패");
                    Point pixelBefore =
                        (w.TranslatePoint(cursor, w.Canvas).Value - new Vector(CanvasView.Padding, CanvasView.Padding))
                        / w.Canvas.Zoom;
                    Wheel(new Vector(0, 1), RawInputModifiers.Control);
                    Point pixelAfter =
                        (w.TranslatePoint(cursor, w.Canvas).Value - new Vector(CanvasView.Padding, CanvasView.Padding))
                        / w.Canvas.Zoom;
                    if (
                        Math.Abs(w.Canvas.Zoom - 1.25) > .00001
                        || (Math.Abs(pixelAfter.X - pixelBefore.X) > 1 || Math.Abs(pixelAfter.Y - pixelBefore.Y) > 1)
                    )
                        throw new Exception(
                            "보조키+휠 포인터 기준 확대 실패: " + w.Canvas.Zoom + " / " + (pixelAfter - pixelBefore)
                        );
                    foreach (
                        RawInputModifiers modifier in OperatingSystem.IsMacOS()
                            ? new[] { RawInputModifiers.Control, RawInputModifiers.Meta }
                            : new[] { RawInputModifiers.Control }
                    )
                    foreach (Point fraction in new[] { new Point(.01, .01), new Point(.5, .5), new Point(.99, .99) })
                    foreach (double delta in new[] { 1.0, -1.0, .25, -.25 })
                    {
                        Invoke(w, "SetZoom", 1.0);
                        view.Offset = new Vector(200, 200);
                        Pump();
                        cursor = view.TranslatePoint(
                            new Point(view.Viewport.Width * fraction.X, view.Viewport.Height * fraction.Y),
                            w
                        ).Value;
                        Point anchorBefore =
                            (
                                w.TranslatePoint(cursor, w.Canvas).Value
                                - new Vector(CanvasView.Padding, CanvasView.Padding)
                            ) / w.Canvas.Zoom;
                        Wheel(new Vector(0, delta), modifier);
                        Point anchorAfter =
                            (
                                w.TranslatePoint(cursor, w.Canvas).Value
                                - new Vector(CanvasView.Padding, CanvasView.Padding)
                            ) / w.Canvas.Zoom;
                        if (
                            Math.Abs(w.Canvas.Zoom - Math.Pow(1.25, delta)) > 1e-8
                            || Math.Abs(anchorAfter.X - anchorBefore.X) > 1
                            || Math.Abs(anchorAfter.Y - anchorBefore.Y) > 1
                        )
                            throw new Exception(
                                "Ctrl/Meta 양방향·소수 휠 anchor 실패: "
                                    + modifier
                                    + "/"
                                    + fraction
                                    + "/"
                                    + delta
                                    + "/"
                                    + (anchorAfter - anchorBefore)
                            );
                    }
                    Invoke(w, "SetZoom", .05);
                    Pump();
                    Wheel(new Vector(0, -.5), RawInputModifiers.Control);
                    if (w.Canvas.Zoom != .05)
                        throw new Exception("휠 5% 하한 실패");
                    Invoke(w, "SetZoom", 16.0);
                    Pump();
                    Wheel(new Vector(0, .5), RawInputModifiers.Control);
                    if (w.Canvas.Zoom != 16)
                        throw new Exception("휠 1600% 상한 실패");
                    Invoke(w, "SetZoom", 1.0);
                    view.Offset = new Vector(200, 200);
                    Pump();
                    cursor = view.TranslatePoint(new Point(view.Viewport.Width / 2, view.Viewport.Height / 2), w).Value;
                    Wheel(new Vector(.5, 0), RawInputModifiers.Control);
                    if (Math.Abs(w.Canvas.Zoom - Math.Sqrt(1.25)) > 1e-8)
                        throw new Exception("가로 delta 확대 실패");
                    if (!OperatingSystem.IsMacOS())
                    {
                        double zoom = w.Canvas.Zoom;
                        Wheel(new Vector(0, 1), RawInputModifiers.Meta);
                        if (w.Canvas.Zoom != zoom)
                            throw new Exception("Windows Meta 확대 허용");
                    }
                    Invoke(w, "SetZoom", 1.0);
                    view.Offset = new Vector(200, 200);
                    Pump();
                    old = view.Offset;
                    Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                        w,
                        cursor,
                        MouseButton.Middle,
                        RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseMove(
                        w,
                        cursor + new Vector(35, 25),
                        RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                        w,
                        cursor + new Vector(35, 25),
                        MouseButton.Middle,
                        RawInputModifiers.None
                    );
                    Pump();
                    if (Math.Abs(view.Offset.X - (old.X - 35)) > 1 || Math.Abs(view.Offset.Y - (old.Y - 25)) > 1)
                        throw new Exception("가운데 버튼 손바닥 이동 실패");
                    w.Canvas.Focus();
                    old = view.Offset;
                    Avalonia.Headless.HeadlessWindowExtensions.KeyPress(
                        w,
                        Key.Space,
                        RawInputModifiers.None,
                        PhysicalKey.Space,
                        " "
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                        w,
                        cursor,
                        MouseButton.Left,
                        RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseMove(
                        w,
                        cursor + new Vector(20, 15),
                        RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                        w,
                        cursor + new Vector(20, 15),
                        MouseButton.Left,
                        RawInputModifiers.None
                    );
                    Avalonia.Headless.HeadlessWindowExtensions.KeyRelease(
                        w,
                        Key.Space,
                        RawInputModifiers.None,
                        PhysicalKey.Space,
                        " "
                    );
                    Pump();
                    if (
                        Math.Abs(view.Offset.X - (old.X - 20)) > 1
                        || Math.Abs(view.Offset.Y - (old.Y - 15)) > 1
                        || w.Canvas.HasGesture
                    )
                        throw new Exception("Space+드래그 손바닥 이동 실패");
                    double guardedZoom = w.Canvas.Zoom;
                    w.ModalDepth++;
                    try
                    {
                        Wheel(new Vector(0, 1), RawInputModifiers.Control);
                    }
                    finally
                    {
                        w.ModalDepth--;
                    }
                    if (w.Canvas.Zoom != guardedZoom)
                        throw new Exception("모달 중 휠 확대 허용");
                    w.EditText(null, new Point(100, 100));
                    Pump();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    edit.ApplyTemplate();
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    presenter.PreeditText = "한";
                    Guid? draft = w.EditingTextElementId;
                    Wheel(new Vector(0, 1), RawInputModifiers.Control);
                    if (
                        w.Canvas.Zoom != guardedZoom
                        || w.EditingTextElementId != draft
                        || presenter.PreeditText != "한"
                    )
                        throw new Exception("IME 중 휠이 조합/초안을 취소 또는 확정함");
                    presenter.PreeditText = "";
                    Invoke(w, "CancelText");
                    w.Canvas.Tool = "rectangle";
                    Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                        w,
                        cursor,
                        MouseButton.Left,
                        RawInputModifiers.None
                    );
                    Pump();
                    if (!w.Canvas.HasGesture)
                        throw new Exception("휠 거부용 그리기 gesture 생성 실패");
                    Avalonia.Headless.HeadlessWindowExtensions.MouseWheel(
                        w,
                        cursor,
                        new Vector(0, 1),
                        RawInputModifiers.Control | RawInputModifiers.LeftMouseButton
                    );
                    Pump();
                    if (w.Canvas.Zoom != guardedZoom || !w.Canvas.HasGesture)
                        throw new Exception("드래그 중 휠이 새 요소 선택을 취소함");
                    w.Canvas.Cancel();
                    Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                        w,
                        cursor,
                        MouseButton.Left,
                        RawInputModifiers.None
                    );
                    Pump();
                    if (!w.Active.Document.Page.Same(before) || w.Active.Document.UndoCount != undo)
                        throw new Exception("보기 조작이 문서/Undo 변경");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            foreach (bool background in new[] { false, true })
                Check("N02 SV 색상 평면·색조 띠 바로 표시 " + background, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "sv-initial-" + background), false);
                    try
                    {
                        w.Show();
                        Pump();
                        Click(w, background ? "text-background-button" : "color-button");
                        ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                        Control panel = (Control)
                            Read<object>(palette, "flyout")
                                .GetType()
                                .GetProperty("Content")
                                .GetValue(Read<object>(palette, "flyout"));
                        Control plane = panel
                            .GetVisualDescendants()
                            .OfType<Control>()
                            .SingleOrDefault(x =>
                                Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-sv"
                            )
                            ?? throw new Exception("SV 2D 색상 선택 영역이 없음");
                        if (
                            !plane.IsEffectivelyVisible
                            || plane.Bounds.Width < 120
                            || plane.Bounds.Height < 100
                            || panel.Bounds.Width > 225
                        )
                            throw new Exception("224폭 팔레트에 SV 영역이 바로 표시되지 않음");
                    }
                    finally
                    {
                        Read<ColorFlyout>(w, "colorFlyout").Close(true);
                        Dispose(w);
                        w.Close();
                    }
                });
            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                Check("N06 실제 layout scale의 Hue slider/띠/손잡이 열 중심 " + scale, () =>
                {
                    EditorWindow w = new EditorWindow(
                        Path.Combine(root, "hue-layout-scale-" + (int)(scale * 100)),
                        false
                    );
                    try
                    {
                        Avalonia.Headless.HeadlessWindowExtensions.SetRenderScaling(w, scale);
                        w.Show();
                        Pump();
                        Click(w, "color-button");
                        ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                        Control panel = (Control)
                            Read<object>(palette, "flyout")
                                .GetType()
                                .GetProperty("Content")
                                .GetValue(Read<object>(palette, "flyout"));
                        TopLevel popup = TopLevel.GetTopLevel(panel);
                        if (popup != w)
                        {
                            Avalonia.Headless.HeadlessWindowExtensions.SetRenderScaling(popup, scale);
                            Pump();
                        }
                        Slider hue = Read<Slider>(palette, "hue");
                        TextBlock value = Read<TextBlock>(palette, "hueText");
                        Grid column = value.GetVisualAncestors().OfType<Grid>().First();
                        Control rainbow = panel
                            .GetVisualDescendants()
                            .OfType<Control>()
                            .Single(x =>
                                Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-hue-spectrum"
                            );
                        TextBlock title = panel
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Single(x => x.Text == "색조");
                        Track track = hue.GetVisualDescendants().OfType<Track>().Single(x => x.Name == "PART_Track");
                        Thumb thumb = track.GetVisualDescendants().OfType<Thumb>().Single();
                        double center = column.Bounds.Width / 2;
                        foreach (double selected in new[] { 0.0, 180.0, 360.0 })
                        {
                            hue.Value = selected;
                            Pump();
                            Rect sliderBounds = BoundsIn(hue, column),
                                trackBounds = BoundsIn(track, column),
                                thumbBounds = BoundsIn(thumb, column),
                                rainbowBounds = BoundsIn(rainbow, column),
                                titleBounds = BoundsIn(title, column),
                                valueBounds = BoundsIn(value, column);
                            followupLayouts.Add(
                                new
                                {
                                    test = "N06-layout-scale",
                                    scale,
                                    renderScaling = popup.RenderScaling,
                                    selected,
                                    column = column.Bounds.ToString(),
                                    slider = sliderBounds.ToString(),
                                    track = trackBounds.ToString(),
                                    thumb = thumbBounds.ToString(),
                                    rainbow = rainbowBounds.ToString(),
                                    header = titleBounds.ToString(),
                                    label = valueBounds.ToString(),
                                    template = hue.GetVisualDescendants()
                                        .OfType<Control>()
                                        .Where(x => x is Grid || x is Border)
                                        .Take(5)
                                        .Select(x => new
                                        {
                                            type = x.GetType().Name,
                                            x.Name,
                                            bounds = BoundsIn(x, hue).ToString(),
                                            margin = x.Margin.ToString(),
                                            border = x is Border frame ? frame.BorderThickness.ToString() : null,
                                        })
                                        .ToArray(),
                                }
                            );
                            InspectSlider(hue, "N06 Hue");
                            foreach (
                                Rect bounds in new[]
                                {
                                    sliderBounds,
                                    trackBounds,
                                    thumbBounds,
                                    rainbowBounds,
                                    titleBounds,
                                    valueBounds,
                                }
                            )
                                if (Math.Abs(bounds.Center.X - center) > 1)
                                    throw new Exception(
                                        "Hue 열 교차축 불일치: " + bounds + " center=" + center + " scale=" + scale
                                    );
                        }
                        Render(panel, "hue-layout-scale-" + (int)(scale * 100), scale);
                    }
                    finally
                    {
                        Read<ColorFlyout>(w, "colorFlyout").Close(true);
                        Dispose(w);
                        w.Close();
                    }
                });
            foreach (bool background in new[] { false, true })
                Check("N03 SV routed drag·HSV/HEX/alpha·capture·한Undo·취소·탭 대상 " + background, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "sv-pointer-" + background), false);
                    try
                    {
                        w.Width = 900;
                        w.Height = 600;
                        TabEntry other = w.Active;
                        Page otherBefore = other.Document.Page.Clone();
                        int otherUndo = other.Document.UndoCount;
                        w.PasteRaster(new Raster(240, 180), true);
                        TabEntry target = w.Active;
                        Guid targetId = target.Id;
                        Document doc = target.Document;
                        doc.Change(p =>
                        {
                            Element text = new Element
                            {
                                Kind = "text",
                                Text = "색상 선택",
                                Box = new Box(20, 20, 150, 70),
                                Ink = new Ink(.2, .3, .4),
                                TextBackground = new Ink(.4, .3, .2),
                            };
                            text.Ink.Extra["future"] = "ink";
                            text.TextBackground.Extra["future"] = "background";
                            p.Elements.Add(text);
                            p.Selected = text.Id;
                        });
                        w.Changed();
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        w.Show();
                        Pump();
                        Click(w, background ? "text-background-button" : "color-button");
                        ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                        Control panel = (Control)
                            Read<object>(palette, "flyout")
                                .GetType()
                                .GetProperty("Content")
                                .GetValue(Read<object>(palette, "flyout"));
                        Control plane = panel
                            .GetVisualDescendants()
                            .OfType<Control>()
                            .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-sv");
                        Point At(double x, double y) => new Point(plane.Bounds.Width * x, plane.Bounds.Height * y);
                        void Pick(double x, double y)
                        {
                            Point at = At(x, y);
                            DragSv(plane, at, at);
                        }
                        void ColorIs(byte r, byte g, byte b, byte alpha)
                        {
                            Color color = palette.Current;
                            if (color.R != r || color.G != g || color.B != b || color.A != alpha)
                                throw new Exception(
                                    "SV 실제 RGBA 불일치: " + color + " expected " + r + "," + g + "," + b + "," + alpha
                                );
                        }
                        Hex(palette, "#1234567B");
                        ColorIs(18, 52, 86, 123);
                        Read<Slider>(palette, "alpha").Value = 50;
                        ColorIs(18, 52, 86, 128);
                        Read<Slider>(palette, "hue").Value = 240;
                        Pick(0, 0);
                        ColorIs(255, 255, 255, 128);
                        Pick(1, 0);
                        ColorIs(0, 0, 255, 128);
                        Pick(0, 1);
                        ColorIs(0, 0, 0, 128);
                        Pick(1, 1);
                        ColorIs(0, 0, 0, 128);
                        Pick(.5, .5);
                        ColorIs(64, 64, 128, 128);
                        if (
                            Math.Abs(Read<Slider>(palette, "saturation").Value - 50) > .001
                            || Math.Abs(Read<Slider>(palette, "brightness").Value - 50) > .001
                            || Read<TextBox>(palette, "hex").Text != "#40408080"
                        )
                            throw new Exception("SV→slider/HEX/marker 상태 동기화 실패");
                        using (
                            RenderTargetBitmap bitmap = new RenderTargetBitmap(
                                new PixelSize(
                                    (int)Math.Ceiling(plane.Bounds.Width),
                                    (int)Math.Ceiling(plane.Bounds.Height)
                                ),
                                new Vector(96, 96)
                            )
                        )
                        {
                            bitmap.Render(plane);
                            bitmap.Save(
                                Path.Combine(root, "sv-plane-" + background + ".png"),
                                PngBitmapEncoderOptions.Default
                            );
                            Raster pixels = Raster.FromBitmapSource(bitmap);
                            int topLeft = (3 * pixels.W + 3) * 4,
                                topRight = (3 * pixels.W + pixels.W - 4) * 4,
                                bottom = ((pixels.H - 4) * pixels.W + 3) * 4;
                            if (
                                pixels.Data[topLeft] < 235
                                || pixels.Data[topLeft + 1] < 235
                                || pixels.Data[topRight] > 12
                                || pixels.Data[topRight + 1] > 12
                                || pixels.Data[topRight + 2] < 235
                                || pixels.Data[bottom] > 12
                                || pixels.Data[bottom + 1] > 12
                                || pixels.Data[bottom + 2] > 12
                            )
                                throw new Exception("SV 흰/현재색조/검정 실제 gradient 렌더 실패");
                        }
                        DragSv(plane, At(.5, .5), new Point(-200, -100));
                        ColorIs(255, 255, 255, 128);
                        DragSv(plane, At(.5, .5), At(2, 2));
                        ColorIs(0, 0, 0, 128);
                        IPointer lost = DragSv(plane, At(.2, .2), At(.4, .6), true);
                        Color held = palette.Current;
                        Visual inputRoot = TopLevel.GetTopLevel(plane);
                        Point stale = plane.TranslatePoint(At(1, 0), inputRoot).Value;
                        plane.RaiseEvent(
                            new PointerEventArgs(
                                InputElement.PointerMovedEvent,
                                plane,
                                lost,
                                inputRoot,
                                stale,
                                3,
                                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                                KeyModifiers.None
                            )
                        );
                        if (palette.Current != held)
                            throw new Exception("capture 상실 뒤 stale pointer가 색상을 변경함");
                        Read<Slider>(palette, "hue").Value = 210;
                        Hex(palette, "#00000080");
                        Pick(1, 0);
                        ColorIs(0, 128, 255, 128);
                        Hex(palette, "#80808080");
                        Read<Slider>(palette, "saturation").Value = 100;
                        ColorIs(0, 64, 128, 128);
                        Pick(.5, .5);
                        plane.Focus();
                        plane.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = plane,
                                Key = Key.Right,
                            }
                        );
                        plane.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = plane,
                                Key = Key.Up,
                            }
                        );
                        if (
                            Math.Abs(Read<double>(palette, "s") - .51) > .0001
                            || Math.Abs(Read<double>(palette, "v") - .51) > .0001
                            || String.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(plane))
                        )
                            throw new Exception("SV 키보드/접근성 이름 실패");
                        Click(panel, "color-none");
                        if (!palette.CurrentIsNone)
                            throw new Exception("SV 없음 상태 실패");
                        Pick(.5, .5);
                        if (palette.CurrentIsNone || palette.Current.A != 0)
                            throw new Exception("HSV 조작이 투명 alpha를 바꿈");
                        Hex(palette, "#1234567B");
                        ColorIs(18, 52, 86, 123);
                        if (doc.UndoCount != undo || w.OwnedWindows.Any())
                            throw new Exception("SV live 중 Undo 또는 추가 모달 생성");
                        Click(panel, "color-apply");
                        if (doc.UndoCount != undo + 1 || target.Id != targetId)
                            throw new Exception("SV 팝업 세션 한Undo/탭 UUID 실패");
                        Ink applied = background ? doc.Page.Elements[0].TextBackground : doc.Page.Elements[0].Ink;
                        if (
                            applied.Color != Color.FromArgb(123, 18, 52, 86)
                            || !Json.Equal(
                                applied.Extra,
                                (background ? before.Elements[0].TextBackground : before.Elements[0].Ink).Extra
                            )
                        )
                            throw new Exception("SV 선택 요소/텍스트 배경·추가 필드 보존 실패");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("SV Undo 원복 실패");
                        Click(w, background ? "text-background-button" : "color-button");
                        Pick(1, 0);
                        Click(panel, "color-cancel");
                        Pump();
                        if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("SV Cancel 원복 실패");
                        Click(w, background ? "text-background-button" : "color-button");
                        IPointer activeDrag = DragSv(plane, At(.2, .4), At(.3, .5), hold: true);
                        plane.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = plane,
                                Key = Key.Escape,
                            }
                        );
                        Pump();
                        if (
                            palette.IsOpen
                            || activeDrag.Captured != null
                            || !doc.Page.Same(before)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("SV 드래그 중 Esc 원복/capture 해제 실패");
                        Click(w, background ? "text-background-button" : "color-button");
                        Color original = (
                            background ? before.Elements[0].TextBackground : before.Elements[0].Ink
                        ).Color;
                        if (palette.Current != original)
                            throw new Exception("SV 재열기 이전 RGB/alpha 복원 실패");
                        Pick(.7, .8);
                        Render(panel, "sv-palette-" + background);
                        followupLayouts.Add(InspectPopup(panel, "N03 작은 SV 팔레트"));
                        w.Activate(other);
                        Pump();
                        if (palette.IsOpen)
                        {
                            Pick(.3, .6);
                            palette.Close(false);
                        }
                        Pump();
                        if (
                            !other.Document.Page.Same(otherBefore)
                            || other.Document.UndoCount != otherUndo
                            || target.Id != targetId
                            || doc.UndoCount != undo + 1
                        )
                            throw new Exception("SV 열린 중 탭 대상/Undo 오염");
                    }
                    finally
                    {
                        Read<ColorFlyout>(w, "colorFlyout").Close(true);
                        Dispose(w);
                        w.Close();
                    }
                });
            foreach (bool background in new[] { false, true })
            foreach (string mode in new[] { "modal", "composition", "gesture" })
                Check("N04 팔레트 열기 거부: 모달·조합·진행 중 드래그 보존 " + background + "/" + mode, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "sv-guard-" + background + "-" + mode), false);
                    TextPresenter presenter = null;
                    Point pointer = default;
                    try
                    {
                        w.Show();
                        Pump();
                        Document doc = w.Active.Document;
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        if (mode == "modal")
                            w.ModalDepth++;
                        else if (mode == "composition")
                        {
                            w.EditText(null, new Point(30, 30));
                            Pump();
                            TextBox edit = Read<TextBox>(w, "textEditor");
                            edit.ApplyTemplate();
                            presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                            presenter.PreeditText = "한";
                        }
                        else
                        {
                            w.Canvas.Tool = "rectangle";
                            pointer = w
                                .Canvas.TranslatePoint(new Point(CanvasView.Padding + 35, CanvasView.Padding + 35), w)
                                .Value;
                            Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                                w,
                                pointer,
                                MouseButton.Left,
                                RawInputModifiers.None
                            );
                            Pump();
                            if (!w.Canvas.HasGesture)
                                throw new Exception("팔레트 거부용 gesture 생성 실패");
                        }
                        Guid? editing = w.EditingTextElementId;
                        Click(w, background ? "text-background-button" : "color-button");
                        if (
                            Read<ColorFlyout>(w, "colorFlyout").IsOpen
                            || !doc.Page.Same(before)
                            || doc.UndoCount != undo
                            || (mode == "gesture" && !w.Canvas.HasGesture)
                            || (
                                mode == "composition"
                                && (w.EditingTextElementId != editing || presenter.PreeditText != "한")
                            )
                        )
                            throw new Exception("팔레트 열기가 모달/조합/진행 중 요소를 변경함: " + mode);
                    }
                    finally
                    {
                        if (mode == "modal")
                            w.ModalDepth--;
                        if (presenter != null)
                        {
                            presenter.PreeditText = "";
                            Invoke(w, "CancelText");
                        }
                        if (mode == "gesture")
                        {
                            w.Canvas.Cancel();
                            Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                                w,
                                pointer,
                                MouseButton.Left,
                                RawInputModifiers.None
                            );
                        }
                        Read<ColorFlyout>(w, "colorFlyout").Close(true);
                        Dispose(w);
                        w.Close();
                    }
                });
            foreach (string kind in new[] { "element", "tool", "draft" })
            foreach (bool originalNone in new[] { false, true })
            foreach (bool commit in new[] { false, true })
                Check(
                    "N05 배경 None 재선택 원본/UnknownExtra·적용취소·한Undo "
                        + kind
                        + "/"
                        + originalNone
                        + "/"
                        + commit,
                    () =>
                    {
                        EditorWindow w = new EditorWindow(
                            Path.Combine(root, "sv-background-" + kind + "-" + originalNone + "-" + commit),
                            false
                        );
                        try
                        {
                            Ink original = originalNone ? null : new Ink(.2, .3, .4) { A = .7 };
                            if (original != null)
                                original.Extra["future"] = new Dictionary<string, object> { { "nested", true } };
                            Document doc = w.Active.Document;
                            if (kind == "tool")
                            {
                                Invoke(w, "SelectTool", "text");
                                w.Canvas.TextBackground = original?.Clone();
                            }
                            else
                                doc.Change(p =>
                                {
                                    Element text = new Element
                                    {
                                        Kind = "text",
                                        Text = "배경 원본",
                                        Box = new Box(20, 20, 140, 60),
                                        TextBackground = original?.Clone(),
                                    };
                                    text.Extra["unknown-element"] = "keep";
                                    p.Elements.Add(text);
                                    p.Selected = text.Id;
                                });
                            w.Changed();
                            w.Show();
                            Pump();
                            Page before = doc.Page.Clone();
                            int undo = doc.UndoCount;
                            if (kind == "draft")
                            {
                                w.EditText(doc.Page.Elements[0], new Point(20, 20));
                                Pump();
                            }
                            Click(w, "text-background-button");
                            ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                            Control panel = (Control)
                                Read<object>(palette, "flyout")
                                    .GetType()
                                    .GetProperty("Content")
                                    .GetValue(Read<object>(palette, "flyout"));
                            Control plane = panel
                                .GetVisualDescendants()
                                .OfType<Control>()
                                .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-sv");
                            if (palette.CurrentIsNone != originalNone)
                                throw new Exception("원래 None/유색 상태 누락");
                            Click(panel, "color-none");
                            Point point = new Point(plane.Bounds.Width * .6, plane.Bounds.Height * .3);
                            DragSv(plane, point, point);
                            Hex(palette, "#33669980");
                            palette.Close(!commit);
                            Pump();
                            Ink current =
                                kind == "tool" ? w.Canvas.TextBackground
                                : kind == "draft" ? Read<Element>(w, "editingElement").TextBackground
                                : doc.Page.Elements[0].TextBackground;
                            if (!commit)
                            {
                                if (
                                    !doc.Page.Same(before)
                                    || doc.UndoCount != undo
                                    || (current == null) != originalNone
                                    || (
                                        current != null
                                        && (
                                            current.Color != original.Color
                                            || !Json.Equal(current.Extra, original.Extra)
                                        )
                                    )
                                )
                                    throw new Exception("배경 취소 원본/unknown 메타데이터 오염");
                            }
                            else
                            {
                                if (
                                    current == null
                                    || current.Color != Color.FromArgb(128, 51, 102, 153)
                                    || (!originalNone && !Json.Equal(current.Extra, original.Extra))
                                )
                                    throw new Exception("배경 재선택 확정 RGB/alpha/unknown 메타데이터 누락");
                                if (kind == "draft")
                                {
                                    if (!doc.Page.Same(before) || doc.UndoCount != undo || !w.CommitText())
                                        throw new Exception("배경 초안이 원본을 조기 변경함");
                                }
                                if (kind == "tool")
                                {
                                    if (!doc.Page.Same(before) || doc.UndoCount != undo)
                                        throw new Exception("도구 배경이 문서/Undo 변경");
                                }
                                else
                                {
                                    if (doc.UndoCount != undo + 1)
                                        throw new Exception("배경 확정 한Undo 실패");
                                    doc.Undo();
                                    if (!doc.Page.Same(before))
                                        throw new Exception("배경 Undo 원본/UnknownExtra 복원 실패");
                                }
                            }
                        }
                        finally
                        {
                            Read<ColorFlyout>(w, "colorFlyout").Close(true);
                            if (Read<TextBox>(w, "textEditor") != null)
                                Invoke(w, "CancelText");
                            Dispose(w);
                            w.Close();
                        }
                    }
                );
            Check("L05 로그 줌 슬라이더·현재%·버튼·범위·IME 차단 동기화", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "live-zoom"), false);
                try
                {
                    w.PasteRaster(new Raster(120, 80), true);
                    Document doc = w.Active.Document;
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Width = 900;
                    w.Show();
                    Pump();
                    Slider slider = Read<Slider>(w, "zoomSlider");
                    Button value = Read<Button>(w, "zoomValue");
                    foreach (double zoom in new[] { .05, .25, .5, 1, 2, 4, 8, 16 })
                    {
                        slider.Value = Math.Log2(zoom);
                        Pump();
                        if (
                            Math.Abs(w.Canvas.Zoom - zoom) > .000001
                            || !Equals(value.Content, Math.Round(zoom * 100) + "%")
                            || !doc.Page.Same(before)
                            || doc.UndoCount != undo
                        )
                            throw new Exception("슬라이더 값·현재%·문서 불변 실패: " + zoom);
                        InspectSlider(slider, "L05 zoom");
                    }
                    Click(w, "footer-zoom-100");
                    if (w.Canvas.Zoom != 1 || !Equals(value.Content, "100%"))
                        throw new Exception("현재% 클릭으로100복원 실패");
                    Click(w, "footer-zoom-in");
                    if (w.Canvas.Zoom != 1.25 || !Equals(value.Content, "125%"))
                        throw new Exception("버튼→현재% 동기화 실패");
                    Click(w, "footer-zoom-out");
                    w.EditText(null, new Point(20, 20));
                    Pump();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    edit.Text = "조합";
                    TextPresenter presenter = edit.GetVisualDescendants().OfType<TextPresenter>().Single();
                    presenter.PreeditText = "한";
                    slider.Value = 1;
                    Pump();
                    if (
                        w.Canvas.Zoom != 1
                        || slider.Value != 0
                        || !Equals(value.Content, "100%")
                        || !doc.Page.Same(before)
                        || doc.UndoCount != undo
                    )
                        throw new Exception("IME 줌 차단 후 슬라이더 원복 실패");
                    presenter.PreeditText = "";
                    Invoke(w, "CancelText");
                    Render((Control)w.Content, "live-zoom-900");
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            foreach (bool background in new[] { false, true })
                Check("L04 작은 팔레트 첫 투명견본·전체색·불투명복귀·한Undo·취소 " + background, () =>
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "live-palette-" + background), false);
                    try
                    {
                        Document doc = w.Active.Document;
                        doc.Change(p =>
                        {
                            Element text = new Element
                            {
                                Kind = "text",
                                Text = "팔레트",
                                Box = new Box(30, 30, 140, 60),
                                TextBackground = new Ink(.2, .3, .4),
                            };
                            p.Elements.Add(text);
                            p.Selected = text.Id;
                        });
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        w.Changed();
                        w.Show();
                        Pump();
                        Click(w, background ? "text-background-button" : "color-button");
                        ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                        Control panel = (Control)
                            Read<object>(palette, "flyout")
                                .GetType()
                                .GetProperty("Content")
                                .GetValue(Read<object>(palette, "flyout"));
                        UniformGrid swatches = panel.GetVisualDescendants().OfType<UniformGrid>().Single();
                        if (
                            panel.Bounds.Width > 225
                            || swatches.Children.Count != 41
                            || swatches.Columns != 9
                            || Avalonia.Automation.AutomationProperties.GetAutomationId(swatches.Children[0])
                                != "color-none"
                            || !swatches.Children[0].IsEffectivelyVisible
                        )
                            throw new Exception("작은 팔레트·투명 첫칸·기존40색 실패");
                        Click(panel, "color-none");
                        if (
                            !palette.CurrentIsNone
                            || Read<Slider>(palette, "alpha").Value != 0
                            || (
                                background
                                    ? doc.Page.Elements[0].TextBackground != null
                                    : doc.Page.Elements[0].Ink.A != 0
                            )
                            || doc.UndoCount != undo
                        )
                            throw new Exception("투명 즉시미리보기/alpha0/초안이력 실패");
                        Click(panel, "color-swatch-FFFFFF");
                        if (
                            palette.CurrentIsNone
                            || palette.Current.A != 255
                            || Read<Slider>(palette, "alpha").Value != 100
                        )
                            throw new Exception("투명→일반색 불투명 복귀 실패");
                        Click(panel, "color-none");
                        Click(panel, "color-apply");
                        Pump();
                        if (
                            doc.UndoCount != undo + 1
                            || (
                                background
                                    ? doc.Page.Elements[0].TextBackground != null
                                    : doc.Page.Elements[0].Ink.A != 0
                            )
                        )
                            throw new Exception("투명 적용 한Undo 실패");
                        doc.Undo();
                        if (!doc.Page.Same(before))
                            throw new Exception("투명 Undo 복원 실패");
                        Click(w, background ? "text-background-button" : "color-button");
                        Click(panel, "color-none");
                        palette.Close(true);
                        Pump();
                        if (!doc.Page.Same(before) || doc.UndoCount != undo)
                            throw new Exception("투명 취소 원복 실패");
                    }
                    finally
                    {
                        Read<ColorFlyout>(w, "colorFlyout").Close(true);
                        Dispose(w);
                        w.Close();
                    }
                });
            Check("V17 복구 저장 메모리 한도: 앱 예외 없이 경고·원본 유지·여유 확보 뒤 회복", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v17-recovery-memory"), false);
                long held = 0;
                try
                {
                    WaitUi((Task)Invoke(w, "InitializeSessionRecovery"));
                    var timer = Read<Avalonia.Threading.DispatcherTimer>(w, "recoveryTimer");
                    timer.Stop();
                    SessionRecovery store = Read<SessionRecovery>(w, "sessionRecovery");
                    TabEntry entry = w.Active;
                    entry.Document.Change(p =>
                        p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(1, 1, 4, 4) })
                    );
                    Page before = entry.Document.Page.Clone();
                    Read<HashSet<Guid>>(w, "recoveryDirty").Add(entry.Id);
                    long reserve = entry.Document.Page.MemoryBytes;
                    held = w.HoldBytes(ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - reserve);
                    Task attempt = (Task)Invoke(w, "WriteSessionRecovery");
                    WaitUi(attempt);
                    timer.Stop();
                    if (attempt.IsFaulted)
                        throw new Exception(
                            "자동 복구 저장의 메모리 한도 예외가 UI 타이머로 전파됨: "
                                + attempt.Exception.InnerException.GetType().Name
                        );
                    if (
                        entry.Warning?.StartsWith("편집 복구본 저장에 실패했습니다.", StringComparison.Ordinal) != true
                        || !Read<HashSet<Guid>>(w, "recoveryDirty").Contains(entry.Id)
                        || !entry.Document.Page.Same(before)
                    )
                        throw new Exception("한도 실패의 경고/재시도 ID/원본 보존 누락");
                    w.ReleaseBytes(held);
                    held = 0;
                    Task retry = (Task)Invoke(w, "WriteSessionRecovery");
                    WaitUi(retry);
                    retry.GetAwaiter().GetResult();
                    if (!PageStore.Load(store.PathFor(entry.Id)).Same(before) || entry.Warning != null)
                        throw new Exception("메모리 확보 뒤 복구 저장 실패");
                }
                finally
                {
                    if (held != 0)
                        w.ReleaseBytes(held);
                    Invoke(w, "StopSessionRecovery");
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V17 손상된 복구본: 시작 유지·실패 안내·파일 보존·이후 자동 복구 활성", () =>
            {
                string profile = Path.Combine(root, "v17-recovery-damaged"),
                    old = Path.Combine(profile, "session-recovery", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(old);
                string damaged = Path.Combine(old, Guid.NewGuid().ToString("N") + ".pickcanvas");
                File.WriteAllText(damaged, "{\"version\":");
                byte[] bytes = File.ReadAllBytes(damaged);
                EditorWindow w = new EditorWindow(profile, false);
                try
                {
                    w.Show();
                    Pump();
                    if (!w.OwnedWindows.Any(x => x.Title == "미저장 문서 복구"))
                        throw new Exception("복구 선택 안내 누락");
                    ClickDialog(w.OwnedWindows.Single(x => x.Title == "미저장 문서 복구"), "dialog-button-0");
                    Window failed = w.OwnedWindows.SingleOrDefault(x => x.Title == "문서 복구 실패");
                    if (failed == null)
                        throw new Exception("손상 복구본의 실패 안내 누락");
                    ClickDialog(failed, "dialog-button-0");
                    if (
                        !File.Exists(damaged)
                        || !File.ReadAllBytes(damaged).SequenceEqual(bytes)
                        || w.Entries.Count != 1
                        || !Read<bool>(w, "recoveryReady")
                    )
                        throw new Exception("손상 복구본 보존/기존 탭/이후 자동 복구 실패");
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Pump();
                    Invoke(w, "StopSessionRecovery");
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V17 빈 옛 복구 폴더만 정리하고 남은 자료·활성 세션은 보존", () =>
            {
                string profile = Path.Combine(root, "v17-recovery-empty"),
                    store = Path.Combine(profile, "session-recovery"),
                    empty = Path.Combine(store, Guid.NewGuid().ToString("N")),
                    other = Path.Combine(store, Guid.NewGuid().ToString("N")),
                    snapshot = Path.Combine(store, Guid.NewGuid().ToString("N"));
                foreach (string path in new[] { empty, other, snapshot })
                {
                    Directory.CreateDirectory(path);
                    File.WriteAllBytes(Path.Combine(path, "active.lock"), new byte[0]);
                }
                File.WriteAllText(Path.Combine(other, "keep.bin"), "x");
                File.WriteAllText(Path.Combine(snapshot, "a.pickcanvas"), "x");
                using SessionRecovery active = new SessionRecovery(profile);
                using SessionRecovery current = new SessionRecovery(profile);
                List<string> pending = current.Pending();
                if (Directory.Exists(empty))
                    throw new Exception("자료 없는 옛 복구 폴더가 계속 쌓임");
                if (
                    !File.Exists(Path.Combine(other, "keep.bin"))
                    || pending.Count != 1
                    || !Directory.Exists(active.DirectoryPath)
                    || !Directory.Exists(current.DirectoryPath)
                )
                    throw new Exception("다른 파일/복구본/활성 세션 보존 실패");
            });
            Check("V17 보관 원본이 없는 탭 클릭: 앱 유지·오류 안내·기존 탭 보존", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v17-tab-missing"), false);
                try
                {
                    w.Show();
                    Pump();
                    TabEntry current = w.Active,
                        missing = new TabEntry
                        {
                            Id = Guid.NewGuid(),
                            Title = "없는 원본",
                            IsCapture = true,
                            ArchivePath = Path.Combine(w.Profile, "missing.png"),
                        };
                    w.Entries.Add(missing);
                    Invoke(w, "RefreshTabs");
                    Pump();
                    Control tile = Read<StackPanel>(w, "tabs").Children.Single(x => x.Tag == missing);
                    Point at = tile.TranslatePoint(new Point(60, 12), w).Value;
                    Pointer pointer = new Pointer(417, PointerType.Mouse, true);
                    tile.RaiseEvent(
                        new PointerPressedEventArgs(
                            tile,
                            pointer,
                            w,
                            at,
                            0,
                            new PointerPointProperties(
                                RawInputModifiers.LeftMouseButton,
                                PointerUpdateKind.LeftButtonPressed
                            ),
                            KeyModifiers.None,
                            1
                        )
                    );
                    tile.RaiseEvent(
                        new PointerReleasedEventArgs(
                            tile,
                            pointer,
                            w,
                            at,
                            1,
                            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                            KeyModifiers.None,
                            MouseButton.Left
                        )
                    );
                    Pump();
                    if (
                        w.Active != current
                        || w.Canvas.Document != current.Document
                        || !w.Entries.Contains(missing)
                        || !w.OwnedWindows.Any(x => x.Title == "PickCanvas")
                    )
                        throw new Exception("탭 열기 실패의 안내/기존 탭 보존 누락");
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V17 저장 제안 이름: 캡처 시각 보존·이미지 확장자 제거·금지 문자 치환", () =>
            {
                foreach (
                    (string title, string expected) in new[]
                    {
                        ("캡처 2026-12-26 01:25:33.123", "캡처 2026-12-26 01-25-33.123"),
                        ("화면.PNG", "화면"),
                        ("사진.jpeg", "사진"),
                        ("문서.pickcanvas", "문서"),
                        ("v2.0 시안", "v2.0 시안"),
                        ("a/b", "a-b"),
                    }
                )
                    if (EditorWindow.SuggestedFileName(title) != expected)
                        throw new Exception(title + " -> " + EditorWindow.SuggestedFileName(title));
            });
            Check("V17 두께 조절: 이미지·텍스트 불변, 도형은 한Undo", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v17-width"), false);
                try
                {
                    Document doc = w.Active.Document;
                    Slider slider = Read<Slider>(w, "widthSlider");
                    foreach (string kind in new[] { "text", "image", "rectangle" })
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element el = new Element
                            {
                                Kind = kind,
                                Box = new Box(10, 10, 40, 30),
                                Text = kind == "text" ? "두께" : "",
                                Raster = kind == "image" ? new Raster(4, 3) : null,
                            };
                            p.Elements.Add(el);
                            p.Selected = el.Id;
                        });
                        w.Changed();
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        slider.Value = slider.Value == 37 ? 41 : 37;
                        Pump();
                        if (
                            kind == "rectangle"
                                ? doc.UndoCount != undo + 1 || doc.Page.Elements[0].LineWidth != slider.Value
                                : !doc.Page.Same(before) || doc.UndoCount != undo
                        )
                            throw new Exception("두께 적용 대상/이력 불일치: " + kind);
                    }
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V17 드래그 중 편집 키 차단·한Undo, 방향키 연속 이동은 한 단계", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v17-keys"), false);
                try
                {
                    var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                    Document doc = w.Active.Document;
                    Element el = new Element { Kind = "rectangle", Box = new Box(100, 100, 60, 40) };
                    doc.Change(p =>
                    {
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    w.Changed();
                    w.Show();
                    Pump();
                    KeyEventArgs Press(Key key, KeyModifiers modifiers = KeyModifiers.None, Control source = null)
                    {
                        KeyEventArgs e = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Source = source ?? w.Canvas,
                            Key = key,
                            KeyModifiers = modifiers,
                        };
                        Invoke(w, "KeyDownHandler", w, e);
                        Pump();
                        return e;
                    }
                    Page before = doc.Page.Clone();
                    int undo = doc.UndoCount;
                    w.Canvas.FixtureBegin("move", new Point(130, 120));
                    w.Canvas.FixtureMove(new Point(173, 151));
                    Page dragging = doc.Page.Clone();
                    foreach (
                        (Key key, KeyModifiers modifiers) in new[]
                        {
                            (Key.Right, KeyModifiers.None),
                            (Key.Delete, KeyModifiers.None),
                            (Key.A, command),
                            (Key.Z, command),
                        }
                    )
                    {
                        Press(key, modifiers);
                        if (!w.Canvas.HasGesture || doc.UndoCount != undo || !doc.Page.Same(dragging))
                            throw new Exception("드래그 중 문서 변경: " + key);
                    }
                    w.Canvas.FixtureEnd(new Point(173, 151));
                    if (doc.UndoCount != undo + 1)
                        throw new Exception("드래그 한Undo 실패");
                    doc.Undo();
                    w.Changed();
                    if (!doc.Page.Same(before))
                        throw new Exception("드래그 Undo 원본 복원 실패");
                    undo = doc.UndoCount;
                    for (int i = 0; i < 60; i++)
                        Press(Key.Right);
                    Press(Key.Down, KeyModifiers.Shift);
                    Element moved = doc.Page.Elements.Single();
                    if (moved.Box.X != 160 || moved.Box.Y != 110 || doc.UndoCount != undo + 1)
                        throw new Exception("연속 방향키가 Undo 이력을 소모함: " + (doc.UndoCount - undo));
                    Page nudged = doc.Page.Clone();
                    Press(Key.Z, command);
                    if (!doc.Page.Same(before))
                        throw new Exception("연속 이동 한 번 Undo 실패");
                    Press(Key.Z, command | KeyModifiers.Shift);
                    if (!doc.Page.Same(nudged))
                        throw new Exception("연속 이동 Redo 실패");
                    Press(Key.Right);
                    if (doc.UndoCount != undo + 2 || doc.RedoCount != 0)
                        throw new Exception("Undo/Redo 뒤 새 이동이 이전 단계에 합쳐짐");
                    doc.Change(p => p.Elements[0].LineWidth = 9);
                    w.Changed();
                    int edited = doc.UndoCount;
                    Press(Key.Right);
                    if (doc.UndoCount != edited + 1)
                        throw new Exception("다른 편집 뒤 이동이 합쳐짐");
                    Slider slider = Read<Slider>(w, "widthSlider");
                    Page final = doc.Page.Clone();
                    int count = doc.UndoCount;
                    Press(Key.Right, KeyModifiers.None, slider);
                    if (!doc.Page.Same(final))
                        throw new Exception("슬라이더 방향키가 요소를 이동함");
                    Press(Key.Z, command, slider);
                    if (doc.UndoCount != count - 1)
                        throw new Exception("슬라이더 포커스에서 실행 취소 단축키 차단");
                    KeyEventArgs settings = Press(Key.OemComma, command);
                    if (!settings.Handled || w.OwnedWindows.Count != 1)
                        throw new Exception("대화상자를 여는 단축키의 처리 표시가 늦음");
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V17 드래그 표시: 바탕 비트맵 재사용·바탕 편집은 갱신·목록 재생성 없음", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v17-drag-cache"), false);
                try
                {
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                    {
                        Element el = new Element { Kind = "rectangle", Box = new Box(100, 100, 60, 40) };
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    w.Changed();
                    w.Show();
                    Pump();
                    object Cached() =>
                        typeof(CanvasView)
                            .GetField(
                                "cache",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                            )
                            .GetValue(w.Canvas);
                    Raster Shown() =>
                        Raster.Draw((int)Math.Ceiling(w.Canvas.Width), (int)Math.Ceiling(w.Canvas.Height), dc =>
                            w.Canvas.Render(dc)
                        );
                    w.Canvas.FixtureBegin("move", new Point(130, 120));
                    Shown();
                    object first = Cached(),
                        rows = Read<ListBox>(w, "elements").ItemsSource;
                    w.Canvas.FixtureMove(new Point(180, 150));
                    Shown();
                    if (first == null || !ReferenceEquals(first, Cached()))
                        throw new Exception("요소 이동마다 바탕 비트맵을 다시 만듦");
                    if (!ReferenceEquals(rows, Read<ListBox>(w, "elements").ItemsSource))
                        throw new Exception("요소 이동마다 목록을 다시 만듦");
                    if (!Read<TextBlock>(w, "geometry").Text.Contains("X " + doc.Page.Elements.Single().Box.X))
                        throw new Exception("드래그 중 좌표 표시가 멈춤");
                    w.Canvas.FixtureEnd(new Point(180, 150));
                    doc.Change(p =>
                    {
                        Array.Fill(p.Base.Data, (byte)255);
                        p.Elements.Clear();
                        p.Selected = null;
                        for (int y = 20; y < 60; y++)
                        for (int x = 20; x < 60; x++)
                            p.Base.Data[(y * p.W + x) * 4] = 0;
                    });
                    w.Changed();
                    Raster original = Shown();
                    w.Canvas.StrokeWidth = 20;
                    w.Canvas.EraserScope = EraserScope.Base;
                    w.Canvas.FixtureBegin("eraser", new Point(40, 40));
                    Raster erased = Shown();
                    if (erased.Same(original))
                        throw new Exception("지우개 첫 표시 누락");
                    w.Canvas.FixtureMove(new Point(55, 40));
                    if (Shown().Same(erased))
                        throw new Exception("지우개 진행 표시가 옛 비트맵에 머묾");
                    w.Canvas.Cancel();
                    if (!Shown().Same(original))
                        throw new Exception("지우개 취소 표시 복원 실패");
                    doc.Change(p => p.Selection = new Box(20, 20, 40, 40));
                    w.Changed();
                    w.Canvas.FixtureBegin("select", new Point(30, 30));
                    Raster lifted = Shown();
                    w.Canvas.FixtureMove(new Point(80, 70));
                    if (Shown().Same(lifted))
                        throw new Exception("픽셀 이동 진행 표시 누락");
                    w.Canvas.Cancel();
                }
                finally
                {
                    w.Canvas.Cancel();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V18 테마 저장: 재시작 유지·시스템 추종·손상 파일이어도 시작", () =>
            {
                string profile = Path.Combine(root, "v18-theme"),
                    path = Path.Combine(profile, "theme.json");
                void Start(Action<EditorWindow> body)
                {
                    EditorWindow w = new EditorWindow(profile, false);
                    try
                    {
                        w.Show();
                        Pump();
                        body(w);
                    }
                    finally
                    {
                        Dispose(w);
                        w.Close();
                    }
                }
                void Default()
                {
                    Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                    Skin.SetLight(false);
                }
                Default();
                Start(w =>
                {
                    if (Skin.IsLight || File.Exists(path))
                        throw new Exception("저장값 없는 첫 시작이 기본 다크가 아님");
                    ChooseTheme(w, "라이트");
                });
                foreach (
                    (string label, string key, Avalonia.Styling.ThemeVariant variant) in new[]
                    {
                        ("라이트", "light", Avalonia.Styling.ThemeVariant.Light),
                        ("다크", "dark", Avalonia.Styling.ThemeVariant.Dark),
                        ("시스템 설정", "system", Avalonia.Styling.ThemeVariant.Default),
                    }
                )
                {
                    Default();
                    Start(w => ChooseTheme(w, label));
                    Default();
                    if (key == "dark")
                        Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                    Start(w =>
                    {
                        if (
                            Application.Current.RequestedThemeVariant != variant
                            || w.RequestedThemeVariant != variant
                            || Skin.IsLight != (w.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light)
                        )
                            throw new Exception("재시작 뒤 테마 유지 실패: " + label);
                        MenuItem[] marked = w.BuildThemeMenu()
                            .Items.OfType<MenuItem>()
                            .Where(x => x.Icon != null)
                            .ToArray();
                        if (marked.Length != 1 || !Equals(marked[0].Header, label))
                            throw new Exception("현재 테마 표시 불일치: " + label);
                        if (key == "system")
                            foreach (bool light in new[] { true, false })
                            {
                                Application.Current.RequestedThemeVariant = light
                                    ? Avalonia.Styling.ThemeVariant.Light
                                    : Avalonia.Styling.ThemeVariant.Dark;
                                Pump();
                                if (Skin.IsLight != light)
                                    throw new Exception("실행 중 밝기 변경을 따라가지 않음");
                            }
                    });
                }
                foreach (
                    string broken in new[]
                    {
                        "{",
                        "[]",
                        "{\"theme\":\"neon\"}",
                        "{\"theme\":3}",
                        new string(' ', 16385),
                    }
                )
                {
                    Default();
                    File.WriteAllText(path, broken);
                    Start(w =>
                    {
                        if (
                            Skin.IsLight
                            || !Read<TextBlock>(w, "status").Text.Contains("테마")
                            || File.ReadAllText(path) != broken
                        )
                            throw new Exception("손상된 테마 파일의 기본 시작/안내/보존 실패: " + broken.Trim());
                    });
                }
            });
            Check("V18 파일 끌어다 놓기: 새 탭·삽입·혼합·실패 안내·차단", () =>
            {
                string folder = Path.Combine(root, "v18-drop-files");
                Directory.CreateDirectory(folder);
                string File1(string name, Action<string> write)
                {
                    string path = Path.Combine(folder, name);
                    write(path);
                    return path;
                }
                void Png(string path)
                {
                    using Bitmap bitmap = new Raster(30, 20).ToBitmapSource();
                    bitmap.Save(path, PngBitmapEncoderOptions.Default);
                }
                string first = File1("첫째.PNG", Png),
                    second = File1("둘째.png", Png),
                    project = File1("문서.pickcanvas", x =>
                        PageStore.SaveProject(new Document("문서", new Raster(50, 40)).Page, x)
                    ),
                    text = File1("메모.txt", x => File.WriteAllText(x, "x")),
                    broken = File1("깨진.png", x => File.WriteAllText(x, "not an image")),
                    directory = Path.Combine(folder, "폴더");
                Directory.CreateDirectory(directory);
                EditorWindow w = new EditorWindow(Path.Combine(root, "v18-drop"), false);
                try
                {
                    w.Width = 1280;
                    w.Height = 800;
                    w.Show();
                    Pump();
                    Grid area = Read<Grid>(w, "dropArea"),
                        overlay = Read<Grid>(w, "dropOverlay");
                    Point At(double part) =>
                        area.TranslatePoint(new Point(area.Bounds.Width * part, area.Bounds.Height / 2), w).Value;
                    IDataTransfer Data(params string[] paths)
                    {
                        DataTransfer data = new DataTransfer();
                        foreach (string path in paths)
                        {
                            Task<IStorageFolder> d = w.StorageProvider.TryGetFolderFromPathAsync(new Uri(path));
                            Task<IStorageFile> f = w.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
                            WaitUi(Task.WhenAll(d, f));
                            data.Add(DataTransferItem.CreateFile((IStorageItem)f.Result ?? d.Result));
                        }
                        return data;
                    }
                    void Raise(Avalonia.Input.Raw.RawDragEventType type, Point at, IDataTransfer data) =>
                        Avalonia.Headless.HeadlessWindowExtensions.DragDrop(
                            w,
                            at,
                            type,
                            data,
                            DragDropEffects.Copy | DragDropEffects.Move,
                            RawInputModifiers.None
                        );
                    void Idle()
                    {
                        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                        do
                        {
                            Pump();
                            System.Threading.Thread.Sleep(1);
                        } while (
                            w.ModalDepth > 0 && w.OwnedWindows.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(5)
                        );
                        Pump();
                    }
                    void Drop(Point at, params string[] paths)
                    {
                        IDataTransfer data = Data(paths);
                        Raise(Avalonia.Input.Raw.RawDragEventType.DragEnter, at, data);
                        Raise(Avalonia.Input.Raw.RawDragEventType.DragOver, at, data);
                        if (!overlay.IsVisible)
                            throw new Exception("놓을 위치 안내 누락");
                        Raise(Avalonia.Input.Raw.RawDragEventType.Drop, at, data);
                        if (overlay.IsVisible)
                            throw new Exception("놓은 뒤 안내 잔류");
                        Idle();
                    }
                    Document start = w.Active.Document;
                    IDataTransfer hover = Data(first);
                    foreach (double part in new[] { .25, .75 })
                    {
                        Raise(Avalonia.Input.Raw.RawDragEventType.DragEnter, At(part), hover);
                        Raise(Avalonia.Input.Raw.RawDragEventType.DragOver, At(part), hover);
                        Pump();
                        if (
                            !overlay.IsVisible
                            || ReferenceEquals(Read<Border>(w, "dropInsert").BorderBrush, Skin.Accent) != (part > .5)
                            || ReferenceEquals(Read<Border>(w, "dropOpen").BorderBrush, Skin.Accent) != (part < .5)
                        )
                            throw new Exception("놓을 영역 강조 불일치");
                        foreach (bool light in new[] { false, true })
                        {
                            Action restore = UseTheme(w, light);
                            Render(
                                (Control)w.Content,
                                "v18-drop-" + (light ? "light" : "dark") + (part > .5 ? "-insert" : "-open")
                            );
                            restore();
                        }
                    }
                    Raise(Avalonia.Input.Raw.RawDragEventType.DragLeave, At(.75), hover);
                    if (overlay.IsVisible || w.Entries.Count != 1 || start.Dirty)
                        throw new Exception("끌기 취소가 안내/문서를 남김");
                    Drop(At(.25), first, second);
                    if (
                        w.Entries.Count != 3
                        || w.Active.Title != "둘째.png"
                        || w.Active.Document.Page.W != 30
                        || w.Active.Document.Dirty
                        || start.Dirty
                    )
                        throw new Exception("여러 이미지 새 탭 열기 실패");
                    Drop(new Point(200, 60), project);
                    if (w.Entries.Count != 4 || w.Active.ProjectPath != project || w.Active.Document.Dirty)
                        throw new Exception("탭 줄에 놓은 편집 파일 열기 실패");
                    w.Activate(w.Entries[0]);
                    int undo = start.UndoCount;
                    Drop(At(.75), project, first, second);
                    if (
                        start.Page.Elements.Count != 2
                        || start.Page.Elements.Any(x => x.Kind != "image")
                        || start.UndoCount != undo + 2
                        || w.Entries.Count != 5
                        || w.Active.ProjectPath != project
                    )
                        throw new Exception("이미지 삽입과 편집 파일 새 탭 혼합 실패");
                    w.Activate(w.Entries[0]);
                    int count = w.Entries.Count;
                    Drop(At(.25), text, broken, directory, first);
                    if (w.Entries.Count != count + 1 || w.ModalDepth != 1)
                        throw new Exception("실패한 파일이 나머지 열기를 막음");
                    string message = w
                        .OwnedWindows.Single()
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "dialog-message")
                        .Text;
                    if (
                        !message.Contains("4개 중 3개")
                        || !message.Contains("메모.txt")
                        || !message.Contains("깨진.png")
                        || !message.Contains("폴더")
                    )
                        throw new Exception("실패 안내 누락: " + message);
                    count = w.Entries.Count;
                    IDataTransfer blocked = Data(first);
                    Raise(Avalonia.Input.Raw.RawDragEventType.DragEnter, At(.25), blocked);
                    Raise(Avalonia.Input.Raw.RawDragEventType.Drop, At(.25), blocked);
                    Pump();
                    if (overlay.IsVisible || w.Entries.Count != count)
                        throw new Exception("대화상자가 열린 동안 파일을 받음");
                    w.OwnedWindows.Single().Close();
                    Pump();
                    DataTransfer words = new DataTransfer();
                    words.Add(DataTransferItem.CreateText("글자"));
                    Raise(Avalonia.Input.Raw.RawDragEventType.DragEnter, At(.25), words);
                    if (overlay.IsVisible)
                        throw new Exception("파일이 아닌 자료를 받음");
                    w.Activate(w.Entries[0]);
                    w.Canvas.FixtureBegin("rectangle", new Point(300, 300));
                    Raise(Avalonia.Input.Raw.RawDragEventType.DragEnter, At(.25), blocked);
                    if (overlay.IsVisible)
                        throw new Exception("그리는 중 파일을 받음");
                    w.Canvas.Cancel();
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V18 화면 정리: 필요한 옵션만·이력 버튼 상태·탭 화살표·라이트 선 색", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v18-layout"), false);
                try
                {
                    w.Width = 1280;
                    w.Height = 800;
                    w.Show();
                    Pump();
                    Document doc = w.Active.Document;
                    Button undo = Read<Button>(w, "undoButton"),
                        redo = Read<Button>(w, "redoButton"),
                        previous = Read<Button>(w, "tabPrevious"),
                        next = Read<Button>(w, "tabNext");
                    if (previous.IsVisible || next.IsVisible)
                        throw new Exception("첫 표시에서 탭 화살표 잔류");
                    void Options(string state, bool color, bool width)
                    {
                        Pump();
                        if (
                            Read<Control>(w, "colorOptions").IsVisible != color
                            || Read<Control>(w, "widthOptions").IsVisible != width
                            || (Read<TextBlock>(w, "optionsHint").IsVisible ? 1 : 0)
                                + (Read<StackPanel>(w, "startOptions").IsVisible ? 1 : 0)
                                != (!color && !width ? 1 : 0)
                            || Read<StackPanel>(w, "startOptions").IsVisible != (state == "move")
                        )
                            throw new Exception("도구 옵션 표시 불일치: " + state);
                    }
                    foreach (
                        (string tool, bool color, bool width) in new[]
                        {
                            ("move", false, false),
                            ("select", false, false),
                            ("eyedropper", true, false),
                            ("brush", true, true),
                            ("highlighter", true, true),
                            ("eraser", false, true),
                            ("text", true, false),
                            ("line", true, true),
                            ("rectangle", true, true),
                            ("ellipse", true, true),
                            ("arrow", true, true),
                        }
                    )
                    {
                        Invoke(w, "SelectTool", tool);
                        Options(tool, color, width);
                    }
                    Invoke(w, "SelectTool", "move");
                    if (undo.IsEnabled || redo.IsEnabled)
                        throw new Exception("이력 없는 문서의 실행 취소/다시 실행이 켜짐");
                    foreach (
                        (string kind, bool color, bool width) in new[]
                        {
                            ("rectangle", true, true),
                            ("text", true, false),
                            ("image", false, false),
                        }
                    )
                    {
                        doc.Change(p =>
                        {
                            p.Elements.Clear();
                            Element el = new Element
                            {
                                Kind = kind,
                                Box = new Box(10, 10, 40, 30),
                                Text = kind == "text" ? "글" : "",
                                Raster = kind == "image" ? new Raster(4, 3) : null,
                            };
                            p.Elements.Add(el);
                            p.Selected = el.Id;
                        });
                        w.Changed();
                        Options("선택 " + kind, color, width);
                    }
                    if (!undo.IsEnabled)
                        throw new Exception("실행 취소가 켜지지 않음");
                    Invoke(w, "Undo");
                    if (!redo.IsEnabled)
                        throw new Exception("다시 실행이 켜지지 않음");
                    if (previous.IsVisible || next.IsVisible)
                        throw new Exception("넘치지 않는 탭 줄에 화살표 표시");
                    foreach (bool light in new[] { false, true })
                    {
                        Action restore = UseTheme(w, light);
                        Render((Control)w.Content, "v18-workbench-" + (light ? "light" : "dark") + "-1280");
                        restore();
                    }
                    for (int i = 0; i < 8; i++)
                        w.PasteRaster(new Raster(16, 16), true);
                    Pump();
                    if (!previous.IsVisible || !next.IsVisible || !previous.IsEnabled || next.IsEnabled)
                        throw new Exception("넘친 탭 줄의 화살표 상태 불일치");
                    double Luma(IBrush brush)
                    {
                        Color c = ((ISolidColorBrush)brush).Color;
                        return (c.R * .2126 + c.G * .7152 + c.B * .0722) / 255;
                    }
                    foreach (bool light in new[] { true, false })
                    {
                        Action restore = UseTheme(w, light);
                        if (
                            Luma(Skin.Line) > .6 != light
                            || Luma(Skin.Edge) > .6 != light
                            || Luma(Skin.Stage) > .6 != light
                        )
                            throw new Exception("선/작업 영역 색이 테마를 따르지 않음");
                        restore();
                    }
                    w.Width = 900;
                    Pump();
                    foreach (bool light in new[] { false, true })
                    {
                        Action restore = UseTheme(w, light);
                        Render((Control)w.Content, "v18-workbench-" + (light ? "light" : "dark") + "-900");
                        restore();
                    }
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V21 바탕 밝기에 맞춘 기본색·고른 색 유지·글자 대비 안내와 확정 키", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v21-ink"), false);
                try
                {
                    double Luma(Ink ink) => ink.R * .2126 + ink.G * .7152 + ink.B * .0722;
                    Raster Dark()
                    {
                        Raster r = new Raster(300, 200);
                        for (int i = 0; i < r.Data.Length; i += 4)
                            r.Data[i] = r.Data[i + 1] = r.Data[i + 2] = 24;
                        return r;
                    }
                    w.PasteRaster(new Raster(300, 200), true);
                    TabEntry bright = w.Active;
                    w.PasteRaster(Dark(), true);
                    TabEntry dark = w.Active;
                    w.Show();
                    Pump();
                    if (Luma(w.Canvas.Ink) < .9)
                        throw new Exception("어두운 바탕의 기본색이 밝지 않음");
                    w.Activate(bright);
                    if (Luma(w.Canvas.Ink) > .3)
                        throw new Exception("밝은 바탕의 기본색이 어둡지 않음");
                    Element Draft() => Read<Element>(w, "editingElement");
                    string Status() => Read<TextBlock>(w, "status").Text;
                    Invoke(w, "SelectTool", "text");
                    w.EditText(null, new Point(20, 20));
                    if (Luma(Draft().Ink) > .3 || Status().Contains("비슷하여"))
                        throw new Exception("흰 바탕의 새 글자가 어둡게 시작하지 않음");
                    Invoke(w, "CancelText");
                    w.PasteRaster(Dark(), false);
                    bright.Document.Page.Elements[0].Box = new Box(100, 60, 200, 140);
                    bright.Document.Page.Elements[0].Clip = null;
                    w.Changed();
                    Invoke(w, "SelectTool", "text");
                    w.EditText(null, new Point(120, 90));
                    if (Luma(Draft().Ink) < .9)
                        throw new Exception("어두운 삽입 이미지 위 글자가 밝게 시작하지 않음");
                    Invoke(w, "CancelText");
                    w.EditText(null, new Point(10, 10));
                    if (Luma(Draft().Ink) > .3)
                        throw new Exception("같은 문서의 흰 부분에서 어두운 글자로 돌아오지 않음");
                    Invoke(w, "CancelText");
                    bright.Document.Page.Selected = null;
                    w.Changed();
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    Invoke(w, "SelectTool", "brush");
                    Click(w, "color-button");
                    Hex(palette, "#CC2255");
                    palette.Close(true);
                    Pump();
                    w.Activate(dark);
                    if (Luma(w.Canvas.Ink) < .9)
                        throw new Exception("취소한 색을 고른 색으로 기억함");
                    w.Activate(bright);
                    Click(w, "color-button");
                    Hex(palette, "#FFFFFF");
                    palette.Close(false);
                    Pump();
                    w.Activate(dark);
                    w.Activate(bright);
                    if (!w.Canvas.Ink.Same(new Ink(1, 1, 1)))
                        throw new Exception("고른 색이 탭 전환으로 바뀜");
                    Invoke(w, "SelectTool", "text");
                    w.EditText(null, new Point(10, 10));
                    if (!Draft().Ink.Same(new Ink(1, 1, 1)) || !Status().Contains("비슷하여"))
                        throw new Exception("고른 흰색 유지 또는 흰 바탕 대비 안내 누락");
                    Invoke(w, "CancelText");
                    w.EditText(null, new Point(120, 90));
                    if (Status().Contains("비슷하여"))
                        throw new Exception("어두운 바탕의 흰 글자에 잘못된 안내");
                    Invoke(w, "CancelText");
                    KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                    w.EditText(null, new Point(10, 150));
                    Pump();
                    TextBox edit = Read<TextBox>(w, "textEditor");
                    edit.Text = "확정";
                    edit.CaretIndex = 2;
                    void Enter(KeyModifiers keys)
                    {
                        edit.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = edit,
                                Key = Key.Enter,
                                KeyModifiers = keys,
                            }
                        );
                        Pump();
                    }
                    Enter(KeyModifiers.None);
                    if (w.EditingTextElementId == null || edit.Text.Trim() != "확정" || edit.Text.Length <= 2)
                        throw new Exception("Enter 줄바꿈 실패");
                    edit.Text = "확정";
                    Enter(command);
                    if (w.EditingTextElementId != null || bright.Document.Page.Elements.Last().Text != "확정")
                        throw new Exception("보조 키+Enter가 확정하지 않음");
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V21 형광펜 별도 색·두께, 그리기 도구의 선택 해제, 지우개 기본 전체", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v21-tools"), false);
                try
                {
                    w.PasteRaster(new Raster(300, 200), true);
                    w.Width = 1280;
                    w.Height = 800;
                    w.Show();
                    Pump();
                    Document doc = w.Active.Document;
                    Slider slider = Read<Slider>(w, "widthSlider");
                    Invoke(w, "SelectTool", "brush");
                    Ink pen = w.Canvas.Ink.Clone();
                    if (slider.Value != 8 || w.Canvas.StrokeWidth != 8)
                        throw new Exception("펜 기본 두께 불일치");
                    Invoke(w, "SelectTool", "highlighter");
                    Ink marker = w.Canvas.Ink.Clone();
                    if (
                        marker.Same(pen)
                        || marker.R < .9
                        || marker.B > .2
                        || slider.Value != 24
                        || w.Canvas.StrokeWidth != 24
                    )
                        throw new Exception("형광펜 기본색/두께 불일치");
                    slider.Value = 30;
                    ColorFlyout palette = Read<ColorFlyout>(w, "colorFlyout");
                    Click(w, "color-button");
                    Hex(palette, "#55FF99");
                    palette.Close(false);
                    Pump();
                    marker = w.Canvas.Ink.Clone();
                    Invoke(w, "SelectTool", "brush");
                    if (!w.Canvas.Ink.Same(pen) || w.Canvas.StrokeWidth != 8 || slider.Value != 8)
                        throw new Exception("형광펜 설정이 펜에 섞임");
                    Invoke(w, "SelectTool", "highlighter");
                    if (!w.Canvas.Ink.Same(marker) || w.Canvas.StrokeWidth != 30 || slider.Value != 30)
                        throw new Exception("형광펜 설정을 기억하지 않음");
                    Invoke(w, "SelectTool", "move");
                    doc.Change(p =>
                    {
                        Element el = new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(200, 20, 60, 50),
                            LineWidth = 40,
                            Ink = new Ink(0, 0, 1),
                        };
                        p.Elements.Add(el);
                        p.Selected = el.Id;
                    });
                    w.Changed();
                    Guid id = doc.Page.Elements[0].Id;
                    if (slider.Value != 40 || w.Canvas.StrokeWidth != 8)
                        throw new Exception("선택 요소의 두께가 도구 두께를 덮음");
                    Page before = doc.Page.Clone();
                    Invoke(w, "SelectTool", "brush");
                    if (doc.Page.Selected.HasValue || slider.Value != 8)
                        throw new Exception("펜 선택 뒤 이전 요소가 선택된 채 남음");
                    Click(w, "color-button");
                    Hex(palette, "#AA3300");
                    palette.Close(false);
                    Pump();
                    if (!doc.Page.Elements[0].Same(before.Elements[0]))
                        throw new Exception("펜 색 변경이 이전 요소의 색을 바꿈");
                    w.Canvas.FixtureGesture("highlighter", new Point(20, 180), new Point(60, 180), KeyModifiers.None);
                    Pump();
                    if (!w.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "형광펜 획"))
                        throw new Exception("목록에서 형광펜 획이 구분되지 않음");
                    Invoke(w, "SelectTool", "brush");
                    Click(w, "paint-scope-element");
                    if (doc.Page.Selected != id)
                        throw new Exception("선택 요소 범위에서 직전 선택을 되살리지 않음");
                    Click(w, "paint-scope-all");
                    Invoke(w, "SelectTool", "rectangle");
                    if (doc.Page.Selected.HasValue)
                        throw new Exception("도형 도구가 선택을 해제하지 않음");
                    w.Canvas.FixtureGesture("brush", new Point(30, 100), new Point(150, 100), KeyModifiers.None);
                    Raster drawn = doc.Page.Render();
                    int at = (100 * drawn.W + 90) * 4;
                    if (drawn.Data[at + 1] > 200)
                        throw new Exception("펜 획 fixture 누락");
                    Invoke(w, "SelectTool", "eraser");
                    w.Canvas.FixtureGesture("eraser", new Point(90, 80), new Point(90, 120), KeyModifiers.None);
                    if (doc.Page.Render().Data[at + 1] != 255)
                        throw new Exception("기본 지우개로 펜 획이 지워지지 않음");
                }
                finally
                {
                    Read<ColorFlyout>(w, "colorFlyout").Close(true);
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V21 새 이미지 크기 버튼·탭 이름과 표시·환경설정 Esc·캔버스 메뉴·도움말 문구", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v21-dialogs"), false);
                try
                {
                    w.Show();
                    Pump();
                    int count = w.Entries.Count;
                    Invoke(w, "NewImage");
                    Pump();
                    Window dialog = w.OwnedWindows.Single();
                    Click(dialog, "size-preset-1920x1080");
                    string info = dialog
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "size-info")
                        .Text;
                    if (info.Contains("현재") || !info.Contains("1920 × 1080") || !info.Contains("16:9"))
                        throw new Exception("새 이미지 안내 불일치: " + info);
                    Click(dialog, "size-apply");
                    Pump();
                    if (
                        w.Entries.Count != count + 1
                        || w.Active.Document.Page.W != 1920
                        || w.Active.Document.Page.H != 1080
                        || w.Active.Title != "새 이미지 2"
                        || w.Active.Document.Title != w.Active.Title
                    )
                        throw new Exception("고른 크기 또는 구분되는 탭 이름으로 만들지 않음");
                    Invoke(w, "Settings");
                    Pump();
                    dialog = w.OwnedWindows.Single();
                    TextBox hotkey = dialog.GetVisualDescendants().OfType<HotkeyField>().First();
                    void Escape(Control target)
                    {
                        target.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Source = target,
                                Key = Key.Escape,
                            }
                        );
                        Pump();
                    }
                    hotkey.Focus();
                    Pump();
                    Escape(hotkey);
                    if (w.OwnedWindows.Count != 1)
                        throw new Exception("단축키 입력 취소가 환경설정을 닫음");
                    Escape((Control)dialog.Content);
                    if (w.OwnedWindows.Count != 0 || w.ModalDepth != 0)
                        throw new Exception("환경설정이 Esc로 닫히지 않음");
                    string[] menu = w
                        .Canvas.ContextMenu.Items.OfType<MenuItem>()
                        .Select(x => x.Header as string)
                        .ToArray();
                    foreach (string name in new[] { "이미지 복사", "붙여넣기", "이미지 삽입…", "캔버스 크기…" })
                        if (!menu.Contains(name))
                            throw new Exception("캔버스 메뉴 누락: " + name);
                    string[] keys = w.BuildCaptureMenu()
                        .Items.OfType<MenuItem>()
                        .Select(x => x.InputGesture?.ToString())
                        .ToArray();
                    if (
                        keys.Length != 3
                        || OperatingSystem.IsMacOS()
                            && (keys[0] == null || !keys[0].Contains("Shift") || !keys[0].EndsWith("2"))
                    )
                        throw new Exception("캡처 메뉴 단축키 표시 누락: " + String.Join(" / ", keys));
                    Invoke(w, "Help");
                    Pump();
                    dialog = w.OwnedWindows.Single();
                    if (
                        dialog
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(x => x.Text != null && (x.Text.Contains("미리보기") || x.Text.Contains("편집 코어")))
                    )
                        throw new Exception("도움말에 개발용 문구 잔류");
                    dialog.Close();
                    Pump();
                    w.Width = 1280;
                    w.Height = 800;
                    for (int i = 0; i < 7; i++)
                        w.PasteRaster(new Raster(16, 16), true);
                    Pump();
                    if (w.Entries.Select(x => x.Title).Distinct().Count() != w.Entries.Count)
                        throw new Exception("같은 이름의 탭이 구분되지 않음");
                    w.Width = 900;
                    Pump();
                    Pump();
                    ScrollViewer strip = Read<ScrollViewer>(w, "tabScroll");
                    Control tile = Read<StackPanel>(w, "tabs").Children.Single(x => x.Tag == w.Active);
                    Rect shown = BoundsIn(tile, strip);
                    if (shown.Left < -.5 || shown.Right > strip.Bounds.Width + .5)
                        throw new Exception("창을 줄인 뒤 현재 탭이 잘림: " + shown + " / " + strip.Bounds.Width);
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V22 글자 두 번 눌러 수정·메뉴 수정·픽셀 영역 정보·흰 바탕 선택 테두리", () =>
            {
                EditorWindow w = new EditorWindow(Path.Combine(root, "v22-text"), false);
                try
                {
                    w.PasteRaster(new Raster(300, 200), true);
                    Document doc = w.Active.Document;
                    doc.Change(p =>
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "text",
                                Text = "처음",
                                Box = new Box(40, 40, 160, 40),
                                Ink = new Ink(0, 0, 0),
                            }
                        )
                    );
                    w.Changed();
                    w.Show();
                    Pump();
                    Guid id = doc.Page.Elements[0].Id;
                    int undo = doc.UndoCount;
                    Point at = w
                        .Canvas.TranslatePoint(
                            new Point(CanvasView.Padding + 60 * w.Canvas.Zoom, CanvasView.Padding + 60 * w.Canvas.Zoom),
                            w
                        )
                        .Value;
                    void Press()
                    {
                        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(
                            w,
                            at,
                            MouseButton.Left,
                            RawInputModifiers.None
                        );
                        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(
                            w,
                            at,
                            MouseButton.Left,
                            RawInputModifiers.None
                        );
                        Pump();
                    }
                    Press();
                    if (w.EditingTextElementId != null || doc.Page.Selected != id)
                        throw new Exception("한 번 누르기가 선택 대신 편집을 엶");
                    Press();
                    if (w.EditingTextElementId != id)
                        throw new Exception("두 번 누르기로 글자를 편집하지 못함");
                    Read<TextBox>(w, "textEditor").Text = "고침";
                    if (
                        !w.CommitText()
                        || doc.Page.Elements.Single().Text != "고침"
                        || doc.UndoCount != undo + 1
                        || w.Canvas.Tool != "move"
                    )
                        throw new Exception("다시 편집한 글자의 확정/한 Undo/도구 유지 실패");
                    MenuItem edit = w.BuildElementMenu(w.Active, doc, id)
                        .Items.OfType<MenuItem>()
                        .Single(x => Equals(x.Header, "텍스트 수정"));
                    edit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    Pump();
                    if (w.EditingTextElementId != id)
                        throw new Exception("메뉴로 글자를 편집하지 못함");
                    Invoke(w, "CancelText");
                    if (ToolTip.GetTip(w.Canvas) != null)
                        throw new Exception("캔버스를 가리는 도움말 잔류");
                    ContextMenu capture = w.BuildCaptureMenu();
                    Invoke(w, "OpenMenu", capture);
                    Pump();
                    foreach (MenuItem item in capture.Items.OfType<MenuItem>())
                    {
                        Rect row = BoundsIn(item, capture);
                        TextBlock[] texts = item.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Where(x => x.IsEffectivelyVisible && !String.IsNullOrEmpty(x.Text))
                            .ToArray();
                        if (texts.Length < 2)
                            throw new Exception("캡처 메뉴 단축키 글자 누락");
                        foreach (TextBlock text in texts)
                        {
                            Rect box = BoundsIn(text, capture);
                            if (
                                box.Right > row.Right - 4
                                || box.Width + .5 < text.TextLayout.WidthIncludingTrailingWhitespace
                            )
                                throw new Exception(
                                    "캡처 메뉴 글자 잘림: "
                                        + text.Text
                                        + " "
                                        + box
                                        + " / "
                                        + row
                                        + " / "
                                        + text.TextLayout.Width
                                );
                        }
                    }
                    capture.Close();
                    Pump();
                    Invoke(w, "SelectTool", "select");
                    w.Canvas.FixtureGesture("select", new Point(100, 110), new Point(220, 170), KeyModifiers.None);
                    Pump();
                    if (
                        Read<TextBlock>(w, "info").Text != "픽셀 영역"
                        || !Read<TextBlock>(w, "geometry").Text.StartsWith("120 × 60 px")
                    )
                        throw new Exception(
                            "픽셀 영역 정보 누락: "
                                + Read<TextBlock>(w, "info").Text
                                + " / "
                                + Read<TextBlock>(w, "geometry").Text
                        );
                    Raster shown = Snapshot(w.Canvas);
                    int dark = 0;
                    int top = (int)Math.Round(CanvasView.Padding + 110 * w.Canvas.Zoom),
                        left = (int)Math.Round(CanvasView.Padding + 100 * w.Canvas.Zoom);
                    for (int y = top - 1; y <= top + 1; y++)
                    for (int x = left + 10; x < left + 60; x++)
                    {
                        int i = (y * shown.W + x) * 4;
                        if (shown.Data[i] + shown.Data[i + 1] + shown.Data[i + 2] < 540)
                            dark++;
                    }
                    if (dark < 15)
                        throw new Exception("흰 바탕에서 선택 테두리가 보이지 않음: " + dark);
                }
                finally
                {
                    Dispose(w);
                    w.Close();
                }
            });
            Check("V24 빈 문서의 시작 안내·강조 버튼 하나·캔버스 테두리와 선택 구분", () =>
            {
                foreach (bool light in new[] { false, true })
                {
                    EditorWindow w = new EditorWindow(Path.Combine(root, "v24-start-" + light), false);
                    Action restoreTheme = null;
                    try
                    {
                        restoreTheme = UseTheme(w, light);
                        w.Width = 900;
                        w.Height = 600;
                        w.Show();
                        Pump();
                        StackPanel start = Read<StackPanel>(w, "startOptions");
                        Button capture = Read<Button>(w, "captureButton"),
                            save = Read<Button>(w, "saveButton");
                        IBrush strong = Read<IBrush>(w, "strongSurface");
                        void State(bool untouched, string at)
                        {
                            if (
                                start.IsVisible != untouched
                                || (capture.Background == strong) != untouched
                                || (save.Background == strong) == untouched
                            )
                                throw new Exception("시작 안내/강조 버튼 상태 불일치: " + at);
                        }
                        State(true, "처음");
                        Button[] rows = start.Children.OfType<Button>().ToArray();
                        if (rows.Length != 3)
                            throw new Exception("시작 항목 수 " + rows.Length);
                        foreach (Button row in rows)
                        {
                            TextBlock[] texts = row.GetVisualDescendants().OfType<TextBlock>().ToArray();
                            if (texts.Length != 2 || texts.Any(x => String.IsNullOrEmpty(x.Text)))
                                throw new Exception("시작 항목 이름/단축키 누락");
                            foreach (TextBlock text in texts)
                            {
                                Rect box = BoundsIn(text, row);
                                if (
                                    box.Left < 0
                                    || box.Right > row.Bounds.Width - 4
                                    || box.Width + .5 < text.TextLayout.WidthIncludingTrailingWhitespace
                                )
                                    throw new Exception(
                                        "시작 항목 글자 잘림: " + text.Text + " " + box + " / " + row.Bounds.Width
                                    );
                            }
                            if (BoundsIn(texts[0], row).Right > BoundsIn(texts[1], row).Left)
                                throw new Exception("시작 항목 글자 겹침: " + texts[0].Text);
                        }
                        // 가장자리를 가리킬 때만 로즈로 바뀌는지 실제 픽셀로 본다.
                        bool Rose()
                        {
                            Raster shown = Snapshot(w.Canvas);
                            int at = ((int)CanvasView.Padding * shown.W + (int)CanvasView.Padding) * 4;
                            return shown.Data[at] > shown.Data[at + 1] + 40;
                        }
                        Point canvasAt(double x, double y) =>
                            w
                                .Canvas.TranslatePoint(
                                    new Point(
                                        CanvasView.Padding + x * w.Canvas.Zoom,
                                        CanvasView.Padding + y * w.Canvas.Zoom
                                    ),
                                    w
                                )
                                .Value;
                        void Hover(Point p)
                        {
                            Avalonia.Headless.HeadlessWindowExtensions.MouseMove(w, p, RawInputModifiers.None);
                            Pump();
                        }
                        Hover(canvasAt(200, 150));
                        if (Rose())
                            throw new Exception("가리키지 않은 캔버스 손잡이가 선택처럼 강조됨");
                        Hover(canvasAt(0, 0));
                        if (!Rose())
                            throw new Exception("가리킨 캔버스 손잡이가 강조되지 않음");
                        Hover(new Point(450, 20));
                        if (Rose())
                            throw new Exception("캔버스를 벗어난 뒤 강조 잔류");
                        Render((Control)w.Content, "start-" + (light ? "light" : "dark"));
                        Click(w, "tool-brush");
                        Pump();
                        if (start.IsVisible)
                            throw new Exception("그리기 도구에서 시작 안내 잔류");
                        Click(w, "tool-move");
                        Pump();
                        State(true, "도구 복귀");
                        w.Active.Document.Change(p =>
                            p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(20, 20, 60, 40) })
                        );
                        w.Changed();
                        Pump();
                        State(false, "그린 뒤");
                        Invoke(w, "Undo");
                        Pump();
                        State(false, "되돌린 뒤");
                        w.PasteRaster(new Raster(64, 48), true);
                        Pump();
                        State(false, "연 이미지");
                    }
                    finally
                    {
                        restoreTheme?.Invoke();
                        Dispose(w);
                        w.Close();
                    }
                }
            });
            Check("V25 Finder로 연 파일의 시작 전·대화 상자 대기, 이미 연 편집 파일로 이동, 실패 안내와 새 형식", () =>
            {
                string folder = Path.Combine(root, "v25-files");
                Directory.CreateDirectory(folder);
                string project = Path.Combine(folder, "문서.pickcanvas"),
                    webp = Path.Combine(folder, "그림.webp"),
                    jfif = Path.Combine(folder, "사진.jfif"),
                    broken = Path.Combine(folder, "깨진.webp");
                PageStore.SaveProject(new Document("문서", new Raster(50, 40)).Page, project);
                PageStore.SaveImage(new Page(new Raster(30, 20)), webp, "WEBP", 1);
                PageStore.SaveImage(new Page(new Raster(20, 30)), jfif, "JPEG");
                File.WriteAllText(broken, "x");
                EditorWindow w = new EditorWindow(Path.Combine(root, "v25-open"), false);
                try
                {
                    void Until(Func<bool> done, string what)
                    {
                        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                        while (!done())
                        {
                            if (watch.Elapsed > TimeSpan.FromSeconds(8))
                                throw new Exception(what + " 시간 초과");
                            Pump();
                            System.Threading.Thread.Sleep(5);
                        }
                        Pump();
                    }
                    void Open(params string[] paths) => w.OpenFromSystem(paths.Select(x => (Path.GetFileName(x), x)));
                    Open(project);
                    Pump();
                    if (w.Entries.Count != 1)
                        throw new Exception("창 준비 전에 탭을 엶");
                    w.Show();
                    Until(() => w.Entries.Count == 2 && w.ModalDepth == 0, "편집 파일 열기");
                    if (w.Active.ProjectPath != project || w.Active.Document.Dirty)
                        throw new Exception("넘겨받은 편집 파일을 열지 않음");
                    TabEntry opened = w.Active;
                    Invoke(w, "NewImage");
                    Pump();
                    Window dialog = w.OwnedWindows.Single();
                    Open(webp, jfif);
                    System.Threading.Thread.Sleep(260);
                    Pump();
                    if (w.Entries.Count != 2)
                        throw new Exception("대화 상자가 열린 동안 탭을 바꿈");
                    Click(dialog, "size-cancel");
                    Until(() => w.Entries.Count == 4 && w.ModalDepth == 0, "대기한 파일 열기");
                    if (w.Entries[2].Document.Page.W != 30 || w.Entries[3].Document.Page.H != 30)
                        throw new Exception("WebP/JFIF 내용 불일치");
                    Open(project);
                    Pump();
                    if (w.Entries.Count != 4 || w.Active != opened)
                        throw new Exception("이미 연 편집 파일로 이동하지 않고 다시 엶");
                    Open(broken);
                    Until(() => w.OwnedWindows.Count == 1, "실패 안내");
                    if (w.Entries.Count != 4)
                        throw new Exception("깨진 파일이 탭을 남김");
                    w.OwnedWindows.Single().Close();
                    Pump();
                    foreach ((string title, string expected) in new[] { ("그림.webp", "그림"), ("사진.jfif", "사진") })
                        if (EditorWindow.SuggestedFileName(title) != expected)
                            throw new Exception("저장 이름의 확장자 잔류: " + title);
                }
                finally
                {
                    foreach (Window owned in w.OwnedWindows.ToArray())
                        owned.Close();
                    Dispose(w);
                    w.Close();
                }
            });
            File.WriteAllText(
                Path.Combine(root, "ui-checks.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        pass = checks.Count - failures - filteredOut,
                        fail = failures,
                        notRun = filteredOut,
                        filter = validationFilter,
                        runtimePlatform = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                        assemblySHA256 = Convert
                            .ToHexString(
                                System.Security.Cryptography.SHA256.HashData(
                                    File.ReadAllBytes(typeof(UiValidation).Assembly.Location)
                                )
                            )
                            .ToLowerInvariant(),
                        scope = "Avalonia headless with real Skia render; own fixtures/internal gestures and injected preedit/keys only; client layouts explicitly arranged; render scale samples are not native display DPI; no native OS capture, system clipboard, physical IME or pointer claim",
                        fontFaces,
                        feedbackLayouts,
                        followupLayouts,
                        checks,
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
            return failures;
        }
    }
}
