using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public static class Skin
    {
        public static SolidColorBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));

        public static readonly IBrush Background = Brush("#292C2E"),
            Card = Brush("#303437"),
            Text = Brush("#EEF0F1"),
            Muted = Brush("#A4AAAE"),
            Accent = Brush("#8EE2CE"),
            ProjectAccent = Brush("#C5B5EE");

        // 테마에 따라 바뀌는 선과 작업 영역. Line은 카드·구획, Edge는 누를 수 있는 컨트롤, Stage는 캔버스 바깥이다.
        public static readonly IBrush Line = Brush("#4A5053"),
            Edge = Brush("#555B5E"),
            Stage = Brush("#1A1D1E");

        // 글자 시각 중심이 기준선에서 올라간 비율(em). 한글·숫자·영문 대문자의 중간값이다.
        public const double VisualCenterEm = 0.37;

        // 기본 컨트롤 높이. 버튼·입력·스와치가 같은 줄에서 같은 높이를 쓰게 한다.
        public const double ControlHeight = 30;

        // 모서리는 누르는 것과 담는 것 두 단계만 쓴다.
        public const double ControlRadius = 8,
            PanelRadius = 12;

        // 라이트 카드 위의 작은 강조 글자도 4.5:1 대비를 넘기는 민트다.
        const string LightAccent = "#1F7867";
        static bool light,
            configured;
        static int surfaceCreated,
            tintStopCreated;
        static readonly List<(WeakReference<LinearGradientBrush> brush, bool selected)> surfaces =
            new List<(WeakReference<LinearGradientBrush>, bool)>();
        static readonly List<WeakReference<GradientStop>> tintStops = new List<WeakReference<GradientStop>>();
        static Color PanelTint => light ? Color.Parse("#5BAF9F") : Color.FromRgb(246, 153, 183);

        public static GradientStop TintStop(byte alpha, double offset)
        {
            Color tint = PanelTint;
            GradientStop stop = new GradientStop(Color.FromArgb(alpha, tint.R, tint.G, tint.B), offset);
            if (++tintStopCreated % 256 == 0)
                tintStops.RemoveAll(item => !item.TryGetTarget(out _));
            tintStops.Add(new WeakReference<GradientStop>(stop));
            return stop;
        }

        public static bool IsLight => light;

        public static IBrush Surface(bool selected)
        {
            Color basic = light ? Color.Parse("#EFF1F2") : Color.FromRgb(48, 52, 55),
                ink = selected ? Color.FromRgb(115, 221, 205) : PanelTint;
            Color Mix(double a) =>
                Color.FromRgb(
                    (byte)(basic.R * (1 - a) + ink.R * a),
                    (byte)(basic.G * (1 - a) + ink.G * a),
                    (byte)(basic.B * (1 - a) + ink.B * a)
                );
            LinearGradientBrush brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Mix(.15), 0),
                    new GradientStop(Mix(.06), .264),
                    new GradientStop(basic, .72),
                    new GradientStop(basic, 1),
                },
            };
            if (++surfaceCreated % 256 == 0)
                surfaces.RemoveAll(item => !item.brush.TryGetTarget(out LinearGradientBrush alive));
            surfaces.Add((new WeakReference<LinearGradientBrush>(brush), selected));
            return brush;
        }

        // 목록 행 선택용. 바탕을 덮지 않고 같은 방향·같은 위치의 투명 번짐만 얹어서 Fluent 기본 파랑 대신 쓴다.
        public static IBrush SelectionWash(bool lightTheme)
        {
            Color ink = lightTheme ? Color.FromRgb(39, 139, 119) : Color.FromRgb(115, 221, 205);
            return new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb((byte)(lightTheme ? 56 : 64), ink.R, ink.G, ink.B), 0),
                    new GradientStop(Color.FromArgb((byte)(lightTheme ? 22 : 26), ink.R, ink.G, ink.B), .264),
                    new GradientStop(Color.FromArgb(0, ink.R, ink.G, ink.B), .72),
                    new GradientStop(Color.FromArgb(0, ink.R, ink.G, ink.B), 1),
                },
            };
        }

        public static void SetLight(bool value)
        {
            if (light == value)
                return;
            light = value;
            ((SolidColorBrush)Background).Color = Color.Parse(value ? "#F7F8F8" : "#292C2E");
            ((SolidColorBrush)Card).Color = Color.Parse(value ? "#EFF1F2" : "#303437");
            ((SolidColorBrush)Text).Color = Color.Parse(value ? "#252B2E" : "#EEF0F1");
            ((SolidColorBrush)Muted).Color = Color.Parse(value ? "#5C676D" : "#A4AAAE");
            ((SolidColorBrush)Accent).Color = Color.Parse(value ? LightAccent : "#8EE2CE");
            ((SolidColorBrush)Line).Color = Color.Parse(value ? "#D0D7DA" : "#4A5053");
            ((SolidColorBrush)Edge).Color = Color.Parse(value ? "#B4BCC0" : "#555B5E");
            ((SolidColorBrush)Stage).Color = Color.Parse(value ? "#E6EAEC" : "#1A1D1E");
            var old = surfaces.ToArray();
            surfaces.Clear();
            foreach (var item in old)
                if (item.brush.TryGetTarget(out LinearGradientBrush brush))
                {
                    LinearGradientBrush replacement = (LinearGradientBrush)Surface(item.selected);
                    brush.GradientStops = replacement.GradientStops;
                    surfaces[^1] = (new WeakReference<LinearGradientBrush>(brush), item.selected);
                }
            ((SolidColorBrush)ProjectAccent).Color = Color.Parse(value ? "#27766A" : "#C5B5EE");
            Color tint = PanelTint;
            tintStops.RemoveAll(item => !item.TryGetTarget(out _));
            foreach (var item in tintStops)
                if (item.TryGetTarget(out GradientStop stop))
                    stop.Color = Color.FromArgb(stop.Color.A, tint.R, tint.G, tint.B);
        }

        public static void Label(Control item, string text)
        {
            AutomationProperties.SetName(item, text);
            ToolTip.SetTip(item, text);
        }

        // 풍선 도움말에만 단축키를 붙이고 접근성 이름은 명령 이름 그대로 둔다.
        public static T Tip<T>(T item, string text, string keys = null)
            where T : Control
        {
            ToolTip.SetTip(item, keys == null ? text : text + "  " + keys);
            return item;
        }

        public static void Id(Control item, string id)
        {
            AutomationProperties.SetAutomationId(item, id);
        }

        public static TextBlock TextBlock(string text, double size = 12, IBrush color = null) =>
            new TextBlock
            {
                Text = text,
                FontSize = size,
                Foreground = color ?? Text,
                VerticalAlignment = VerticalAlignment.Center,
            };

        public static Button Button(string text, string name, Action action)
        {
            Button b = new Button
            {
                Content = text,
                Foreground = Text,
                Background = Surface(false),
                BorderBrush = Edge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(ControlRadius),
                Padding = new Thickness(10, 0),
                Margin = new Thickness(3),
                MinHeight = ControlHeight,
                Height = ControlHeight,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Label(b, name);
            b.Click += delegate
            {
                action();
            };
            return b;
        }

        public static Button Command(
            string icon,
            string text,
            string name,
            Action action,
            bool primary = false,
            IBrush tint = null
        )
        {
            Button b = Button("", name, action);
            b.Height = 32;
            b.Margin = new Thickness(2, 0);
            b.Padding = new Thickness(text == null ? 0 : 10, 0);
            b.Background = primary ? Surface(true) : Brushes.Transparent;
            b.BorderBrush = primary ? Edge : Brushes.Transparent;
            StackPanel content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            content.Children.Add(UiIcons.Create(icon, tint ?? (primary ? Text : Muted), 20));
            if (text != null)
            {
                TextBlock label = TextBlock(text, 12, tint ?? Text);
                label.FontWeight = FontWeight.SemiBold;
                content.Children.Add(label);
            }
            else
                b.Width = 32;
            b.Content = content;
            return b;
        }

        // 도구 버튼은 가로=세로의 라운드 정사각형이고 아이콘이 정중앙에 온다.
        public const double ToolSize = 30;

        public static Button ToolButton(string icon, string name, Action action)
        {
            Button b = Command(icon, null, name, action);
            b.Width = ToolSize;
            b.Height = ToolSize;
            b.MinWidth = ToolSize;
            b.MinHeight = ToolSize;
            b.Content = UiIcons.Create(icon, Muted, 20 * ToolSize / 38);
            b.Margin = new Thickness(0);
            b.Padding = new Thickness(0);
            b.CornerRadius = new CornerRadius(ControlRadius);
            b.HorizontalAlignment = HorizontalAlignment.Center;
            return b;
        }

        // Fluent Slider 템플릿은 위·아래 여백(SliderPreContentMargin/SliderPostContentMargin = GridLength 15)에 Thumb 20을 더해 실제로 50 높이이고,
        // Height=32만 주면 Track·Thumb이 y=15~35로 아래에 쏠린다(실측 Avalonia 12.1.4). 여백을 6으로 줄여 6+20+6=32가 되어 Track·Thumb 중심이 컨트롤 중심(16)에 온다.
        // 값은 반드시 GridLength여야 한다(double이면 InvalidCastException). 같은 줄의 라벨·값·입력도 32 행에서 가운데로 맞춘다.
        public const double SliderHeight = 32;

        public static Slider Slider(double min, double max, double value, string id, string name)
        {
            Slider slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = value,
                Height = SliderHeight,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            slider.Resources["SliderHorizontalHeight"] = SliderHeight;
            slider.Resources["SliderPreContentMargin"] = new GridLength(6);
            slider.Resources["SliderPostContentMargin"] = new GridLength(6);
            if (id != null)
                Id(slider, id);
            if (name != null)
                Label(slider, name);
            return slider;
        }

        public static Button SquareButton(string text, string name, Action action, double size = ControlHeight)
        {
            Button b = Button(text, name, action);
            b.Width = size;
            b.MinWidth = size;
            b.Height = size;
            b.MinHeight = size;
            b.Padding = new Thickness(0);
            b.Margin = new Thickness(0);
            return b;
        }

        // 비정사각 카드도 실제 45도(좌하→우상)가 되도록 크기에서 절대 좌표 축을 계산한다. 모서리-모서리 상대 좌표는 종횡비에 따라 각도가 달라진다.
        public static IBrush Surface45(Size size, bool selected)
        {
            LinearGradientBrush brush = (LinearGradientBrush)Surface(selected);
            double w = size.Width,
                h = size.Height;
            if (w <= 0 || h <= 0)
                return brush;
            double quarter = (w + h) / 4;
            brush.StartPoint = new RelativePoint(w / 2 - quarter, h / 2 + quarter, RelativeUnit.Absolute);
            brush.EndPoint = new RelativePoint(w / 2 + quarter, h / 2 - quarter, RelativeUnit.Absolute);
            return brush;
        }

        // 약한 표면 하이라이트는 흰색 최대 3.5%.
        public static IBrush Highlight() =>
            new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(9, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), .6),
                },
            };

        // Mac StudioCard 순서: 불투명 바탕 → 흰색 최대 3.5% 표면 하이라이트 → 로즈 알파 그라데이션(끝점도 로즈 RGB) → 얇은 테두리. 모든 층이 패딩 밖 카드 전체를 덮는다.
        static IBrush RoseWash(Size size)
        {
            double w = size.Width,
                h = size.Height,
                quarter = (w + h) / 4;
            LinearGradientBrush brush = new LinearGradientBrush
            {
                GradientStops = new GradientStops
                {
                    TintStop(38, 0),
                    TintStop(15, .264),
                    TintStop(0, .72),
                    TintStop(0, 1),
                },
            };
            if (w > 0 && h > 0)
            {
                brush.StartPoint = new RelativePoint(w / 2 - quarter, h / 2 + quarter, RelativeUnit.Absolute);
                brush.EndPoint = new RelativePoint(w / 2 + quarter, h / 2 - quarter, RelativeUnit.Absolute);
            }
            else
            {
                brush.StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative);
                brush.EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative);
            }
            return brush;
        }

        public static Border CardPanel(Control child)
        {
            Border highlight = new Border
                {
                    IsHitTestVisible = false,
                    CornerRadius = new CornerRadius(PanelRadius - 1),
                    Background = Highlight(),
                },
                rose = new Border
                {
                    IsHitTestVisible = false,
                    CornerRadius = new CornerRadius(PanelRadius - 1),
                    Background = RoseWash(default(Size)),
                };
            Grid layers = new Grid();
            layers.Children.Add(highlight);
            layers.Children.Add(rose);
            layers.Children.Add(new Border { Padding = new Thickness(12), Child = child });
            Border accentLine = new Border
            {
                Width = 68,
                Height = 2,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(16, 0, 0, 0),
                Background = Accent,
                IsHitTestVisible = false,
                OpacityMask = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops = new GradientStops
                    {
                        new GradientStop(Colors.White, 0),
                        new GradientStop(Colors.Transparent, 1),
                    },
                },
            };
            Id(accentLine, "card-accent-line");
            layers.Children.Add(accentLine);
            Border card = new Border
            {
                Background = Card,
                BorderBrush = Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(PanelRadius),
                Margin = new Thickness(0, 0, 0, 12),
                Child = layers,
            };
            card.SizeChanged += (sender, e) => rose.Background = RoseWash(e.NewSize);
            return card;
        }

        // 한 줄에 놓이는 입력은 높이와 기준선을 같이 맞춘다.
        public static TextBox Field(string text, double width, string name)
        {
            TextBox box = new TextBox
            {
                Text = text,
                Width = width,
                Height = ControlHeight,
                MinHeight = ControlHeight,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            Label(box, name);
            return box;
        }

        // 폰트별 세로 보정. 선(글자) 상자의 가운데와 글자의 시각 중심 사이 차이를 px로 돌려준다(양수=아래로).
        static readonly Dictionary<string, double> shifts = new Dictionary<string, double>();

        public static double TextShift(FontFamily family, FontStyle style, FontWeight weight, double size)
        {
            if (family == null || size <= 0)
                return 0;
            string key = family.Name + "|" + (int)style + "|" + (int)weight;
            double em;
            if (!shifts.TryGetValue(key, out em))
            {
                em = 0;
                GlyphTypeface glyph;
                if (
                    FontManager.Current.TryGetGlyphTypeface(new Typeface(family, style, weight), out glyph)
                    && glyph != null
                )
                {
                    FontMetrics m = glyph.Metrics;
                    double design = m.DesignEmHeight > 0 ? m.DesignEmHeight : 1000;
                    double ascent = Math.Abs(m.Ascent) / design,
                        descent = Math.Abs(m.Descent) / design,
                        gap = Math.Max(0, m.LineGap) / design;
                    double box = ascent + descent + gap;
                    em = box / 2 - (ascent - VisualCenterEm);
                }
                shifts[key] = em;
            }
            return Math.Round(em * size * 2) / 2;
        }

        static void FitText(TextBlock block)
        {
            if (
                block.GetVisualAncestors().OfType<Button>().Any(b => b.Classes.Contains("ink-centered"))
                && !String.IsNullOrWhiteSpace(block.Text)
            )
            {
                // 윤곽으로 맞춘 작은 줌 글자는 glyph hinting/기준선 snap으로 다시 밀리지 않게 한다.
                TextOptions.SetTextHintingMode(block, TextHintingMode.None);
                TextOptions.SetBaselinePixelAlignment(block, BaselinePixelAlignment.Unaligned);
                FormattedText text = new FormattedText(
                    block.Text,
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(block.FontFamily, block.FontStyle, block.FontWeight),
                    block.FontSize,
                    Brushes.White
                );
                Geometry shape = text.BuildGeometry(default(Point));
                Rect ink = shape?.Bounds ?? default(Rect);
                if (ink.Width > 0 && ink.Height > 0)
                {
                    block.RenderTransform = new TranslateTransform(
                        text.Width / 2 - ink.Center.X,
                        text.Height / 2 - ink.Center.Y
                    );
                    return;
                }
            }
            double shift = TextShift(block.FontFamily, block.FontStyle, block.FontWeight, block.FontSize);
            block.RenderTransform = Math.Abs(shift) < .25 ? null : new TranslateTransform(0, shift);
        }

        static void FitField(TextBox box)
        {
            if (box.AcceptsReturn)
                return;
            double shift = TextShift(box.FontFamily, box.FontStyle, box.FontWeight, box.FontSize);
            double baseline = 4;
            box.Padding = new Thickness(8, Math.Max(0, baseline + shift), 8, Math.Max(0, baseline - shift));
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, object> fitted =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Control, object>();

        static bool IsFontProperty(AvaloniaProperty p) =>
            p.Name == "FontFamily" || p.Name == "FontSize" || p.Name == "FontWeight" || p.Name == "FontStyle";

        static bool First(Control control)
        {
            if (fitted.TryGetValue(control, out object _))
                return false;
            fitted.Add(control, new object());
            return true;
        }

        // 앱 전체에서 Fluent 기본 파랑·검정 포커스·글꼴 편향을 같은 규칙으로 바꾼다. 한 번만 설치한다.
        public static void ConfigureApp()
        {
            Application app = Application.Current;
            if (configured || app == null)
                return;
            configured = true;
            foreach (ThemeVariant variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                bool l = variant == ThemeVariant.Light;
                ResourceDictionary d = new ResourceDictionary();
                Color accent = Color.Parse(l ? LightAccent : "#8EE2CE");
                d["SystemAccentColor"] = accent;
                d["SystemAccentColorLight1"] = accent;
                d["SystemAccentColorLight2"] = accent;
                d["SystemAccentColorLight3"] = accent;
                d["SystemAccentColorDark1"] = accent;
                d["SystemAccentColorDark2"] = accent;
                d["SystemAccentColorDark3"] = accent;
                IBrush field = Brush(l ? "#FFFFFF" : "#25292B"),
                    fieldHover = Brush(l ? "#FFFFFF" : "#2A2F31"),
                    fieldFocus = Brush(l ? "#FFFFFF" : "#2A2F31"),
                    fieldOff = Brush(l ? "#E6E9EA" : "#202325"),
                    text = Brush(l ? "#252B2E" : "#EEF0F1"),
                    textOff = Brush(l ? "#8A9499" : "#6D7478"),
                    border = Brush(l ? "#B4BCC0" : "#505659"),
                    borderHover = Brush(l ? "#8B979C" : "#6C7377"),
                    mint = Brush(l ? LightAccent : "#8EE2CE");
                d["TextControlBackground"] = field;
                d["TextControlBackgroundPointerOver"] = fieldHover;
                d["TextControlBackgroundFocused"] = fieldFocus;
                d["TextControlBackgroundDisabled"] = fieldOff;
                d["TextControlForeground"] = text;
                d["TextControlForegroundPointerOver"] = text;
                d["TextControlForegroundFocused"] = text;
                d["TextControlForegroundDisabled"] = textOff;
                d["TextControlBorderBrush"] = border;
                d["TextControlBorderBrushPointerOver"] = borderHover;
                d["TextControlBorderBrushFocused"] = mint;
                d["TextControlBorderBrushDisabled"] = border;
                d["TextControlSelectionHighlightColor"] = Color.FromArgb(
                    (byte)(l ? 96 : 110),
                    accent.R,
                    accent.G,
                    accent.B
                );
                IBrush wash = SelectionWash(l),
                    hover = Brush(l ? "#14000000" : "#14FFFFFF"),
                    press = Brush(l ? "#22000000" : "#22FFFFFF");
                d["SystemControlHighlightListAccentLowBrush"] = wash;
                d["SystemControlHighlightListAccentMediumBrush"] = wash;
                d["SystemControlHighlightListAccentHighBrush"] = wash;
                d["ListBoxItemBackgroundSelectedDisabled"] = wash;
                d["ListBoxItemBackgroundSelected"] = wash;
                d["ListBoxItemBackgroundSelectedPointerOver"] = wash;
                d["ListBoxItemBackgroundSelectedPressed"] = wash;
                d["ListBoxItemBackgroundPointerOver"] = hover;
                d["ListBoxItemBackgroundPressed"] = press;
                d["ListBoxItemForegroundSelected"] = text;
                d["ListBoxItemForegroundSelectedPointerOver"] = text;
                d["ListBoxItemForegroundSelectedPressed"] = text;
                d["ButtonBackgroundPointerOver"] = hover;
                d["ButtonBackgroundPressed"] = press;
                d["ButtonBorderBrushPointerOver"] = mint;
                d["ButtonBorderBrushPressed"] = mint;
                d["ButtonForeground"] = text;
                d["ButtonForegroundPointerOver"] = text;
                d["ButtonForegroundPressed"] = text;
                d["ButtonBackgroundDisabled"] = Brushes.Transparent;
                d["ButtonBorderBrushDisabled"] = Brushes.Transparent;
                d["ButtonForegroundDisabled"] = textOff;
                d["SliderTrackValueFill"] = mint;
                d["SliderTrackValueFillPointerOver"] = mint;
                d["SliderTrackValueFillPressed"] = mint;
                d["SliderThumbBackground"] = mint;
                d["SliderThumbBackgroundPointerOver"] = mint;
                d["SliderThumbBackgroundPressed"] = mint;
                d["MenuFlyoutItemBackgroundPointerOver"] = hover;
                d["MenuFlyoutItemBackgroundPressed"] = press;
                app.Resources.ThemeDictionaries[variant] = d;
            }
            Style item = new Style(x => x.OfType<ListBoxItem>());
            item.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 0)));
            item.Setters.Add(new Setter(Layoutable.MinHeightProperty, 36.0));
            item.Setters.Add(new Setter(Layoutable.MarginProperty, new Thickness(0, 0, 0, 3)));
            item.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(ControlRadius)));
            item.Setters.Add(new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            item.Setters.Add(new Setter(Control.FocusAdornerProperty, null));
            app.Styles.Add(item);
            Style selected = new Style(x =>
                x.OfType<ListBoxItem>()
                    .Class(":selected")
                    .Template()
                    .OfType<ContentPresenter>()
                    .Name("PART_ContentPresenter")
            );
            selected.Setters.Add(new Setter(ContentPresenter.BackgroundProperty, SelectionWash(false)));
            selected.Setters.Add(new Setter(ContentPresenter.BorderBrushProperty, Brush("#8E8EE2CE")));
            selected.Setters.Add(new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(1)));
            app.Styles.Add(selected);
            Style disabled = new Style(x => x.OfType<Button>().Class(":disabled"));
            disabled.Setters.Add(new Setter(Visual.OpacityProperty, .38));
            app.Styles.Add(disabled);
            Style boxes = new Style(x => x.OfType<TextBox>());
            boxes.Setters.Add(new Setter(Layoutable.MinHeightProperty, ControlHeight));
            boxes.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(ControlRadius)));
            app.Styles.Add(boxes);
            Control.LoadedEvent.AddClassHandler<TextBlock>(
                (block, e) =>
                {
                    FitText(block);
                    if (First(block))
                        block.PropertyChanged += (s, a) =>
                        {
                            if (IsFontProperty(a.Property) || a.Property == Avalonia.Controls.TextBlock.TextProperty)
                                FitText(block);
                        };
                }
            );
            Control.LoadedEvent.AddClassHandler<TextBox>(
                (box, e) =>
                {
                    FitField(box);
                    if (First(box))
                        box.PropertyChanged += (s, a) =>
                        {
                            if (IsFontProperty(a.Property))
                                FitField(box);
                        };
                }
            );
        }
    }
}
