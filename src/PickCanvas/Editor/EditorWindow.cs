using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public sealed class TabEntry
    {
        public Guid Id = Guid.NewGuid();
        public Document Document;
        public string Title,
            ProjectPath,
            ArchivePath,
            CaptureId,
            Warning;
        public bool IsCapture,
            Blank;
        public Raster PendingRaster;
        public long PendingLeaseBytes;
    }

    public sealed partial class EditorWindow : Window
    {
        public readonly List<TabEntry> Entries = new List<TabEntry>();
        public TabEntry Active;
        public readonly CanvasView Canvas;
        internal readonly string Profile;
        internal readonly bool PlatformEnabled;
        internal bool CanvasInputBlocked => HasPreedit() || Canvas?.RenderFailure != null;
        internal int ModalDepth;
        readonly StackPanel tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        readonly ScrollViewer tabScroll,
            scroll,
            inspectorScroll;
        Button tabPrevious,
            tabNext,
            zoomValue,
            undoButton,
            redoButton,
            captureButton,
            saveButton;
        readonly StackPanel startOptions = new StackPanel { Spacing = 5 };
        TextBlock startCaptureKeys;
        readonly IBrush strongSurface = Skin.Surface(true);
        Control colorOptions,
            widthOptions;
        readonly TextBlock optionsHint = Skin.TextBlock(
                "요소를 선택하면 색상과\n두께를 바꿀 수 있습니다.",
                11,
                Skin.Muted
            ),
            selectionHint = Skin.TextBlock("", 11, Skin.Muted);
        readonly Slider zoomSlider = Skin.Slider(Math.Log2(.05), 4, 0, "zoom-slider", "캔버스 확대 비율 조절");
        bool syncingZoom,
            spacePan;
        IPointer panPointer;
        Point panStart;
        Vector panOffset;
        bool deferInspector,
            inspectorQueued;
        readonly Avalonia.Controls.Canvas overlay = new Avalonia.Controls.Canvas { IsHitTestVisible = false };
        readonly ListBox elements = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        readonly TextBlock toolTitle = Skin.TextBlock("이동", 17);
        readonly TextBlock info = Skin.TextBlock("선택 없음", 17),
            geometry = Skin.TextBlock("", 12),
            status = Skin.TextBlock("", 11, Skin.Muted),
            count = Skin.TextBlock("문서 요소", 11, Skin.Accent);
        readonly Slider widthSlider = Skin.Slider(1, 100, 8, "width-slider", "선 두께 조절");
        readonly TextBox widthBox = Skin.Field("8", 52, "선 두께(px)");
        readonly TextBox fontSize = Skin.Field("24", 56, "글자 크기(px)");
        readonly FontPicker fonts = new FontPicker { HorizontalAlignment = HorizontalAlignment.Stretch };
        readonly ColorFlyout colorFlyout = new ColorFlyout();
        readonly StackPanel eraserOptions = new StackPanel { Spacing = 5 };
        readonly Dictionary<EraserScope, Button> eraserScopes = new Dictionary<EraserScope, Button>();
        readonly StackPanel paintOptions = new StackPanel { Spacing = 5 };
        readonly Dictionary<PaintScope, Button> paintScopes = new Dictionary<PaintScope, Button>();
        bool keepToolOnCommit;
        Button colorButton,
            bgButton,
            sizeButton;
        DateTime elementMenuAt = DateTime.MinValue;
        readonly StackPanel textOptions = new StackPanel { Spacing = 8 };
        readonly Dictionary<string, Button> tools = new Dictionary<string, Button>(),
            styles = new Dictionary<string, Button>();
        readonly List<(Page page, string title)> closed = new List<(Page, string)>();
        readonly Border inspector;
        string defaultFont = FontCatalog.DefaultName,
            currentTextFont = FontCatalog.DefaultName;
        bool syncing,
            closingAllowed,
            closingFlow,
            windowClosed;
        readonly HashSet<Task> pendingSaves = new HashSet<Task>();
        TextBox textEditor;
        TextBlock liveTextLabel;
        Document textDocument,
            widthDocument;
        Element editingElement;
        Page widthBefore;
        long transientBytes;
        Guid? dragTab;
        Point dragStart;

        public EditorWindow(string isolatedProfile = null, bool enablePlatform = true)
        {
            Skin.ConfigureApp();
            Profile = isolatedProfile ?? DefaultProfile();
            PlatformEnabled = enablePlatform && !BuildIdentity.Development;
            string fontPath = Path.Combine(Profile, "default-font.json");
            if (File.Exists(fontPath))
            {
                if (new FileInfo(fontPath).Length > 16384)
                    throw new InvalidDataException("기본 글꼴 설정 파일이 제한을 초과했습니다.");
                using JsonDocument settings = JsonDocument.Parse(File.ReadAllText(fontPath));
                if (
                    settings.RootElement.TryGetProperty("family", out JsonElement f)
                    && f.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(f.GetString())
                )
                    defaultFont = f.GetString();
            }
            currentTextFont = defaultFont;
            FontCatalog.DefaultTextName = defaultFont;
            string themeWarning = LoadTheme();
            Title = BuildIdentity.Development ? "PickCanvas Dev · 개발용" : "PickCanvas · 픽캔버스";
            Width = 1280;
            Height = 860;
            MinWidth = 900;
            MinHeight = 600;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Skin.Background;
            Foreground = Skin.Text;
            FontFamily = FontCatalog.Resolve(defaultFont);
            FontSize = 12;
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
            Grid root = new Grid { RowDefinitions = new RowDefinitions("40,*,44"), Background = Skin.Background };
            Content = root;
            Grid commands = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Margin = new Thickness(14, 0),
            };
            StackPanel left = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
            };
            commands.Children.Add(left);
            using (Stream logo = Avalonia.Platform.AssetLoader.Open(new Uri("avares://PickCanvas/Assets/AppIcon.png")))
                left.Children.Add(
                    new Image
                    {
                        Source = new Avalonia.Media.Imaging.Bitmap(logo),
                        Width = 26,
                        Height = 26,
                        Margin = new Thickness(0, 0, 5, 0),
                    }
                );
            TextBlock brand = Skin.TextBlock("PickCanvas", 14);
            brand.FontWeight = FontWeight.SemiBold;
            left.Children.Add(brand);
            left.Children.Add(Divider(true));
            captureButton = Skin.Command("capture", "새 캡처", "화면·창·영역 캡처", () => CaptureMenu(), true);
            left.Children.Add(captureButton);
            string mod = Mod;
            left.Children.Add(
                Skin.Tip(Skin.Command("new", null, "새 이미지", () => RunAsync(NewImage)), "새 이미지", mod + "+N")
            );
            left.Children.Add(
                Skin.Tip(
                    Skin.Command("open", null, "파일 열기", () => RunAsync(OpenDialog)),
                    "파일 열기 (창으로 끌어다 놓아도 됩니다)",
                    mod + "+O"
                )
            );
            left.Children.Add(
                Skin.Tip(
                    Skin.Command("paste", null, "현재 캔버스에 붙여넣기", () => RunAsync(() => Paste(false))),
                    "현재 캔버스에 붙여넣기",
                    mod + "+V"
                )
            );
            StackPanel right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(right, 2);
            commands.Children.Add(right);
            undoButton = Skin.Tip(Skin.Command("undo", null, "실행 취소", Undo), "실행 취소", mod + "+Z");
            Skin.Id(undoButton, "undo-button");
            right.Children.Add(undoButton);
            redoButton = Skin.Tip(Skin.Command("redo", null, "다시 실행", Redo), "다시 실행", mod + "+Shift+Z");
            Skin.Id(redoButton, "redo-button");
            right.Children.Add(redoButton);
            right.Children.Add(Divider(true));
            right.Children.Add(
                Skin.Tip(
                    Skin.Command(
                        "save-project",
                        "편집 파일…",
                        "편집 파일 저장",
                        () =>
                            RunAsync(async () =>
                            {
                                if (Active != null)
                                    await Save(Active, true);
                            }),
                        false,
                        Skin.ProjectAccent
                    ),
                    "편집 파일 저장 · 요소를 따로 보관하여 다시 편집합니다",
                    mod + "+Shift+S"
                )
            );
            saveButton = Skin.Tip(
                Skin.Command(
                    "save-image",
                    "이미지 저장…",
                    "이미지 저장",
                    () =>
                        RunAsync(async () =>
                        {
                            if (Active != null)
                                await Save(Active, false);
                        }),
                    true
                ),
                "이미지 저장 · 한 장으로 합성한 결과입니다",
                mod + "+S"
            );
            right.Children.Add(saveButton);
            right.Children.Add(Skin.Command("theme", "테마", "테마 선택", ThemeMenu));
            right.Children.Add(
                Skin.Tip(Skin.Command("settings", null, "환경설정", () => RunAsync(Settings)), "환경설정", mod + "+,")
            );
            ScrollViewer header = new ScrollViewer
            {
                Content = commands,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            };
            header.SizeChanged += delegate
            {
                commands.MinWidth = Math.Max(0, header.Bounds.Width - 28);
            };
            root.Children.Add(
                new Border
                {
                    Child = header,
                    BorderBrush = Skin.Line,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                }
            );
            Grid body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,240") };
            Grid.SetRow(body, 1);
            root.Children.Add(body);
            StackPanel rail = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
            };
            string[] names =
            {
                "move",
                "select",
                "eyedropper",
                "brush",
                "highlighter",
                "eraser",
                "text",
                "line",
                "rectangle",
                "ellipse",
                "arrow",
            };
            string[] keys = { "V", "M", "I", "B", "H", "E", "T", "L", "R", "O", "A" };
            string[] labels =
            {
                "이동",
                "픽셀 선택",
                "스포이드",
                "펜",
                "형광펜",
                "지우개",
                "텍스트",
                "직선",
                "사각형",
                "타원",
                "화살표",
            };
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                Button button = Skin.ToolButton(name, labels[i], () => SelectTool(name));
                Skin.Id(button, "tool-" + name);
                Skin.Tip(button, labels[i], keys[i]);
                tools[name] = button;
                rail.Children.Add(button);
                if (name == "eyedropper" || name == "eraser")
                    rail.Children.Add(Divider(true));
            }
            Button insert = Skin.ToolButton("insert", "현재 캔버스에 이미지 삽입", () => RunAsync(ImportImage));
            rail.Children.Add(insert);
            rail.Children.Add(Divider(true));
            Button help = Skin.SquareButton("?", "사용 안내", () => RunAsync(Help), Skin.ToolSize);
            help.Background = Brushes.Transparent;
            Skin.Id(help, "help-button");
            rail.Children.Add(help);
            Border toolbar = new Border
            {
                Child = rail,
                Background = Skin.Card,
                BorderBrush = Skin.Edge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Skin.PanelRadius),
                Padding = new Thickness(6, 6),
                Height = 44,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 12, 10),
                BoxShadow = new BoxShadows(
                    new BoxShadow
                    {
                        OffsetY = 3,
                        Blur = 14,
                        Color = Color.FromArgb(80, 0, 0, 0),
                    }
                ),
            };
            Skin.Id(toolbar, "tool-toolbar");
            Skin.Label(toolbar, "편집 도구모음");
            Grid center = new Grid { RowDefinitions = new RowDefinitions("40,*") };
            body.Children.Add(center);
            Grid tabRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,32"),
                Margin = new Thickness(6, 4),
                ColumnSpacing = 3,
            };
            Skin.Id(tabRow, "tab-row");
            center.Children.Add(tabRow);
            tabScroll = new ScrollViewer
            {
                Content = tabs,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            Skin.Id(tabScroll, "tab-scroll");
            Grid.SetColumn(tabScroll, 1);
            tabRow.Children.Add(tabScroll);
            tabScroll.SizeChanged += delegate
            {
                RefreshTabWidths();
            };
            tabRow.SizeChanged += delegate
            {
                RefreshTabWidths();
                RevealActiveTab();
            };
            tabPrevious = Skin.SquareButton(
                "",
                "이전 탭 보기",
                () => ScrollTabs(-Math.Max(140, tabScroll.Viewport.Width * .7)),
                24
            );
            tabPrevious.Content = UiIcons.Create("chevron-left", Skin.Text, 12);
            Skin.Id(tabPrevious, "tabs-previous");
            tabPrevious.Margin = new Thickness(0);
            tabPrevious.Height = 28;
            tabPrevious.VerticalAlignment = VerticalAlignment.Center;
            tabRow.Children.Add(tabPrevious);
            tabNext = Skin.SquareButton(
                "",
                "다음 탭 보기",
                () => ScrollTabs(Math.Max(140, tabScroll.Viewport.Width * .7)),
                24
            );
            tabNext.Content = UiIcons.Create("chevron-right", Skin.Text, 12);
            Skin.Id(tabNext, "tabs-next");
            tabNext.Margin = new Thickness(0);
            tabNext.Height = 28;
            tabNext.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(tabNext, 2);
            tabRow.Children.Add(tabNext);
            tabScroll.ScrollChanged += delegate
            {
                RefreshTabNavigation();
            };
            tabScroll.PointerWheelChanged += (_, e) =>
            {
                if (tabScroll.Extent.Width > tabScroll.Viewport.Width)
                {
                    ScrollTabs(-(e.Delta.X != 0 ? e.Delta.X : e.Delta.Y) * 80);
                    e.Handled = true;
                }
            };
            Button toggle = null;
            toggle = Skin.Command("panel", null, "도구 옵션·요소 패널 접기", () =>
            {
                inspector.IsVisible = !inspector.IsVisible;
                body.ColumnDefinitions[1].Width = inspector.IsVisible ? new GridLength(240) : new GridLength(0);
                Skin.Label(toggle, inspector.IsVisible ? "도구 옵션·요소 패널 접기" : "도구 옵션·요소 패널 펼치기");
            });
            Skin.Id(toggle, "inspector-toggle");
            toggle.Padding = new Thickness(3);
            toggle.Margin = new Thickness(1);
            Grid.SetColumn(toggle, 3);
            tabRow.Children.Add(toggle);
            StackPanel context = new StackPanel { Spacing = 10 };
            context.Children.Add(Eyebrow("도구 옵션"));
            context.Children.Add(toolTitle);
            colorButton = Skin.Button("", "색상 선택", () =>
            {
                if (ModalDepth == 0 && !HasPreedit() && !Canvas.HasGesture && panPointer == null)
                    OpenColorFlyout(false);
            });
            colorButton.Width = Skin.ControlHeight;
            colorButton.MinWidth = Skin.ControlHeight;
            colorButton.Padding = new Thickness(0);
            colorButton.Margin = new Thickness(0);
            Skin.Id(colorButton, "color-button");
            Grid colorRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            colorRow.Children.Add(Skin.TextBlock("색상", 11, Skin.Muted));
            Grid.SetColumn(colorButton, 1);
            colorRow.Children.Add(colorButton);
            context.Children.Add(colorRow);
            colorOptions = colorRow;
            StackPanel widthGroup = new StackPanel { Spacing = 10 };
            widthGroup.Children.Add(Skin.TextBlock("두께", 11, Skin.Muted));
            Grid widthRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,44,Auto"), ColumnSpacing = 6 };
            widthSlider.Width = double.NaN;
            widthBox.Width = 44;
            widthBox.MinWidth = 44;
            widthRow.Children.Add(widthSlider);
            Grid.SetColumn(widthBox, 1);
            widthRow.Children.Add(widthBox);
            TextBlock widthUnit = Skin.TextBlock("px", 11, Skin.Muted);
            Grid.SetColumn(widthUnit, 2);
            widthRow.Children.Add(widthUnit);
            widthGroup.Children.Add(widthRow);
            context.Children.Add(widthGroup);
            widthOptions = widthGroup;
            Skin.Id(optionsHint, "tool-options-hint");
            context.Children.Add(optionsHint);
            BuildStartOptions();
            context.Children.Add(startOptions);
            fonts.Value = defaultFont;
            Skin.Id(fonts, "text-font-picker");
            fonts.Changed += name =>
            {
                if (!syncing)
                {
                    currentTextFont = name;
                    Safe(ApplyTextStyle);
                }
            };
            textOptions.Children.Add(Skin.TextBlock("글꼴", 11, Skin.Muted));
            textOptions.Children.Add(fonts);
            StackPanel fontSizeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            fontSizeRow.Children.Add(Skin.TextBlock("크기", 11, Skin.Muted));
            fontSizeRow.Children.Add(fontSize);
            fontSizeRow.Children.Add(Skin.TextBlock("px", 11, Skin.Muted));
            textOptions.Children.Add(fontSizeRow);
            StackPanel styleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (string key in new[] { "B", "I", "U", "S" })
            {
                string k = key;
                Button button = Skin.SquareButton(
                    k,
                    k == "B" ? "굵게"
                        : k == "I" ? "기울임"
                        : k == "U" ? "밑줄"
                        : "취소선",
                    () => ToggleStyle(k)
                );
                button.FontWeight = k == "B" ? FontWeight.Bold : FontWeight.Normal;
                button.FontStyle = k == "I" ? FontStyle.Italic : FontStyle.Normal;
                button.Margin = new Thickness(0);
                styles[k] = button;
                styleRow.Children.Add(button);
            }
            textOptions.Children.Add(styleRow);
            bgButton = Skin.Button("", "글자 배경색", () =>
            {
                if (ModalDepth == 0 && !HasPreedit() && !Canvas.HasGesture && panPointer == null)
                    OpenColorFlyout(true);
            });
            bgButton.Width = Skin.ControlHeight;
            bgButton.MinWidth = Skin.ControlHeight;
            bgButton.Padding = new Thickness(0);
            bgButton.Margin = new Thickness(0);
            Skin.Id(bgButton, "text-background-button");
            Grid bgRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            bgRow.Children.Add(Skin.TextBlock("글자 배경", 11, Skin.Muted));
            Grid.SetColumn(bgButton, 1);
            bgRow.Children.Add(bgButton);
            textOptions.Children.Add(bgRow);
            context.Children.Add(textOptions);
            eraserOptions.Children.Add(Skin.TextBlock("지우개 범위", 11, Skin.Muted));
            foreach (
                var option in new[]
                {
                    (EraserScope.All, "전체", "바탕(원본 이미지·펜·형광펜이 합쳐진 픽셀)과 모든 문서 요소를 지웁니다."),
                    (
                        EraserScope.SelectedElement,
                        "선택 요소",
                        "선택한 문서 요소만 지웁니다. 바탕 이미지는 건드리지 않습니다."
                    ),
                    (
                        EraserScope.Base,
                        "바탕",
                        "바탕(원본 이미지 픽셀과 이미 합쳐진 펜·형광펜 자국)만 지웁니다. 요소는 건드리지 않고, 펜 자국만 따로 지울 수는 없습니다."
                    ),
                }
            )
            {
                EraserScope scope = option.Item1;
                Button button = Skin.Button(option.Item2, option.Item3, () => SetEraserScope(scope));
                button.Margin = new Thickness(0);
                button.Padding = new Thickness(10, 0);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                Skin.Id(
                    button,
                    "eraser-scope-"
                        + (scope == EraserScope.SelectedElement ? "element" : scope.ToString().ToLowerInvariant())
                );
                eraserScopes[scope] = button;
                eraserOptions.Children.Add(button);
            }
            eraserOptions.IsVisible = false;
            context.Children.Add(eraserOptions);
            paintOptions.Children.Add(Skin.TextBlock("그리기 범위", 11, Skin.Muted));
            foreach (
                var option in new[]
                {
                    (
                        PaintScope.All,
                        "전체 위",
                        "paint-scope-all",
                        "문서의 모든 요소와 바탕 위에 새 획 요소로 그립니다. 획은 독립 요소라서 이동·크기 조절·삭제·실행 취소가 가능합니다."
                    ),
                    (
                        PaintScope.SelectedElement,
                        "선택 요소",
                        "paint-scope-element",
                        "선택한 요소에만 그립니다. 선택한 요소가 없으면 그려지지 않으며 바탕과 다른 요소는 바뀌지 않습니다."
                    ),
                    (
                        PaintScope.Base,
                        "바탕",
                        "paint-scope-base",
                        "바탕 이미지 픽셀에 직접 그립니다(이전 방식). 문서 요소가 위에 있으면 그 아래에 가려질 수 있고, 한 번 그린 자국은 바탕과 합쳐져 따로 이동할 수 없습니다."
                    ),
                }
            )
            {
                PaintScope scope = option.Item1;
                Button button = Skin.Button(option.Item2, option.Item4, () => SetPaintScope(scope));
                button.Margin = new Thickness(0);
                button.Padding = new Thickness(10, 0);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                Skin.Id(button, option.Item3);
                paintScopes[scope] = button;
                paintOptions.Children.Add(button);
            }
            paintOptions.IsVisible = false;
            context.Children.Add(paintOptions);
            Canvas = new CanvasView { Owner = this };
            Grid stage = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Skin.Id(stage, "canvas-stage");
            stage.Bind(WidthProperty, Canvas.GetObservable(WidthProperty));
            stage.Bind(HeightProperty, Canvas.GetObservable(HeightProperty));
            stage.Children.Add(Canvas);
            stage.Children.Add(overlay);
            scroll = new ScrollViewer
            {
                Content = stage,
                Background = Skin.Stage,
                Margin = new Thickness(0, 0, 0, 54),
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };
            Grid workspace = new Grid();
            workspace.Bind(Panel.BackgroundProperty, scroll.GetObservable(ScrollViewer.BackgroundProperty));
            Grid.SetRow(workspace, 1);
            center.Children.Add(workspace);
            workspace.Children.Add(scroll);
            workspace.Children.Add(toolbar);
            InstallFileDrop(workspace);
            scroll.AddHandler(PointerWheelChangedEvent, CanvasWheel, RoutingStrategies.Tunnel);
            scroll.AddHandler(PointerPressedEvent, BeginPan, RoutingStrategies.Tunnel);
            scroll.AddHandler(PointerMovedEvent, MovePan, RoutingStrategies.Tunnel);
            scroll.AddHandler(
                PointerReleasedEvent,
                (_, e) =>
                {
                    if (panPointer == e.Pointer)
                    {
                        EndPan();
                        e.Handled = true;
                    }
                },
                RoutingStrategies.Tunnel
            );
            scroll.PointerCaptureLost += delegate
            {
                EndPan();
            };
            AddHandler(KeyDownEvent, PanKeyDown, RoutingStrategies.Tunnel);
            AddHandler(
                KeyUpEvent,
                (_, e) =>
                {
                    if (e.Key == Key.Space && spacePan)
                    {
                        spacePan = false;
                        Canvas.NavigationPan = panPointer != null;
                        e.Handled = true;
                    }
                },
                RoutingStrategies.Tunnel
            );
            Deactivated += delegate
            {
                spacePan = false;
                EndPan();
            };
            ContextMenu canvasMenu = new ContextMenu();
            KeyModifiers primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            AddMenu(canvasMenu, "이미지 복사", () => RunAsync(Copy), new KeyGesture(Key.C, primary));
            AddMenu(canvasMenu, "붙여넣기", () => RunAsync(() => Paste(false)), new KeyGesture(Key.V, primary));
            AddMenu(canvasMenu, "이미지 삽입…", () => RunAsync(ImportImage));
            canvasMenu.Items.Add(new Separator());
            AddCanvasMenu(canvasMenu);
            Canvas.AddHandler(
                ContextRequestedEvent,
                (s, e) =>
                {
                    if ((DateTime.UtcNow - elementMenuAt).TotalMilliseconds < 600)
                        e.Handled = true;
                },
                RoutingStrategies.Tunnel
            );
            Canvas.ContextMenu = canvasMenu;
            StackPanel side = new StackPanel { Margin = new Thickness(12, 8, 12, 0) };
            inspectorScroll = new ScrollViewer
            {
                Content = side,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };
            inspector = new Border { Child = inspectorScroll };
            Grid.SetColumn(inspector, 1);
            body.Children.Add(inspector);
            Border contextHost = new Border { Child = context };
            Skin.Id(contextHost, "tool-options");
            Border optionsCard = Skin.CardPanel(contextHost);
            Skin.Id(optionsCard, "tool-options-card");
            side.Children.Add(optionsCard);
            StackPanel infoPanel = new StackPanel { Spacing = 8 };
            infoPanel.Children.Add(Eyebrow("선택 정보"));
            infoPanel.Children.Add(info);
            geometry.MinHeight = 40;
            geometry.VerticalAlignment = VerticalAlignment.Center;
            infoPanel.Children.Add(geometry);
            Skin.Id(selectionHint, "selection-hint");
            infoPanel.Children.Add(selectionHint);
            Button resize = Skin.Button("캔버스 크기…", "캔버스 크기 변경", () => RunAsync(ResizeCanvas));
            resize.Margin = new Thickness(0, 2, 0, 0);
            resize.HorizontalAlignment = HorizontalAlignment.Stretch;
            Skin.Id(resize, "canvas-size-inspector");
            infoPanel.Children.Add(resize);
            Border selectionCard = Skin.CardPanel(infoPanel);
            Skin.Id(selectionCard, "selection-info-card");
            side.Children.Add(selectionCard);
            count.FontWeight = FontWeight.SemiBold;
            count.Margin = new Thickness(0, 0, 0, 10);
            elements.MinHeight = 110;
            elements.MaxHeight = 260;
            Grid list = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            list.Children.Add(count);
            Grid.SetRow(elements, 1);
            list.Children.Add(elements);
            Border listCard = Skin.CardPanel(list);
            Grid.SetRow(listCard, 1);
            side.Children.Add(listCard);
            Grid footer = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Margin = new Thickness(14, 0),
                VerticalAlignment = VerticalAlignment.Stretch,
                UseLayoutRounding = false,
            };
            Skin.Id(footer, "footer-row");
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.TextTrimming = TextTrimming.CharacterEllipsis;
            footer.Children.Add(status);
            sizeButton = Skin.Button("캔버스 크기…", "캔버스 크기 변경", () => RunAsync(ResizeCanvas));
            sizeButton.Height = 28;
            sizeButton.MinHeight = 28;
            sizeButton.Margin = new Thickness(8, 0, 8, 0);
            sizeButton.Padding = new Thickness(10, 0);
            Skin.Id(sizeButton, "canvas-size-button");
            Grid.SetColumn(sizeButton, 1);
            footer.Children.Add(sizeButton);
            StackPanel zoom = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(zoom, 2);
            footer.Children.Add(zoom);
            zoomSlider.Width = 100;
            zoomSlider.Height = 28;
            zoomSlider.Resources["SliderHorizontalHeight"] = 28.0;
            zoomSlider.Resources["SliderPreContentMargin"] = new GridLength(4);
            zoomSlider.Resources["SliderPostContentMargin"] = new GridLength(4);
            zoomSlider.VerticalAlignment = VerticalAlignment.Center;
            zoomSlider.Margin = new Thickness(0);
            zoomSlider.SmallChange = .125;
            zoomSlider.LargeChange = .5;
            zoomSlider.ValueChanged += delegate
            {
                if (!syncingZoom)
                    SetZoom(Math.Pow(2, zoomSlider.Value));
            };
            foreach (
                var item in new[]
                {
                    ("−", "축소", 30.0, "footer-zoom-out"),
                    ("100%", "원래 크기", 54.0, "footer-zoom-100"),
                    ("＋", "확대", 30.0, "footer-zoom-in"),
                    ("맞춤", "캔버스 맞춤", 54.0, "footer-zoom-fit"),
                }
            )
            {
                string label = item.Item2;
                Button button = Skin.Button(item.Item1, label, () =>
                {
                    if (label == "축소")
                        SetZoom(Canvas.Zoom / 1.25);
                    else if (label == "원래 크기")
                        SetZoom(1);
                    else if (label == "확대")
                        SetZoom(Canvas.Zoom * 1.25);
                    else
                        Fit();
                });
                button.Width = item.Item3;
                button.MinWidth = item.Item3;
                button.Height = 28;
                button.MinHeight = 28;
                button.Margin = new Thickness(0);
                button.Padding = new Thickness(0);
                if (label == "축소" || label == "확대")
                    button.Content = UiIcons.Create(label == "축소" ? "minus" : "plus", Skin.Text, 16);
                else
                    button.Classes.Add("ink-centered");
                Skin.Id(button, item.Item4);
                if (label == "원래 크기")
                {
                    zoom.Children.Add(zoomSlider);
                    zoomValue = button;
                }
                zoom.Children.Add(button);
            }
            widthSlider.ValueChanged += delegate
            {
                widthBox.Text = ((int)widthSlider.Value).ToString();
                if (syncing)
                    return;
                Canvas.StrokeWidth = widthSlider.Value;
                Safe(ApplyWidth);
            };
            widthSlider.AddHandler(PointerPressedEvent, (_, __) => BeginWidthEdit(), RoutingStrategies.Tunnel);
            widthSlider.AddHandler(PointerReleasedEvent, (_, __) => EndWidthEdit(), RoutingStrategies.Bubble, true);
            widthSlider.PointerCaptureLost += delegate
            {
                EndWidthEdit();
            };
            widthBox.LostFocus += delegate
            {
                if (int.TryParse(widthBox.Text, out int value))
                    widthSlider.Value = Math.Clamp(value, 1, 100);
            };
            widthBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    if (int.TryParse(widthBox.Text, out int value))
                        widthSlider.Value = Math.Clamp(value, 1, 100);
                    e.Handled = true;
                }
            };
            fontSize.LostFocus += delegate
            {
                Safe(ApplyTextStyle);
            };
            fontSize.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    Safe(ApplyTextStyle);
                    e.Handled = true;
                }
            };
            elements.SelectionChanged += delegate
            {
                if (syncing || Active == null || elements.SelectedItem is not ListBoxItem row)
                    return;
                deferInspector = true;
                try
                {
                    Guid? id = (row.Tag as Element)?.Id;
                    Document target = Active.Document;
                    if (!CommitText())
                    {
                        QueueInspector();
                        textEditor?.Focus();
                        return;
                    }
                    if (Active?.Document != target)
                        return;
                    EndWidthEdit();
                    Canvas.Cancel();
                    if (id.HasValue && !target.Page.Elements.Any(x => x.Id == id))
                        return;
                    target.Page.Selected = id;
                    if (id.HasValue)
                        target.Page.Selection = null;
                    Canvas.Refresh(false);
                    QueueInspector();
                }
                finally
                {
                    deferInspector = false;
                }
            };
            AddHandler(PointerReleasedEvent, (_, __) => dragTab = null, RoutingStrategies.Bubble, true);
            Deactivated += delegate
            {
                dragTab = null;
            };
            AddHandler(KeyDownEvent, NavigationKeyDown, RoutingStrategies.Tunnel);
            AddHandler(KeyDownEvent, KeyDownHandler, RoutingStrategies.Bubble);
            Closing += OnClosing;
            Closed += delegate
            {
                windowClosed = true;
                Canvas.ClearCache();
                StopSessionRecovery();
                DisposePlatform();
                foreach (TabEntry entry in Entries)
                    entry.Document?.Release();
                Entries.Clear();
                closed.Clear();
                transientBytes = 0;
                Document.ExternalRetainedBytes = 0;
            };
            AddBlank("새 이미지", 640, 480);
            SelectTool("move");
            InstallDocumentNativeMenu();
            ActualThemeVariantChanged += delegate
            {
                RefreshTheme();
            };
            if (themeWarning != null)
                status.Text = themeWarning;
            Opened += OnEditorOpened;
        }

        async void OnEditorOpened(object sender, EventArgs args)
        {
            TaskCompletionSource<bool> lifetime = new TaskCompletionSource<bool>();
            pendingSaves.Add(lifetime.Task);
            long held = 0;
            bool initialized = false;
            var content = (Avalonia.Controls.Control)Content;
            try
            {
                if (PlatformEnabled && OperatingSystem.IsMacOS() && MacLegacyImport.NeedsPrompt(Profile))
                {
                    ModalDepth++;
                    content.IsEnabled = false;
                    try
                    {
                        int choice = await Message(
                            "이전 Mac 자료 가져오기",
                            "이전 Mac 버전의 캡처와 캡처 설정을 가져오시겠습니까?\n기존 자료는 복사하여 보존하며 현재 설정은 덮어쓰지 않습니다. 외부 자동 저장 폴더는 열지 않습니다. 글꼴·테마와 알 수 없는 설정은 가져오지 않습니다.",
                            new[] { "가져오기", "나중에", "건너뛰기" }
                        );
                        if (choice == 0)
                        {
                            held = HoldBytes(32L * 1024 * 1024);
                            string result = await Task.Run(() => MacLegacyImport.Import(Profile));
                            await Message("가져오기 완료", result, new[] { "확인" });
                        }
                        else if (choice == 2)
                            await Task.Run(() => MacLegacyImport.Skip(Profile));
                    }
                    finally
                    {
                        if (held != 0)
                        {
                            ReleaseBytes(held);
                            held = 0;
                        }
                        ModalDepth--;
                        if (!closingFlow)
                            content.IsEnabled = true;
                    }
                }
                if (!windowClosed)
                {
                    InitializePlatform(PlatformEnabled);
                    initialized = true;
                    await StartSessionRecovery();
                }
            }
            catch (Exception ex) when (Recoverable(ex) || ex is JsonException)
            {
                await Message(
                    "이전 자료 가져오기 실패",
                    ex.Message
                        + "\n기존 파일과 원본은 유지됩니다. 일부 새 복사본이 남을 수 있으며 다음 실행에서 중복 없이 다시 시도합니다.",
                    new[] { "확인" }
                );
                if (!windowClosed && !initialized)
                {
                    InitializePlatform(PlatformEnabled);
                    await StartSessionRecovery();
                }
            }
            finally
            {
                pendingSaves.Remove(lifetime.Task);
                lifetime.TrySetResult(true);
                editorReady = true;
            }
        }

        internal static string DefaultProfile() => BuildIdentity.DefaultProfile();

        static Border Divider(bool vertical) =>
            vertical
                ? new Border
                {
                    Width = 1,
                    Height = 18,
                    Background = Skin.Edge,
                    Margin = new Thickness(7, 0),
                }
                : new Border
                {
                    Height = 1,
                    Width = 28,
                    Background = Skin.Edge,
                    Margin = new Thickness(0, 6),
                };

        static TextBlock Eyebrow(string text)
        {
            TextBlock label = Skin.TextBlock(text, 11, Skin.Accent);
            label.FontWeight = FontWeight.SemiBold;
            return label;
        }

        partial void InitializePlatform(bool enabled);

        partial void DisposePlatform();

        partial void CaptureMenu();

        partial void CaptureRegion();

        partial void RefreshStartKeys();

        partial void CaptureEdited(TabEntry entry);

        partial void CaptureSaved(TabEntry entry);

        partial void RenameCapture(TabEntry entry, string title);

        partial void BeforeCloseCaptures(TabEntry[] entries);

        partial void PrepareCaptureDrain(ref Task task);

        partial void LoadCaptureRaster(TabEntry entry, ref Raster image);

        partial void RecoveryMaterialized();

        // InvalidDataException은 IOException이 아니다. 메모리 한도·손상 파일을 처리하는 곳은 이 목록을 함께 쓴다.
        static bool Recoverable(Exception ex) =>
            ex is IOException
            || ex is InvalidDataException
            || ex is UnauthorizedAccessException
            || ex is ArgumentException
            || ex is InvalidOperationException
            || ex is NotSupportedException
            || ex is FormatException;

        public void Safe(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                ShowError(ex);
            }
        }

        async void RunAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        public async void ShowError(Exception error)
        {
            status.Text = error.Message;
            if (IsVisible)
                await Message("PickCanvas", error.Message, new[] { "확인" });
        }

        // 아직 손대지 않은 빈 문서에서는 다음에 할 일을 옵션 카드에 보이고 새 캡처를, 그 밖에는 이미지 저장을 강조한다.
        void AddBlank(string title, int width, int height)
        {
            AddDocument(new Document(title, new Raster(width, height)), null, false);
            Entries[^1].Blank = true;
            RefreshInfo();
        }

        static bool Untouched(TabEntry entry) =>
            entry.Blank
            && !entry.Document.Dirty
            && !entry.Document.CanUndo
            && !entry.Document.CanRedo
            && entry.Document.Page.Elements.Count == 0;

        void BuildStartOptions()
        {
            Skin.Id(startOptions, "start-options");
            startOptions.Children.Add(Skin.TextBlock("바로 시작", 11, Skin.Muted));
            KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            TextBlock Row(string id, string icon, string text, string name, Action action)
            {
                Button row = Skin.Button("", name, action);
                row.Margin = new Thickness(0);
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                Skin.Id(row, id);
                Grid content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
                content.Children.Add(UiIcons.Create(icon, Skin.Muted, 16));
                TextBlock label = Skin.TextBlock(text),
                    keys = Skin.TextBlock("", 11, Skin.Muted);
                Grid.SetColumn(label, 1);
                content.Children.Add(label);
                Grid.SetColumn(keys, 2);
                content.Children.Add(keys);
                row.Content = content;
                startOptions.Children.Add(row);
                return keys;
            }
            startCaptureKeys = Row("start-capture", "capture", "영역 캡처", "화면 영역 캡처", () => CaptureRegion());
            Row("start-open", "open", "파일 열기", "이미지 또는 편집 파일 열기", () => RunAsync(OpenDialog)).Text =
                KeyText(new KeyGesture(Key.O, command));
            Row("start-paste", "paste", "붙여넣기", "현재 캔버스에 붙여넣기", () => RunAsync(() => Paste(false))).Text =
                KeyText(new KeyGesture(Key.V, command));
        }

        static string KeyText(KeyGesture gesture) => gesture?.ToString("p", null) ?? "";

        void RefreshEmphasis(bool untouched)
        {
            foreach (var (button, strong) in new[] { (captureButton, untouched), (saveButton, !untouched) })
            {
                button.Background = strong ? strongSurface : Brushes.Transparent;
                button.BorderBrush = strong ? Skin.Edge : Brushes.Transparent;
            }
        }

        internal void AddDocument(Document document, string path, bool capture)
        {
            TabEntry entry = new TabEntry
            {
                Id = document.Id,
                Document = document,
                Title = document.Title,
                ProjectPath = path,
                IsCapture = capture,
            };
            Entries.Add(entry);
            Activate(entry);
            Document.TrimWorkspace();
        }

        public void Activate(TabEntry entry)
        {
            if (!Entries.Contains(entry) || !CommitText())
                return;
            spacePan = false;
            EndPan();
            EndWidthEdit();
            Canvas.Cancel();
            if (entry.Document == null)
            {
                Raster source = entry.PendingRaster;
                bool recovery = source != null;
                if (source == null)
                {
                    LoadCaptureRaster(entry, ref source);
                    source ??= PageStore.LoadImage(entry.ArchivePath);
                }
                entry.Document = new Document(entry.Title, source);
                if (recovery)
                {
                    entry.Document.RequiresInitialSave = true;
                    entry.PendingRaster = null;
                    entry.Warning = "메모리에 보존한 캡처를 편집 문서로 복구했습니다. 저장하십시오.";
                    if (entry.PendingLeaseBytes > 0)
                    {
                        ReleaseBytes(entry.PendingLeaseBytes);
                        entry.PendingLeaseBytes = 0;
                    }
                    RecoveryMaterialized();
                }
                else
                    entry.Document.MarkSaved();
            }
            Active = entry;
            Canvas.Document = entry.Document;
            RefreshAutoInk();
            Changed();
            foreach (
                TabEntry other in Entries.Where(x =>
                    x != entry
                    && x.IsCapture
                    && x.ArchivePath != null
                    && x.Document != null
                    && !x.Document.Dirty
                    && !x.Document.CanUndo
                    && !x.Document.CanRedo
                    && !x.Document.Page.Selected.HasValue
                    && x.Document.Page.Selection == null
                )
            )
            {
                other.Document.Release();
                other.Document = null;
            }
        }

        public void Changed()
        {
            nudgedPage = null;
            if (Active == null)
                return;
            ScheduleSessionRecovery();
            if (Active.IsCapture && (Active.Document.Dirty || Active.Document.CanUndo))
                CaptureEdited(Active);
            Active.Title = Active.Document.Title;
            Canvas.Refresh(true);
            RefreshTabs();
            RefreshInfo();
            Document.TrimWorkspace();
        }

        public void RefreshInfo()
        {
            if (deferInspector)
            {
                QueueInspector();
                return;
            }
            if (Active == null)
                return;
            toolTitle.Text = KindName(Canvas.Tool);
            SyncZoom();
            Page p = Active.Document.Page;
            Element draft = InspectorTextDraft;
            Element el = draft ?? p.Elements.FirstOrDefault(x => x.Id == p.Selected);
            Box region = el == null ? p.Selection : null;
            info.Text =
                region != null ? "픽셀 영역"
                : el == null ? "선택 없음"
                : ElementName(el);
            geometry.Text =
                region != null ? BoxGeometry(region)
                : el == null ? $"{p.W} × {p.H} px\n "
                : ElementGeometry(el);
            status.Text =
                (Active.Document.Dirty ? "미저장   /   " : "")
                + KindName(Canvas.Tool)
                + "   /   "
                + ToolHint(Canvas.Tool);
            undoButton.IsEnabled = textEditor != null || Active.Document.CanUndo;
            redoButton.IsEnabled = Active.Document.CanRedo;
            if (Active.Warning != null)
                status.Text = Active.Warning;
            if (draft?.Ink.A == 0)
                status.Text = "글자색이 투명합니다. 편집 중에는 안내색으로 표시하며 저장 결과는 투명합니다.";
            else if (draft != null && HardToRead(draft))
                status.Text = HardToReadHint;
            syncing = true;
            liveTextLabel = null;
            List<ListBoxItem> rows = new List<ListBoxItem> { ElementRow("바탕 이미지", null, false) };
            Guid? selected = draft?.Id ?? p.Selected;
            foreach (Element item in p.Elements)
            {
                Element shown = item.Id == draft?.Id ? draft : item;
                rows.Add(ElementRow(ElementTitle(shown), shown, shown.Id == selected));
            }
            if (draft != null && !p.Elements.Any(x => x.Id == draft.Id))
                rows.Add(ElementRow(ElementTitle(draft), draft, true));
            elements.ItemsSource = rows;
            elements.SelectedItem = rows.FirstOrDefault(x => x.Tag is Element a && a.Id == selected);
            count.Text = $"문서 요소 · {rows.Count - 1}개";
            syncing = false;
            textOptions.IsVisible = Canvas.Tool == "text" || el?.Kind == "text";
            RefreshOptionRows(el);
            eraserOptions.IsVisible = Canvas.Tool == "eraser";
            paintOptions.IsVisible = Canvas.Tool == "brush" || Canvas.Tool == "highlighter";
            RefreshPaintScopes();
            sizeButton.Content = $"캔버스 {p.W} × {p.H} px · 크기 변경…";
            RefreshEraserScopes();
            RefreshSwatches();
            SyncSelection();
        }

        // 드래그 중에는 문서 전체 비교와 요소 목록 재생성 없이 바뀌는 치수만 표시한다.
        internal void RefreshGestureInfo()
        {
            Page p = Active.Document.Page;
            Element el = p.Elements.FirstOrDefault(x => x.Id == p.Selected);
            if (el != null)
                geometry.Text = ElementGeometry(el);
        }

        // 지금 도구나 선택 요소에 쓰이지 않는 색상·두께는 숨기고, 쓸 옵션이 없으면 그 이유를 적는다.
        void RefreshOptionRows(Element el)
        {
            string tool = Canvas.Tool;
            bool drawing = tool != "move" && tool != "select" && tool != "eyedropper",
                shape = el != null && el.Kind != "image" && el.Kind != "text";
            colorOptions.IsVisible =
                tool == "eyedropper" || drawing && tool != "eraser" || el != null && el.Kind != "image";
            widthOptions.IsVisible = drawing && tool != "text" || shape;
            bool untouched = Untouched(Active);
            startOptions.IsVisible = untouched && tool == "move";
            if (untouched)
                RefreshStartKeys();
            RefreshEmphasis(untouched);
            optionsHint.IsVisible = !colorOptions.IsVisible && !widthOptions.IsVisible && !startOptions.IsVisible;
            optionsHint.Text =
                tool == "select"
                    ? "끌어서 바탕 이미지의\n픽셀 영역을 선택하십시오."
                    : "요소를 선택하면 색상과\n두께를 바꿀 수 있습니다.";
            selectionHint.Text =
                el == null && Active.Document.Page.Selection != null ? "안쪽을 끌어 이동합니다.\nDelete 키로 비웁니다."
                : el == null ? "목록 또는 캔버스에서 편집\n요소를 선택하십시오."
                : "방향키로 이동합니다.\nDelete 키로 삭제합니다.";
        }

        static string ToolHint(string tool) =>
            tool switch
            {
                "move" => "방향키 1px · Shift 10px · Ctrl 정렬 해제",
                "select" => "끌어서 영역을 선택하십시오.",
                "eyedropper" => "색상을 추출할 위치를 누르십시오.",
                "eraser" => "끌어서 지우십시오.",
                "text" => "입력할 위치를 누르십시오. " + Mod + "+Enter로 확정합니다.",
                _ => "끌어서 그리십시오.",
            };

        static string ElementGeometry(Element el) => BoxGeometry(el.Box);

        static string BoxGeometry(Box box) => $"{box.W} × {box.H} px\nX {box.X}  Y {box.Y}";

        Element InspectorTextDraft => textEditor != null && textDocument == Active?.Document ? editingElement : null;

        void QueueInspector()
        {
            if (inspectorQueued)
                return;
            inspectorQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                inspectorQueued = false;
                if (!windowClosed)
                    RefreshInfo();
            });
        }

        static bool IsMarker(Element item) =>
            item.Kind == "stroke" && item.Paints.Count > 0 && item.Paints[0].Highlight;

        static string ElementName(Element item) => IsMarker(item) ? "형광펜 획" : KindName(item.Kind);

        static string ElementTitle(Element item)
        {
            if (item.Kind != "text")
                return ElementName(item);
            string text = item.Text ?? "";
            bool longer = text.Length > 80;
            int length = Math.Min(text.Length, 80);
            if (length > 0 && char.IsHighSurrogate(text[length - 1]))
                length--;
            return "텍스트 · "
                + (
                    text.Length == 0
                        ? "입력 중"
                        : text.Substring(0, length).Replace("\r", " ").Replace("\n", " ") + (longer ? "…" : "")
                );
        }

        void RefreshTextDraft()
        {
            if (InspectorTextDraft == null)
                return;
            ScheduleSessionRecovery();
            editingElement.Text = textEditor.Text ?? "";
            if (liveTextLabel != null)
                liveTextLabel.Text = ElementTitle(editingElement);
        }

        public void SyncSelection()
        {
            if (Active == null)
                return;
            Element el = Active.Document.Page.Elements.FirstOrDefault(x => x.Id == Active.Document.Page.Selected);
            RefreshSwatches();
            bool nested = syncing;
            syncing = true;
            widthSlider.Value = Math.Clamp(el?.LineWidth ?? Canvas.StrokeWidth, 1, 100);
            syncing = nested;
            if (el == null || textEditor != null)
                return;
            syncing = true;
            if (el.Kind == "text")
            {
                fonts.Value = el.FontFamily ?? FontCatalog.DefaultName;
                fontSize.Text = el.TextSize.ToString(CultureInfo.InvariantCulture);
                styles["B"].Tag = el.TextBold == true;
                styles["I"].Tag = el.TextItalic == true;
                styles["U"].Tag = el.TextUnderline == true;
                styles["S"].Tag = el.TextStrike == true;
                RefreshStyles();
            }
            syncing = false;
        }

        internal void AcceptSampledInk(Ink ink)
        {
            inkPicked = true;
            Canvas.Ink = Recolor(Canvas.Ink, ink);
            Active.Document.Page.Selected = null;
            Active.Document.Page.Selection = null;
            RefreshInfo();
            Canvas.Refresh(false);
            status.Text = "색상을 추출했습니다. 그리기 도구를 선택하여 사용하십시오.";
        }

        static string KindName(string kind) =>
            kind switch
            {
                "move" => "이동",
                "select" => "픽셀 선택",
                "eyedropper" => "스포이드",
                "brush" => "펜",
                "highlighter" => "형광펜",
                "eraser" => "지우개",
                "text" => "텍스트",
                "rectangle" => "사각형",
                "ellipse" => "타원",
                "line" => "직선",
                "arrow" => "화살표",
                "image" => "이미지",
                "stroke" => "펜 획",
                _ => kind,
            };

        void RefreshTabs()
        {
            tabs.Children.Clear();
            foreach (TabEntry entry in Entries)
            {
                TabEntry target = entry;
                bool active = entry == Active;
                Grid tile = new Grid
                {
                    Height = 32,
                    ColumnDefinitions = new ColumnDefinitions("24,*,24"),
                    Tag = entry,
                    Margin = new Thickness(0),
                };
                Border surface = new Border
                {
                    CornerRadius = new CornerRadius(Skin.ControlRadius),
                    Background = Skin.Surface(active),
                    BorderBrush = active ? Skin.Accent : Skin.Edge,
                    BorderThickness = new Thickness(active ? 1.5 : 1),
                };
                Grid.SetColumnSpan(surface, 3);
                tile.Children.Add(surface);
                Control badge = UiIcons.Create("document", active ? Skin.Accent : Skin.Muted, 18);
                badge.Margin = new Thickness(6, 0, 0, 0);
                tile.Children.Add(badge);
                TextBlock title = Skin.TextBlock(
                    entry.Title + (entry.Document?.Dirty == true || entry.PendingRaster != null ? " •" : ""),
                    12,
                    active ? Skin.Text : Skin.Muted
                );
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                title.Margin = new Thickness(6, 0, 2, 0);
                title.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
                Grid.SetColumn(title, 1);
                tile.Children.Add(title);
                Button close = Skin.Command("close", null, "탭 닫기", () =>
                    RunAsync(() => CloseEntries(new[] { target }))
                );
                Skin.Label(close, "탭 닫기");
                close.Width = 24;
                close.MinHeight = 22;
                close.Padding = new Thickness(0);
                close.Margin = new Thickness(0);
                Grid.SetColumn(close, 2);
                tile.Children.Add(close);
                if (active)
                {
                    Border stripe = new Border
                    {
                        Height = 2,
                        VerticalAlignment = VerticalAlignment.Top,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                            GradientStops = new GradientStops
                            {
                                Skin.TintStop(255, 0),
                                new GradientStop(Color.Parse("#85E1CD"), 1),
                            },
                        },
                    };
                    Grid.SetColumnSpan(stripe, 3);
                    tile.Children.Add(stripe);
                }
                tile.SizeChanged += delegate
                {
                    tile.Clip = new RectangleGeometry(
                        new Rect(tile.Bounds.Size),
                        Skin.ControlRadius,
                        Skin.ControlRadius
                    );
                };
                tile.PointerPressed += (_, e) =>
                {
                    if (e.Source is Button)
                        return;
                    PointerPoint point = e.GetCurrentPoint(tile);
                    if (point.Properties.IsMiddleButtonPressed)
                    {
                        RunAsync(() => CloseEntries(new[] { target }));
                        e.Handled = true;
                    }
                    else if (point.Properties.IsLeftButtonPressed)
                    {
                        dragTab = target.Id;
                        dragStart = e.GetPosition(this);
                    }
                };
                tile.PointerReleased += (_, e) =>
                {
                    if (dragTab.HasValue)
                    {
                        Guid from = dragTab.Value;
                        dragTab = null;
                        if (from != target.Id)
                            MoveTab(from, target.Id);
                        else
                            Safe(() => Activate(target));
                        e.Handled = true;
                    }
                };
                tile.PointerEntered += (_, e) =>
                {
                    if (
                        dragTab.HasValue
                        && e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed
                        && dragTab != target.Id
                        && Math.Abs(e.GetPosition(this).X - dragStart.X) > 7
                    )
                    {
                        MoveTab(dragTab.Value, target.Id);
                        dragStart = e.GetPosition(this);
                    }
                };
                ContextMenu menu = new ContextMenu();
                AddMenu(menu, "이름 변경…", () =>
                    RunAsync(async () =>
                    {
                        string name = await Prompt("탭 이름 변경", target.Title);
                        if (name != null && Entries.Contains(target))
                        {
                            RenameCapture(target, name);
                            target.Title = name;
                            if (target.Document != null)
                                target.Document.Title = name;
                            RefreshTabs();
                        }
                    })
                );
                AddMenu(menu, "닫기", () => RunAsync(() => CloseEntries(new[] { target })));
                AddMenu(menu, "다른 탭 닫기", () =>
                    RunAsync(() =>
                        CloseEntries(
                            Entries.Contains(target) ? Entries.Where(x => x != target).ToArray() : new TabEntry[0]
                        )
                    )
                );
                AddMenu(menu, "왼쪽 탭 닫기", () =>
                    RunAsync(() =>
                        CloseEntries(
                            Entries.Contains(target) ? Entries.Take(Entries.IndexOf(target)).ToArray() : new TabEntry[0]
                        )
                    )
                );
                AddMenu(menu, "오른쪽 탭 닫기", () =>
                    RunAsync(() =>
                        CloseEntries(
                            Entries.Contains(target)
                                ? Entries.Skip(Entries.IndexOf(target) + 1).ToArray()
                                : new TabEntry[0]
                        )
                    )
                );
                AddMenu(menu, "모든 탭 닫기", () =>
                    RunAsync(() => CloseEntries(Entries.Contains(target) ? Entries.ToArray() : new TabEntry[0]))
                );
                tile.ContextMenu = menu;
                Skin.Label(tile, entry.Title);
                tabs.Children.Add(tile);
            }
            RefreshTabWidths();
            RevealActiveTab();
        }

        void RevealActiveTab() =>
            Dispatcher.UIThread.Post(
                () =>
                {
                    tabs.Children.FirstOrDefault(x => x.Tag == Active)?.BringIntoView();
                    RefreshTabNavigation();
                },
                DispatcherPriority.Loaded
            );

        void RefreshTabWidths()
        {
            tabPrevious.IsVisible = tabNext.IsVisible =
                Entries.Count * 146 - 6 > ((Control)tabScroll.Parent).Bounds.Width - 41;
            double width = Math.Clamp((tabScroll.Bounds.Width - 6) / Math.Max(1, Entries.Count) - 6, 140, 218);
            foreach (Control tile in tabs.Children)
                tile.Width = width;
            RefreshTabNavigation();
        }

        void ScrollTabs(double delta)
        {
            tabScroll.Offset = new Vector(
                Math.Clamp(
                    tabScroll.Offset.X + delta,
                    0,
                    Math.Max(0, tabScroll.Extent.Width - tabScroll.Viewport.Width)
                ),
                0
            );
        }

        void RefreshTabNavigation()
        {
            if (tabPrevious == null || tabNext == null)
                return;
            tabPrevious.IsEnabled = tabScroll.Offset.X > .5;
            tabNext.IsEnabled = tabScroll.Offset.X < tabScroll.Extent.Width - tabScroll.Viewport.Width - .5;
        }

        public void MoveTab(Guid from, Guid to)
        {
            TabEntry a = Entries.FirstOrDefault(x => x.Id == from),
                b = Entries.FirstOrDefault(x => x.Id == to);
            if (a == null || b == null || a == b)
                return;
            int index = Entries.IndexOf(b);
            Entries.Remove(a);
            Entries.Insert(Math.Min(index, Entries.Count), a);
            RefreshTabs();
        }

        static void AddMenu(ContextMenu menu, string name, Action action, KeyGesture gesture = null)
        {
            MenuItem item = new MenuItem { Header = name, InputGesture = gesture };
            item.Click += delegate
            {
                action();
            };
            menu.Items.Add(item);
        }

        // 그리기 도구로 바꾸면 선택을 풀어, 펜 색을 바꾸다가 방금 만든 요소의 색까지 바뀌지 않게 한다. 선택 요소에만 그리는 범위는 예외다.
        Guid? deselected;

        void SelectTool(string tool)
        {
            if (!CommitText())
                return;
            EndWidthEdit();
            Canvas.Cancel();
            UseMarker(tool == "highlighter");
            Canvas.Tool = tool;
            bool paint = tool == "brush" || tool == "highlighter";
            if (
                Active?.Document?.Page.Selected is Guid id
                && (
                    paint && Canvas.PaintScope != PaintScope.SelectedElement
                    || tool == "line"
                    || tool == "rectangle"
                    || tool == "ellipse"
                    || tool == "arrow"
                )
            )
            {
                deselected = id;
                Active.Document.Page.Selected = null;
                Canvas.Refresh(false);
            }
            foreach (var pair in tools)
            {
                bool active = pair.Key == tool;
                pair.Value.Background = active ? Skin.Surface(true) : Brushes.Transparent;
                pair.Value.BorderBrush = active ? Skin.Accent : Brushes.Transparent;
                pair.Value.Content = UiIcons.Create(
                    pair.Key,
                    active ? Skin.Accent : Skin.Muted,
                    20 * Skin.ToolSize / 38
                );
            }
            RefreshInfo();
            inspectorScroll.Offset = new Vector(0, 0);
            Canvas.Focus();
        }

        void CanvasWheel(object sender, PointerWheelEventArgs e)
        {
            if (
                e.Handled
                || ModalDepth > 0
                || textEditor != null
                || colorFlyout.IsOpen
                || ShortcutInput(e.Source)
                || Active == null
            )
                return;
            if (Canvas.HasGesture || panPointer != null)
            {
                e.Handled = true;
                return;
            }
            if (
                (e.KeyModifiers & KeyModifiers.Control) == 0
                && (!OperatingSystem.IsMacOS() || (e.KeyModifiers & KeyModifiers.Meta) == 0)
            )
                return; // 기본 세로·Shift 가로·트랙패드 이동은 ScrollViewer가 처리한다.
            e.Handled = true;
            double delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
            if (delta == 0 || !Double.IsFinite(delta))
                return;
            Point pointer = e.GetPosition(scroll),
                image = e.GetPosition(Canvas);
            double oldZoom = Canvas.Zoom;
            Point pixel = new Point((image.X - CanvasView.Padding) / oldZoom, (image.Y - CanvasView.Padding) / oldZoom);
            SetZoom(oldZoom * Math.Pow(1.25, Math.Clamp(delta, -8, 8)));
            if (Canvas.Zoom == oldZoom)
                return;
            scroll.UpdateLayout();
            Point? origin = Canvas.TranslatePoint(new Point(0, 0), scroll);
            if (origin.HasValue)
                ScrollCanvas(
                    new Vector(
                        scroll.Offset.X + origin.Value.X + CanvasView.Padding + pixel.X * Canvas.Zoom - pointer.X,
                        scroll.Offset.Y + origin.Value.Y + CanvasView.Padding + pixel.Y * Canvas.Zoom - pointer.Y
                    )
                );
        }

        void ScrollCanvas(Vector offset) =>
            scroll.Offset = new Vector(
                Math.Clamp(offset.X, 0, Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width)),
                Math.Clamp(offset.Y, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height))
            );

        void PanKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && panPointer != null)
            {
                spacePan = false;
                EndPan();
                e.Handled = true;
                return;
            }
            if (
                e.Handled
                || e.Key != Key.Space
                || e.KeyModifiers != KeyModifiers.None
                || e.Source != Canvas
                || ModalDepth > 0
                || textEditor != null
                || ShortcutInput(e.Source)
                || Canvas.HasGesture
                || Active == null
            )
                return;
            spacePan = true;
            Canvas.NavigationPan = true;
            e.Handled = true;
        }

        void BeginPan(object sender, PointerPressedEventArgs e)
        {
            if (
                e.Handled
                || Active == null
                || ModalDepth > 0
                || textEditor != null
                || ShortcutInput(e.Source)
                || Canvas.HasGesture
                || panPointer != null
            )
                return;
            var kind = e.GetCurrentPoint(scroll).Properties.PointerUpdateKind;
            if (
                kind != PointerUpdateKind.MiddleButtonPressed
                && !(spacePan && kind == PointerUpdateKind.LeftButtonPressed)
            )
                return;
            panStart = e.GetPosition(scroll);
            panOffset = scroll.Offset;
            panPointer = e.Pointer;
            e.Pointer.Capture(scroll);
            Canvas.NavigationPan = true;
            e.Handled = true;
        }

        void MovePan(object sender, PointerEventArgs e)
        {
            if (panPointer != e.Pointer)
                return;
            Point position = e.GetPosition(scroll);
            ScrollCanvas(panOffset + new Vector(panStart.X - position.X, panStart.Y - position.Y));
            e.Handled = true;
        }

        void EndPan()
        {
            IPointer pointer = panPointer;
            panPointer = null;
            if (pointer?.Captured == scroll)
                pointer.Capture(null);
            Canvas.NavigationPan = spacePan;
        }

        void SetZoom(double zoom)
        {
            if (!CommitText())
            {
                SyncZoom();
                return;
            }
            Canvas.Cancel();
            Canvas.Zoom = Math.Clamp(zoom, .05, 16);
            Canvas.Refresh(false);
            SyncZoom();
        }

        void SyncZoom()
        {
            if (zoomValue == null)
                return;
            syncingZoom = true;
            try
            {
                zoomSlider.Value = Math.Log2(Math.Clamp(Canvas.Zoom, .05, 16));
                zoomValue.Content = Math.Round(Canvas.Zoom * 100).ToString(CultureInfo.InvariantCulture) + "%";
                Skin.Label(zoomValue, "현재 확대 비율 " + zoomValue.Content + ", 클릭하여 100%로 복원");
                Skin.Label(zoomSlider, "확대 비율 " + zoomValue.Content + ", 5~1600% 조절");
            }
            finally
            {
                syncingZoom = false;
            }
        }

        void Fit()
        {
            if (Active != null)
                SetZoom(
                    Math.Min(
                        (scroll.Viewport.Width - 64) / Active.Document.Page.W,
                        (scroll.Viewport.Height - 64) / Active.Document.Page.H
                    )
                );
        }

        void Undo()
        {
            if (!CommitText())
                return;
            EndWidthEdit();
            Canvas.Cancel();
            Active?.Document.Undo();
            Changed();
        }

        void Redo()
        {
            if (!CommitText())
                return;
            EndWidthEdit();
            Canvas.Cancel();
            Active?.Document.Redo();
            Changed();
        }

        internal void ReportRenderRecovery() =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!windowClosed && Canvas.RenderFailure == null)
                    RefreshInfo();
            });

        internal void ReportRenderFailure(string message) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!windowClosed)
                    status.Text = "표시를 중지했습니다. 문서는 유지됩니다. " + message;
            });

        public long HoldBytes(long bytes)
        {
            Document.ReserveWorkspace(bytes);
            transientBytes += bytes;
            SyncExternalBytes();
            return bytes;
        }

        public void ReleaseBytes(long bytes)
        {
            transientBytes -= bytes;
            SyncExternalBytes();
        }

        void SyncExternalBytes()
        {
            Document.ExternalRetainedBytes = transientBytes + closed.Sum(x => x.page.MemoryBytes);
        }

        void BeginWidthEdit()
        {
            if (colorFlyout.IsOpen)
                colorFlyout.Close(false);
            if (Active == null || widthBefore != null)
                return;
            Safe(() =>
            {
                Canvas.Cancel();
                long held = HoldBytes(Active.Document.Page.MemoryBytes);
                try
                {
                    widthBefore = Active.Document.Page.Clone();
                    widthDocument = Active.Document;
                }
                catch
                {
                    ReleaseBytes(held);
                    throw;
                }
            });
        }

        void EndWidthEdit()
        {
            if (widthBefore == null)
                return;
            Page before = widthBefore;
            Document doc = widthDocument;
            widthBefore = null;
            widthDocument = null;
            ReleaseBytes(before.MemoryBytes);
            Safe(() =>
            {
                doc.Record(before);
                Changed();
            });
        }

        void ApplyWidth()
        {
            if (Active == null)
                return;
            Document doc = Active.Document;
            Element el = doc.Page.Elements.FirstOrDefault(x => x.Id == doc.Page.Selected);
            if (el == null || el.Kind == "image" || el.Kind == "text")
                return;
            if (widthBefore != null)
            {
                SetLineWidth(el, Canvas.StrokeWidth);
                Canvas.Refresh(true);
            }
            else
            {
                doc.Change(p => SetLineWidth(p.Elements.First(x => x.Id == el.Id), Canvas.StrokeWidth));
                Changed();
            }
        }

        static void SetLineWidth(Element el, double width)
        {
            if (el.Kind == "stroke")
                el.SetStrokeWidth(width);
            else
                el.LineWidth = width;
        }

        bool StyleOn(string key) => styles[key].Tag is bool b && b;

        void ToggleStyle(string key)
        {
            styles[key].Tag = !StyleOn(key);
            RefreshStyles();
            Safe(ApplyTextStyle);
        }

        void RefreshStyles()
        {
            foreach (string key in styles.Keys)
                styles[key].Background = StyleOn(key) ? Skin.Surface(true) : Skin.Surface(false);
        }

        void FillStyle(Element el)
        {
            if (!double.TryParse(fontSize.Text, out double size) || size < 8 || size > 256)
                throw new InvalidOperationException("글자 크기는 8~256 px 범위로 입력하십시오.");
            el.FontSize = size;
            el.FontFamily = fonts.Value;
            el.TextBold = StyleOn("B");
            el.TextItalic = StyleOn("I");
            el.TextUnderline = StyleOn("U");
            el.TextStrike = StyleOn("S");
            FormattedText measured = new FormattedText(
                el.Text ?? "",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(
                    FontCatalog.Resolve(el.FontFamily),
                    el.TextItalic == true ? FontStyle.Italic : FontStyle.Normal,
                    el.TextBold == true ? FontWeight.Bold : FontWeight.Normal
                ),
                size,
                Brushes.Black
            );
            measured.MaxTextWidth = Math.Max(1, el.Box.W);
            el.Box.H = Math.Min(12000, Math.Max(24, (int)Math.Ceiling(measured.Height) + 8));
        }

        void ApplyTextStyle()
        {
            if (syncing || Active == null)
                return;
            ScheduleSessionRecovery();
            if (textEditor != null)
            {
                textEditor.FontFamily = FontCatalog.Resolve(fonts.Value);
                if (double.TryParse(fontSize.Text, out double size))
                    textEditor.FontSize = Math.Clamp(size, 8, 256) * Canvas.Zoom;
                textEditor.FontWeight = StyleOn("B") ? FontWeight.Bold : FontWeight.Normal;
                textEditor.FontStyle = StyleOn("I") ? FontStyle.Italic : FontStyle.Normal;
                TextDecorationCollection decorations = new TextDecorationCollection();
                if (StyleOn("U"))
                    decorations.Add(TextDecorations.Underline[0]);
                if (StyleOn("S"))
                    decorations.Add(TextDecorations.Strikethrough[0]);
                Avalonia.Controls.Documents.Inline.SetTextDecorations(textEditor, decorations);
                return;
            }
            Element el = Active.Document.Page.Elements.FirstOrDefault(x =>
                x.Id == Active.Document.Page.Selected && x.Kind == "text"
            );
            if (el != null)
            {
                Active.Document.Change(p => FillStyle(p.Elements.First(x => x.Id == el.Id)));
                Changed();
            }
        }

        public void EditText(Element element, Point point)
        {
            if (Active == null)
                return;
            keepToolOnCommit = true;
            bool committed;
            try
            {
                committed = CommitText();
            }
            finally
            {
                keepToolOnCommit = false;
            }
            if (!committed)
                return;
            textDocument = Active.Document;
            editingElement =
                element != null
                    ? element.Clone()
                    : new Element
                    {
                        Kind = "text",
                        Box = new Box(
                            (int)point.X,
                            (int)point.Y,
                            Math.Max(100, Math.Min(400, Active.Document.Page.W - (int)point.X)),
                            90
                        ),
                        Text = "",
                        Ink = Canvas.Ink.Clone(),
                        TextBackground = Canvas.TextBackground == null ? null : Canvas.TextBackground.Clone(),
                    };
            textBackdrop = Canvas.Brightness(
                new Rect(
                    editingElement.Box.X,
                    editingElement.Box.Y,
                    Math.Min(editingElement.Box.W, 200),
                    Math.Min(editingElement.Box.H, 48)
                )
            );
            if (element == null && !inkPicked)
                editingElement.Ink = ContrastInk(
                    editingElement.TextBackground is { A: > .5 } fill
                        ? fill.R * .2126 + fill.G * .7152 + fill.B * .0722
                        : textBackdrop
                );
            if (element != null)
            {
                Active.Document.Page.Selected = element.Id;
                SyncSelection();
            }
            else
                fonts.Value = currentTextFont;
            textEditor = new TextBox
            {
                Text = editingElement.Text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Width = Math.Max(120, editingElement.Box.W * Canvas.Zoom),
                MinHeight = 60,
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(3),
                CornerRadius = new CornerRadius(2),
            };
            Skin.Id(textEditor, "text-editor");
            StyleTextEditor();
            textEditor.Padding = new Thickness(0);
            textEditor.MinHeight = Math.Max(8, editingElement.Box.H * Canvas.Zoom);
            textEditor.Width = Math.Max(24, editingElement.Box.W * Canvas.Zoom) + 2 * textEditor.BorderThickness.Left;
            Avalonia.Controls.Canvas.SetLeft(
                textEditor,
                CanvasView.Padding + editingElement.Box.X * Canvas.Zoom - textEditor.BorderThickness.Left
            );
            Avalonia.Controls.Canvas.SetTop(
                textEditor,
                CanvasView.Padding + editingElement.Box.Y * Canvas.Zoom - textEditor.BorderThickness.Top
            );
            overlay.Children.Add(textEditor);
            Canvas.Refresh(false);
            overlay.IsHitTestVisible = true;
            ApplyTextStyle();
            textEditor.Focus();
            textEditor.CaretIndex = textEditor.Text.Length;
            // TextBox가 보조 키와 상관없이 Enter를 줄바꿈으로 먼저 처리하므로 그보다 앞선 Tunnel 단계에서 확정한다.
            textEditor.AddHandler(
                KeyDownEvent,
                (_, e) =>
                {
                    if (e.Handled || HasPreedit())
                        return;
                    if (e.Key == Key.Escape)
                    {
                        CancelText();
                        e.Handled = true;
                    }
                    else if (e.Key == Key.Enter && Command(e.KeyModifiers))
                    {
                        if (CommitText())
                            Canvas.Focus();
                        e.Handled = true;
                    }
                },
                RoutingStrategies.Tunnel
            );
            textEditor.TextChanged += (_, __) => RefreshTextDraft();
            RefreshInfo();
        }

        internal Guid? EditingTextElementId =>
            textEditor != null
            && editingElement != null
            && textDocument != null
            && ReferenceEquals(textDocument, Canvas.Document)
                ? editingElement.Id
                : (Guid?)null;

        void CancelText()
        {
            ClearTextEditor(true);
            ScheduleSessionRecovery();
        }

        void ClearTextEditor(bool refresh)
        {
            textEditor = null;
            textDocument = null;
            editingElement = null;
            liveTextLabel = null;
            overlay.Children.Clear();
            overlay.IsHitTestVisible = false;
            Canvas.Refresh(false);
            if (refresh)
                RefreshInfo();
            Canvas.Focus();
        }

        bool HasPreedit() =>
            textEditor != null
            && textEditor.GetVisualDescendants().OfType<TextPresenter>().Any(x => !string.IsNullOrEmpty(x.PreeditText));

        public bool CommitText()
        {
            if (colorFlyout.IsOpen)
                colorFlyout.Close(false);
            if (textEditor == null)
                return true;
            if (HasPreedit())
            {
                status.Text = "한글 조합을 완료한 후 편집을 확정하십시오.";
                return false;
            }
            Document target = textDocument;
            Element draft = editingElement.Clone();
            draft.Text = textEditor.Text ?? "";
            bool created = false;
            try
            {
                FillStyle(draft);
                created = !string.IsNullOrWhiteSpace(draft.Text) && !target.Page.Elements.Any(x => x.Id == draft.Id);
                if (!string.IsNullOrWhiteSpace(draft.Text) || target.Page.Elements.Any(x => x.Id == draft.Id))
                    target.Change(p =>
                    {
                        int index = p.Elements.FindIndex(x => x.Id == draft.Id);
                        if (index >= 0)
                            p.Elements[index] = draft;
                        else
                            p.Elements.Add(draft);
                        p.Selected = draft.Id;
                    });
            }
            catch (Exception ex)
            {
                ShowError(ex);
                return false;
            }
            ClearTextEditor(false);
            Changed();
            if (created && !keepToolOnCommit && Active != null && Active.Document == target)
                SelectTool("move");
            return true;
        }

        public void PreviewSize(int w, int h)
        {
            geometry.Text = $"{w} × {h} px\n미리보기";
        }

        public void ElementMenu(Control target)
        {
            if (Active?.Document?.Page.Selected is not Guid id)
                return;
            elementMenuAt = DateTime.UtcNow;
            BuildElementMenu(Active, Active.Document, id).Open(target);
        }

        public void ChangeOrder(int direction)
        {
            if (colorFlyout.IsOpen)
                colorFlyout.Close(false);
            if (Active == null)
                return;
            Document target = Active.Document;
            int index = target.Page.Elements.FindIndex(x => x.Id == target.Page.Selected);
            if (index < 0)
                return;
            int dest =
                direction == 2 ? target.Page.Elements.Count - 1
                : direction == -2 ? 0
                : index + direction;
            if (dest < 0 || dest >= target.Page.Elements.Count || dest == index)
                return;
            target.Change(p =>
            {
                Element el = p.Elements[index];
                p.Elements.RemoveAt(index);
                p.Elements.Insert(dest, el);
            });
            Changed();
        }

        public void FixtureSmoke()
        {
            Document doc = Active.Document;
            doc.Change(p =>
            {
                p.Elements.Add(
                    new Element
                    {
                        Kind = "text",
                        Text = "PickCanvas · 픽캔버스",
                        FontFamily = defaultFont,
                        FontSize = 30,
                        TextBold = true,
                        Ink = new Ink(.16, .21, .23),
                        Box = new Box(44, 42, 550, 64),
                    }
                );
                p.Elements.Add(
                    new Element
                    {
                        Kind = "rectangle",
                        Box = new Box(44, 220, 240, 130),
                        LineWidth = 3,
                        Ink = new Ink(.26, .65, .57),
                    }
                );
                p.Elements.Add(
                    new Element
                    {
                        Kind = "arrow",
                        Box = new Box(310, 235, 125, 90),
                        LineWidth = 5,
                        Ink = new Ink(.72, .33, .47),
                    }
                );
                p.Elements.Add(
                    new Element
                    {
                        Kind = "ellipse",
                        Box = new Box(465, 220, 120, 130),
                        LineWidth = 3,
                        Ink = new Ink(.38, .47, .65),
                    }
                );
            });
            doc.MarkSaved();
            Changed();
            Fit();
        }

        static bool Command(KeyModifiers keys) =>
            (keys & (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) != 0;
    }
}
