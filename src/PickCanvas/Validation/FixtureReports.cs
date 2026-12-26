using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public sealed partial class EditorWindow
    {
        internal void StartShutdownCheck(
            string root,
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime
        )
        {
            if (PlatformEnabled)
                throw new InvalidOperationException("격리 프로필이 필요합니다.");
            Directory.CreateDirectory(root);
            Active.Document.Change(p =>
                p.Elements.Add(
                    new Element
                    {
                        Kind = "rectangle",
                        Box = new Box(40, 40, 100, 80),
                        Ink = new Ink(1, 0, 0),
                    }
                )
            );
            Changed();
            int phase = 0,
                requests = 0,
                closings = 0;
            void Write(string name, object data) =>
                File.WriteAllText(
                    Path.Combine(root, name),
                    JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true })
                );
            lifetime.ShutdownRequested += (_, e) =>
            {
                requests++;
                Write("shutdown-request.json", new { requests, e.Cancel });
            };
            Closing += (_, e) =>
            {
                closings++;
                Write("window-closing.json", new { closings, e.Cancel });
            };
            lifetime.Exit += (_, e) =>
                Write(
                    "exit.json",
                    new
                    {
                        requests,
                        closings,
                        e.ApplicationExitCode,
                        phase,
                    }
                );
            AddHandler(
                InputElement.KeyDownEvent,
                (_, e) =>
                {
                    if (e.Key == Key.Tab || e.Key == Key.PageUp || e.Key == Key.PageDown)
                        File.AppendAllText(
                            Path.Combine(root, "tab-key-events.jsonl"),
                            JsonSerializer.Serialize(
                                new
                                {
                                    key = e.Key.ToString(),
                                    modifiers = e.KeyModifiers.ToString(),
                                    route = e.Route.ToString(),
                                    e.Handled,
                                    source = e.Source?.GetType().Name,
                                    active = Active?.Id,
                                }
                            ) + "\n"
                        );
                },
                Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble,
                true
            );
            var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            timer.Tick += delegate
            {
                Window dialog = OwnedWindows.FirstOrDefault(x => x.Title == "미저장 문서");
                if (dialog == null)
                    return;
                int choice = phase == 0 ? 2 : 1;
                Button button = dialog
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(x =>
                        Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "dialog-button-" + choice
                    );
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (phase == 0)
                {
                    phase = 1;
                    Avalonia.Threading.DispatcherTimer.RunOnce(
                        () =>
                            Write(
                                "cancelled.json",
                                new
                                {
                                    alive = !windowClosed,
                                    dirty = Active?.Document?.Dirty,
                                    entries = Entries.Count,
                                    requests,
                                    closings,
                                }
                            ),
                        TimeSpan.FromMilliseconds(180)
                    );
                }
                else
                {
                    phase = 2;
                    timer.Stop();
                }
            };
            timer.Start();
            Write(
                "ready.json",
                new
                {
                    pid = Environment.ProcessId,
                    dirty = Active.Document.Dirty,
                    scope = "Own unsaved fixture only; actual lifetime quit; auto cancel first dialog and discard own fixture on second; no user data/clipboard/capture/global keys",
                }
            );
        }

        internal void StartInteractionCheck(string root)
        {
            if (PlatformEnabled)
                throw new InvalidOperationException("격리 검증 프로필이 필요합니다.");
            Directory.CreateDirectory(root);
            closingAllowed = true;
            FixtureSmoke();
            SelectTool("move");
            Avalonia.Threading.DispatcherTimer.RunOnce(
                () =>
                {
                    Raster original = Active.Document.Page.Base;
                    int originalW = original.W,
                        originalH = original.H,
                        undo = Active.Document.UndoCount;
                    List<object> frames = new List<object>(),
                        pointerEvents = new List<object>();
                    int imageCount = 0;
                    AddHandler(
                        InputElement.PointerPressedEvent,
                        (_, e) =>
                        {
                            Point point = e.GetPosition(Canvas);
                            pointerEvents.Add(
                                new
                                {
                                    kind = "pressed",
                                    canvas = point.ToString(),
                                    window = e.GetPosition(this).ToString(),
                                    screen = Canvas.PointToScreen(point).ToString(),
                                    update = e.GetCurrentPoint(Canvas).Properties.PointerUpdateKind.ToString(),
                                }
                            );
                        },
                        Avalonia.Interactivity.RoutingStrategies.Tunnel,
                        true
                    );
                    AddHandler(
                        InputElement.PointerReleasedEvent,
                        (_, e) =>
                            pointerEvents.Add(
                                new
                                {
                                    kind = "released",
                                    canvas = e.GetPosition(Canvas).ToString(),
                                    window = e.GetPosition(this).ToString(),
                                    update = e.GetCurrentPoint(Canvas).Properties.PointerUpdateKind.ToString(),
                                }
                            ),
                        Avalonia.Interactivity.RoutingStrategies.Tunnel,
                        true
                    );
                    PixelPoint corner = Canvas.PointToScreen(
                        new Point(
                            CanvasView.Padding + originalW * Canvas.Zoom,
                            CanvasView.Padding + originalH * Canvas.Zoom
                        )
                    );
                    PixelPoint client = this.PointToScreen(new Point(0, 0));
                    File.WriteAllText(
                        Path.Combine(root, "interaction-ready.json"),
                        JsonSerializer.Serialize(
                            new
                            {
                                pid = Environment.ProcessId,
                                originalW,
                                originalH,
                                undo,
                                zoom = Canvas.Zoom,
                                screenScale = RenderScaling,
                                cornerX = corner.X,
                                cornerY = corner.Y,
                                clientX = client.X,
                                clientY = client.Y,
                                scope = "Own generated window; capture/clipboard/global keys disabled",
                            }
                        )
                    );
                    bool automatic = Program.Arguments.Contains("--fixture-drag");
                    int step = 0;
                    Avalonia.Threading.DispatcherTimer timer = new Avalonia.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(automatic ? 120 : 20),
                    };
                    timer.Tick += delegate
                    {
                        if (automatic && step <= 6)
                        {
                            if (step == 0)
                                Canvas.FixtureBegin("move", new Point(originalW, originalH));
                            Canvas.FixtureMove(new Point(originalW - (step + 1) * 20, originalH - (step + 1) * 12));
                            step++;
                        }
                        else if (automatic && step == 7)
                        {
                            Canvas.FixtureEnd(new Point(originalW - 140, originalH - 84));
                            step++;
                            File.WriteAllText(
                                Path.Combine(root, "finish.signal"),
                                "Own native production gesture sequence complete"
                            );
                        }
                        Box preview = Canvas.PreviewCanvasBox;
                        if (preview != null)
                        {
                            bool unchanged =
                                ReferenceEquals(original, Active.Document.Page.Base)
                                && Active.Document.Page.W == originalW
                                && Active.Document.Page.H == originalH
                                && Active.Document.UndoCount == undo;
                            frames.Add(
                                new
                                {
                                    preview = preview.Rect.ToString(),
                                    viewWidth = Canvas.Width,
                                    viewHeight = Canvas.Height,
                                    modelUnchanged = unchanged,
                                }
                            );
                            if (imageCount < 6)
                            {
                                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                                    new PixelSize((int)Bounds.Width, (int)Bounds.Height),
                                    new Vector(96, 96)
                                );
                                bitmap.Render((Control)Content);
                                bitmap.Save(
                                    Path.Combine(root, "during-" + (imageCount++) + ".png"),
                                    PngBitmapEncoderOptions.Default
                                );
                            }
                        }
                        if (File.Exists(Path.Combine(root, "finish.signal")))
                        {
                            timer.Stop();
                            WriteFixtureReport(root);
                            File.WriteAllText(
                                Path.Combine(root, "interaction-result.json"),
                                JsonSerializer.Serialize(
                                    new
                                    {
                                        frames,
                                        pointerEvents,
                                        originalW,
                                        originalH,
                                        finalW = Active.Document.Page.W,
                                        finalH = Active.Document.Page.H,
                                        undoBefore = undo,
                                        undoAfter = Active.Document.UndoCount,
                                        assemblySHA256 = Convert
                                            .ToHexString(
                                                System.Security.Cryptography.SHA256.HashData(
                                                    File.ReadAllBytes(typeof(EditorWindow).Assembly.Location)
                                                )
                                            )
                                            .ToLowerInvariant(),
                                        scope = automatic
                                            ? "Own native window production gesture fixture; sampled real layout/render during each preview; no external pointer injection or physical device claim"
                                            : "Own native window synthetic pointer drag; sampled live view and original model identity; no OS capture/general clipboard/global hotkeys; not manual physical device testing",
                                    },
                                    new JsonSerializerOptions { WriteIndented = true }
                                )
                            );
                            Close();
                        }
                    };
                    timer.Start();
                },
                TimeSpan.FromMilliseconds(150)
            );
        }

        // 자체 창의 컨트롤만 렌더한다. 화면·클립보드·전역 키를 사용하지 않는다.
        internal async Task<bool> WriteFeedbackReport(string root)
        {
            Directory.CreateDirectory(root);
            bool ok = false;
            string failure = null;
            Window settingsDialog = null;
            List<object> inventory = new List<object>();
            List<string> layoutFailures = new List<string>();
            void Render(Control view, string name, bool inspect = false)
            {
                if (view.Bounds.Width <= 0 || view.Bounds.Height <= 0)
                    throw new InvalidOperationException("검증 컨트롤이 배치되지 않았습니다: " + name);
                using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                    new PixelSize((int)Math.Ceiling(view.Bounds.Width), (int)Math.Ceiling(view.Bounds.Height)),
                    new Vector(96, 96)
                );
                bitmap.Render(view);
                bitmap.Save(Path.Combine(root, name + ".png"), PngBitmapEncoderOptions.Default);
                if (inspect)
                {
                    try
                    {
                        inventory.Add(UiValidation.InspectPopup(view, name));
                    }
                    catch (Exception error)
                    {
                        layoutFailures.Add(name + ": " + error.Message);
                        inventory.Add(
                            new
                            {
                                name,
                                status = "fail",
                                error = error.ToString(),
                            }
                        );
                    }
                }
            }
            Control FlyoutView(object owner)
            {
                var field = owner
                    .GetType()
                    .GetField(
                        "flyout",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                    );
                Control view = (Control)((Flyout)field.GetValue(owner)).Content;
                return view.GetVisualAncestors().OfType<Control>().LastOrDefault() ?? view;
            }
            async Task DialogCase(Func<Task> open, string name, bool settings = false)
            {
                Task flow = open();
                await Task.Delay(160);
                settingsDialog = OwnedWindows.LastOrDefault(x => x.IsVisible)
                    ?? throw new InvalidOperationException(name + " 검증 창이 열리지 않았습니다.");
                try
                {
                    Render(settingsDialog, name, true);
                    if (settings)
                    {
                        ScrollViewer body = settingsDialog
                            .GetVisualDescendants()
                            .OfType<ScrollViewer>()
                            .First(x => x.GetVisualDescendants().OfType<HotkeyField>().Any());
                        HotkeyField field = body.GetVisualDescendants().OfType<HotkeyField>().Last();
                        field.Focus();
                        field.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Key = Key.F6,
                                KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt,
                            }
                        );
                        await Task.Delay(60);
                        body.Offset = new Vector(0, body.Extent.Height);
                        await Task.Delay(100);
                        Render(settingsDialog, name + "-bottom", true);
                    }
                }
                finally
                {
                    settingsDialog.Close();
                    settingsDialog = null;
                    await flow;
                    await Task.Delay(40);
                }
            }
            async Task MenuCase(ContextMenu menu, Control anchor, string name)
            {
                menu.Open(anchor);
                await Task.Delay(100);
                try
                {
                    Control popup = menu.GetVisualAncestors().OfType<Control>().LastOrDefault() ?? menu;
                    Render(popup, name);
                    List<object> rows = new List<object>();
                    foreach (MenuItem item in menu.Items.OfType<MenuItem>())
                    {
                        Point? point = item.TranslatePoint(new Point(0, 0), popup);
                        if (
                            !point.HasValue
                            || item.Bounds.Height <= 0
                            || point.Value.X < -.5
                            || point.Value.Y < -.5
                            || point.Value.X + item.Bounds.Width > popup.Bounds.Width + .5
                            || point.Value.Y + item.Bounds.Height > popup.Bounds.Height + .5
                        )
                            layoutFailures.Add(name + ": 메뉴 행 영역 초과 " + item.Header);
                        rows.Add(
                            new
                            {
                                header = item.Header?.ToString(),
                                position = point?.ToString(),
                                bounds = item.Bounds.ToString(),
                            }
                        );
                    }
                    inventory.Add(
                        new
                        {
                            name,
                            type = "actualContextMenu",
                            rows,
                        }
                    );
                }
                finally
                {
                    menu.Close();
                    await Task.Delay(30);
                }
            }
            try
            {
                if (PlatformEnabled)
                    throw new InvalidOperationException("격리 검증 프로필이 필요합니다.");
                await WriteSessionRecoveryFixture(root);
                FixtureSmoke();
                Element text = Active.Document.Page.Elements.First(x => x.Kind == "text");
                Active.Document.Page.Selected = text.Id;
                SelectTool("text");
                Changed();
                await Task.Delay(200);
                WriteFixtureReport(root);
                Render((Control)Content, "native-workbench-1280");
                Width = 900;
                await Task.Delay(200);
                Fit();
                await Task.Delay(100);
                Render((Control)Content, "native-workbench-900");
                Width = 1280;
                await Task.Delay(150);
                Fit();
                await Task.Delay(100);
                fonts.OpenList();
                await Task.Delay(150);
                Render(FlyoutView(fonts), "native-font-list");
                fonts.CloseList();
                OpenColorFlyout(false);
                await Task.Delay(150);
                Render(FlyoutView(colorFlyout), "native-color-palette", true);
                colorFlyout.Close(true);
                EditText(text, new Point(text.Box.X, text.Box.Y));
                await Task.Delay(150);
                Render((Control)Content, "native-text-editing");
                CancelText();
                foreach (
                    string family in new[]
                    {
                        FontCatalog.DefaultName,
                        OperatingSystem.IsMacOS() ? "Apple SD Gothic Neo" : "Noto Sans CJK TC",
                    }
                )
                {
                    if (!FontCatalog.IsAvailable(family))
                    {
                        inventory.Add(
                            new
                            {
                                family,
                                status = "notRun",
                                reason = "실제 설치 글꼴 없음",
                            }
                        );
                        continue;
                    }
                    ApplyDefaultFont(family);
                    string prefix = family == FontCatalog.DefaultName ? "plex" : "noto";
                    OpenColorFlyout(false);
                    await Task.Delay(100);
                    Render(FlyoutView(colorFlyout), prefix + "-foreground", true);
                    colorFlyout.Close(true);
                    await DialogCase(() => Help(), prefix + "-help");
                    await DialogCase(() => Settings(), prefix + "-settings", true);
                    await DialogCase(() => ResizeCanvas(), prefix + "-canvas-size");
                    await DialogCase(() => NewImage(), prefix + "-new-image");
                    await DialogCase(() => Prompt("탭 이름 변경", "자체 연습 이미지"), prefix + "-rename");
                    await DialogCase(() => ExportQuality(), prefix + "-jpeg-quality");
                    await DialogCase(
                        () =>
                            Message(
                                "긴 안내 자체 검증",
                                string.Join(
                                    "\n",
                                    Enumerable.Repeat(
                                        "긴 안내 문장과 줄바꿈의 가독성 및 하단 확인 버튼 영역을 검사합니다.",
                                        12
                                    )
                                ),
                                new[] { "확인" }
                            ),
                        prefix + "-long-message"
                    );
                    Active.Document.Change(p => p.Elements[0].Ink.A = .6);
                    await DialogCase(() => CloseEntries(Entries.ToArray()), prefix + "-unsaved");
                    await DialogCase(() => Save(Active, true), prefix + "-compatibility");
                    await DialogCase(
                        () =>
                        {
                            ShowError(
                                new InvalidOperationException(
                                    "자체 검증 오류 안내입니다. 실제 사용자 자료는 변경하지 않습니다."
                                )
                            );
                            return Task.CompletedTask;
                        },
                        prefix + "-error"
                    );
                    Active.Document.Page.Selected = Active.Document.Page.Elements.First(x => x.Kind == "text").Id;
                    Canvas.Tool = "text";
                    Changed();
                    OpenColorFlyout(true);
                    await Task.Delay(120);
                    Render(FlyoutView(colorFlyout), prefix + "-text-background", true);
                    colorFlyout.Close(true);
                }
                ApplyDefaultFont(FontCatalog.DefaultName);
                foreach (
                    string family in new[]
                    {
                        FontCatalog.DefaultName,
                        OperatingSystem.IsMacOS() ? "Apple SD Gothic Neo" : "Noto Sans CJK TC",
                    }
                )
                {
                    if (!FontCatalog.IsAvailable(family))
                        continue;
                    ApplyDefaultFont(family);
                    SelectTool("move");
                    Active.Document.Page.Selected = null;
                    Changed();
                    await Task.Delay(90);
                    Control card = this.GetVisualDescendants()
                        .OfType<Control>()
                        .Single(x =>
                            Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "selection-info-card"
                        );
                    double emptyHeight = card.Bounds.Height;
                    string prefix = family == FontCatalog.DefaultName ? "plex" : "noto";
                    Render((Control)Content, prefix + "-density-none");
                    Element line = new Element
                    {
                        Kind = "line",
                        Box = new Box(121, 115, 244, 49),
                        Ink = new Ink(.6, .3, .4),
                        LineWidth = 3,
                    };
                    Active.Document.Change(p =>
                    {
                        p.Elements.Add(line);
                        p.Selected = line.Id;
                    });
                    Changed();
                    await Task.Delay(90);
                    double selectedHeight = card.Bounds.Height;
                    Render((Control)Content, prefix + "-density-line");
                    if (Math.Abs(emptyHeight - selectedHeight) > .1)
                        layoutFailures.Add(
                            prefix + ": 선택 정보 카드 높이 변경 " + emptyHeight + " / " + selectedHeight
                        );
                    inventory.Add(
                        new
                        {
                            name = prefix + "-selection-card",
                            emptyHeight,
                            selectedHeight,
                            status = Math.Abs(emptyHeight - selectedHeight) <= .1 ? "pass" : "fail",
                        }
                    );
                    await MenuCase(
                        BuildElementMenu(Active, Active.Document, line.Id),
                        Canvas,
                        prefix + "-element-delete-menu"
                    );
                    int undo = Active.Document.UndoCount;
                    DeleteElement(Active, Active.Document, line.Id);
                    if (
                        Active.Document.Page.Elements.Any(x => x.Id == line.Id)
                        || Active.Document.UndoCount != undo + 1
                    )
                        layoutFailures.Add(prefix + ": 요소 삭제/한 Undo 실패");
                    Active.Document.Undo();
                    Changed();
                    await Task.Delay(60);
                    if (!Active.Document.Page.Elements.Any(x => x.Id == line.Id))
                        layoutFailures.Add(prefix + ": 요소 삭제 Undo 복원 실패");
                    Active.Document.Undo();
                    Changed();
                }
                ApplyDefaultFont(FontCatalog.DefaultName);
                Width = 900;
                Height = 600;
                await Task.Delay(120);
                Render((Control)Content, "minimum-workbench");
                await DialogCase(() => Help(), "minimum-help");
                await DialogCase(() => Settings(), "minimum-settings", true);
                await DialogCase(() => ResizeCanvas(), "minimum-canvas-size");
                Height = 860;
                Width = 1280;
                await Task.Delay(120);
                await MenuCase(BuildThemeMenu(), this, "native-theme-menu");
                await MenuCase(tabs.Children.First().ContextMenu, tabs.Children.First(), "native-tab-menu");
                await MenuCase(Canvas.ContextMenu, Canvas, "native-canvas-menu");
                using (var backdrop = Active.Document.Page.Render().ToBitmapSource())
                {
                    settingsDialog = Dialog("영역 캡처 자체 화면", 640, 440);
                    Grid scene = new Grid();
                    scene.Children.Add(new Image { Source = backdrop, Stretch = Avalonia.Media.Stretch.UniformToFill });
                    var region = new AvaloniaSelectionUi.RegionSurface(1.25);
                    scene.Children.Add(region);
                    settingsDialog.Content = scene;
                    settingsDialog.Show(this);
                    await Task.Delay(100);
                    region.BeginSelection(new Point(70, 85));
                    region.UpdateSelection(new Point(570, 345));
                    await Task.Delay(80);
                    Render(settingsDialog, "native-region-selection");
                    region.UpdateSelection(new Point(region.Bounds.Width - 3, region.Bounds.Height - 3));
                    await Task.Delay(60);
                    Render(settingsDialog, "native-region-edge");
                    region.CancelSelection();
                    settingsDialog.Close();
                    settingsDialog = null;
                }
                Width = 900;
                Height = 720;
                for (int i = 0; i < 14; i++)
                    PasteRaster(new Raster(320, 240), true);
                await Task.Delay(180);
                Render((Control)Content, "native-live-tabs-900");
                if (tabScroll.HorizontalScrollBarVisibility != Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden)
                    layoutFailures.Add("L03: 탭 스크롤바 숨김 실패");
                Control activeTile = tabs.Children.First(x => x.Tag == Active);
                Point? tileOrigin = activeTile.TranslatePoint(new Point(0, 0), tabScroll);
                if (
                    !tileOrigin.HasValue
                    || tileOrigin.Value.X < -.5
                    || tileOrigin.Value.X + activeTile.Bounds.Width > tabScroll.Bounds.Width + .5
                )
                    layoutFailures.Add("L03: 활성 탭 가림");
                inventory.Add(
                    new
                    {
                        name = "L03 native tabs",
                        tabs = Entries.Count,
                        offset = tabScroll.Offset.X,
                        viewport = tabScroll.Viewport.Width,
                        extent = tabScroll.Extent.Width,
                    }
                );
                Canvas.Ink = new Ink(.15, .2, .22);
                SelectTool("text");
                EditText(null, new Point(30, 30));
                textEditor.Text = "입력 중에도 보이는 요소";
                await Task.Delay(100);
                int shown = elements.ItemsSource.Cast<ListBoxItem>().Count() - 1;
                if (
                    shown != 1
                    || Active.Document.Page.Elements.Count != 0
                    || liveTextLabel == null
                    || !liveTextLabel.Text.Contains("입력 중에도")
                )
                    layoutFailures.Add("L01: 입력 중 목록/모델 격리 실패");
                Render((Control)Content, "native-live-text-draft");
                inventory.Add(
                    new
                    {
                        name = "L01 native live draft",
                        displayed = shown,
                        committed = Active.Document.Page.Elements.Count,
                    }
                );
                CommitText();
                SelectTool("rectangle");
                Element liveText = Active.Document.Page.Elements.Single();
                Point corner = new Point(liveText.Box.X + liveText.Box.W, liveText.Box.Y + liveText.Box.H);
                Canvas.FixtureGesture(
                    "rectangle",
                    corner,
                    new Point(corner.X + 20, corner.Y + 20),
                    Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift
                );
                await Task.Delay(80);
                Render((Control)Content, "native-live-frame-text-in-shape-tool");
                OpenColorFlyout(true);
                await Task.Delay(100);
                Control compact = FlyoutView(colorFlyout);
                Button transparent = compact
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(x => Avalonia.Automation.AutomationProperties.GetAutomationId(x) == "color-none");
                transparent.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(60);
                Render(compact, "native-live-transparent-first", true);
                colorFlyout.Close(true);
                SetZoom(2);
                await Task.Delay(100);
                inventory.Add(
                    new
                    {
                        name = "L05 native zoom",
                        current = Canvas.Zoom,
                        label = zoomValue.Content,
                        geometry = UiValidation.InspectSlider(zoomSlider, "L05 native zoom"),
                    }
                );
                Render((Control)Content, "native-live-zoom-200");
                Width = 1280;
                await Task.Delay(100);
                Render((Control)Content, "native-live-tabs-1280");
                ok = layoutFailures.Count == 0;
            }
            catch (Exception error)
            {
                failure = error.ToString();
            }
            finally
            {
                settingsDialog?.Close();
                colorFlyout.Close(true);
                fonts.CloseList();
                CancelText();
                closingAllowed = true;
                using Process process = Process.GetCurrentProcess();
                process.Refresh();
                File.WriteAllText(
                    Path.Combine(root, "feedback-native.json"),
                    JsonSerializer.Serialize(
                        new
                        {
                            status = ok ? "pass" : "fail",
                            failure,
                            layoutFailures,
                            inventory,
                            pid = process.Id,
                            assemblyPath = typeof(EditorWindow).Assembly.Location,
                            assemblySHA256 = Convert
                                .ToHexString(
                                    System.Security.Cryptography.SHA256.HashData(
                                        File.ReadAllBytes(typeof(EditorWindow).Assembly.Location)
                                    )
                                )
                                .ToLowerInvariant(),
                            workingSetBytes = process.WorkingSet64,
                            peakWorkingSetBytes = process.PeakWorkingSet64,
                            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                            renderScaling = RenderScaling,
                            imageDpi = 96,
                            scope = "Native own Avalonia windows and generated scene; every dialog opened; own-control RenderTargetBitmap and actual track/thumb/button geometry; isolated profile; OS capture/general clipboard/global keys disabled; not physical pointer/IME, real OS DPI or 5K GUI peak",
                        },
                        new JsonSerializerOptions { WriteIndented = true }
                    )
                );
                Close();
            }
            return ok;
        }

        internal async Task WriteSessionRecoveryFixture(string root)
        {
            if (PlatformEnabled || !recoveryReady || sessionRecovery == null)
                throw new InvalidOperationException("초기화된 격리 복구 프로필이 필요합니다.");
            TabEntry previous = Active;
            Document document = new Document("복구 초안 fixture", new Raster(23, 17));
            document.RequiresInitialSave = true;
            AddDocument(document, null, false);
            TabEntry fixture = Active;
            int undo = document.UndoCount;
            try
            {
                if (fixture.Id != document.Id)
                    throw new InvalidOperationException("일반 탭 ID와 문서 ID가 다릅니다.");
                Canvas.FixtureBegin("brush", new Point(2, 3));
                Canvas.FixtureMove(new Point(12, 8));
                recoveryTimer.Stop();
                recoveryWrite = WriteSessionRecovery();
                await recoveryWrite;
                if (
                    !Canvas.HasGesture
                    || File.Exists(sessionRecovery.PathFor(fixture.Id))
                    || !recoveryDirty.Contains(fixture.Id)
                )
                    throw new InvalidOperationException("진행 중 live 제스처를 저장했거나 재시도 ID를 잃었습니다.");
                Canvas.Cancel();
                EditText(null, new Point(2, 3));
                textEditor.Text = "복구할 확정 문자열";
                RefreshTextDraft();
                recoveryTimer.Stop();
                await Task.Delay(40);
                var presenter = textEditor
                    .GetVisualDescendants()
                    .OfType<Avalonia.Controls.Presenters.TextPresenter>()
                    .Single();
                presenter.PreeditText = "한";
                recoveryWrite = WriteSessionRecovery();
                await recoveryWrite;
                if (File.Exists(sessionRecovery.PathFor(fixture.Id)) || !recoveryDirty.Contains(fixture.Id))
                    throw new InvalidOperationException("IME 조합 중 저장했거나 재시도 ID를 잃었습니다.");
                presenter.PreeditText = "";
                recoveryTimer.Stop();
                recoveryWrite = WriteSessionRecovery();
                await recoveryWrite;
                Page recovered = PageStore.Load(sessionRecovery.PathFor(fixture.Id));
                if (
                    recovered.W != 23
                    || recovered.H != 17
                    || recovered.Elements.Single().Text != "복구할 확정 문자열"
                    || document.Page.Elements.Count != 0
                    || document.UndoCount != undo
                )
                    throw new InvalidOperationException(
                        "텍스트 초안 스냅샷이 원본/Undo를 변경했거나 초안을 잃었습니다."
                    );
                CancelText();
                await DiscardSessionRecovery(new[] { fixture });
                if (File.Exists(sessionRecovery.PathFor(fixture.Id)))
                    throw new InvalidOperationException("명시적 폐기 후 복구본이 남았습니다.");
                string source = Path.Combine(Profile, "restore-failure-fixture.pickcanvas"),
                    filler = Path.Combine(sessionRecovery.DirectoryPath, "restore-limit-fixture.bin");
                PageStore.SaveProject(document.Page, source);
                int beforeCount = Entries.Count;
                try
                {
                    using (FileStream limit = new FileStream(filler, FileMode.CreateNew))
                    {
                        limit.SetLength(220L * 1024 * 1024);
                    }
                    bool failed = false;
                    try
                    {
                        await RestoreSessionSnapshot(source);
                    }
                    catch (IOException)
                    {
                        failed = true;
                    }
                    if (!failed || !File.Exists(source) || Entries.Count != beforeCount)
                        throw new InvalidOperationException(
                            "복구 쓰기 실패가 이전본을 지웠거나 중복 탭을 만들었습니다."
                        );
                }
                finally
                {
                    File.Delete(filler);
                }
                TabEntry restored = await RestoreSessionSnapshot(source);
                if (
                    restored.Id != restored.Document.Id
                    || File.Exists(source)
                    || !File.Exists(sessionRecovery.PathFor(restored.Id))
                )
                    throw new InvalidOperationException("복구 ID/원본 인계가 잘못됐습니다.");
                await DiscardSessionRecovery(new[] { restored });
                Entries.Remove(restored);
                restored.Document.Release();
                if (File.Exists(sessionRecovery.PathFor(restored.Id)))
                    throw new InvalidOperationException("닫힌 복구 탭의 고아 복구본이 남았습니다.");
                Activate(fixture);
                File.WriteAllText(
                    Path.Combine(root, "session-recovery-native.json"),
                    JsonSerializer.Serialize(
                        new
                        {
                            status = "pass",
                            scope = "격리 프로필 자체 문서: 확정된 TextBox 문자열 초안/원픽셀/원본 및 Undo 불변/명시적 폐기; 물리 IME 조합과 강제 종료 및 사용자 문서 미검증",
                            debounceMilliseconds = 900,
                            diskLimitBytes = SessionRecovery.DiskLimit,
                        },
                        new JsonSerializerOptions { WriteIndented = true }
                    )
                );
            }
            finally
            {
                if (textDocument == document)
                    CancelText();
                await DiscardSessionRecovery(new[] { fixture });
                Entries.Remove(fixture);
                document.Release();
                Activate(previous);
            }
        }

        internal void WriteFixtureReport(string root)
        {
            Directory.CreateDirectory(root);
            Control content = (Control)Content;
            using RenderTargetBitmap bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(content.Bounds.Width), (int)Math.Ceiling(content.Bounds.Height)),
                new Vector(96, 96)
            );
            bitmap.Render(content);
            bitmap.Save(Path.Combine(root, "workbench.png"), PngBitmapEncoderOptions.Default);
            using Process process = Process.GetCurrentProcess();
            File.WriteAllText(
                Path.Combine(root, "runtime.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        status = "pass",
                        pid = process.Id,
                        framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                        viewWidth = content.Bounds.Width,
                        viewHeight = content.Bounds.Height,
                        workingSetBytes = process.WorkingSet64,
                        peakWorkingSetBytes = process.PeakWorkingSet64,
                        canvasWidth = Canvas.Bounds.Width,
                        canvasHeight = Canvas.Bounds.Height,
                        scope = "Visible own Avalonia window; generated document fixture; own RenderTargetBitmap; OS capture, general clipboard and global keys disabled; not physical interaction/IME or 5K GUI peak",
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
        }
    }
}
