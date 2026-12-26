using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PickCanvas
{
    // 색상 버튼 아래에 붙는 풍부한 색상 팝업이다. 별도 모달 창을 쓰지 않는다.
    // 조작 중에는 live 콜백으로 바로 미리 보여 주고, 닫을 때 closed(true=확정, false=취소)로 한 번만 알려서 호출자가 Undo 한 번으로 묶는다.
    public sealed class ColorFlyout
    {
        readonly Flyout flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard,
        };
        readonly Border oldColor = new Border { CornerRadius = new CornerRadius(6, 0, 0, 6) },
            newColor = new Border { CornerRadius = new CornerRadius(0, 6, 6, 0) };
        readonly Slider hue = Make(0, 360),
            saturation = Make(0, 100),
            brightness = Make(0, 100),
            alpha = Make(0, 100);
        readonly TextBlock hueText = Skin.TextBlock("", 11, Skin.Muted),
            saturationText = Skin.TextBlock("", 11, Skin.Muted),
            brightnessText = Skin.TextBlock("", 11, Skin.Muted),
            alphaText = Skin.TextBlock("", 11, Skin.Muted),
            note = Skin.TextBlock("", 11, Skin.Muted);
        readonly TextBox hex = Skin.Field("", 96, "색상값 #RRGGBB 또는 #RRGGBBAA");
        Button none;
        readonly ScrollViewer scroll;
        readonly SaturationValuePlane plane;
        Action<Color?> live;
        Action<bool> closed;
        Color original;
        bool originalNone,
            isNone,
            updating,
            canceled,
            alphaOn = true,
            open,
            hexDirty;
        double h,
            s,
            v,
            a = 1,
            originalHue;
        Color? exact;
        public bool IsOpen
        {
            get { return open; }
        }
        public Color Current
        {
            get { return ToColor(); }
        }
        public bool CurrentIsNone
        {
            get { return isNone; }
        }
        const double RowHeight = 24,
            Cell = 22,
            Gap = 2;

        static Slider Make(double min, double max)
        {
            Slider slider = Skin.Slider(min, max, min, null, null);
            slider.Height = RowHeight;
            slider.Resources["SliderHorizontalHeight"] = RowHeight;
            slider.Resources["SliderPreContentMargin"] = new GridLength(2);
            slider.Resources["SliderPostContentMargin"] = new GridLength(2);
            return slider;
        }

        public ColorFlyout()
        {
            Skin.Id(hex, "color-hex");
            Skin.Id(hue, "color-hue");
            Skin.Id(saturation, "color-saturation");
            Skin.Id(brightness, "color-brightness");
            Skin.Id(alpha, "color-alpha");
            Skin.Id(oldColor, "color-old");
            Skin.Id(newColor, "color-new");
            Skin.Label(hue, "색상");
            Skin.Label(saturation, "채도");
            Skin.Label(brightness, "밝기");
            Skin.Label(alpha, "불투명도");
            // 본문은 스크롤되고 취소·적용 버튼은 항상 아래에 고정된다.
            StackPanel body = new StackPanel { Spacing = 6 };
            Skin.Id(body, "color-body");
            Grid panel = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                RowSpacing = 6,
                Width = 224,
            };
            Skin.Id(panel, "color-panel");
            Grid preview = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
            preview.Children.Add(oldColor);
            Grid.SetColumn(newColor, 1);
            preview.Children.Add(newColor);
            Border previewFrame = new Border
            {
                Height = 30,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Checker(),
                CornerRadius = new CornerRadius(Skin.ControlRadius),
                BorderBrush = Skin.Edge,
                BorderThickness = new Thickness(1),
                Child = preview,
                ClipToBounds = true,
            };
            hex.Height = 30;
            hex.MinHeight = 30;
            hex.VerticalAlignment = VerticalAlignment.Center;
            Grid previewRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 6,
                Height = 30,
            };
            previewRow.Children.Add(previewFrame);
            Grid.SetColumn(hex, 1);
            previewRow.Children.Add(hex);
            body.Children.Add(previewRow);
            body.Children.Add(Skin.TextBlock("이전  ·  새 색", 10, Skin.Muted));
            Grid spectrum = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,28"),
                RowDefinitions = new RowDefinitions("Auto,144"),
                ColumnSpacing = 8,
                RowSpacing = 4,
            };
            spectrum.Children.Add(Skin.TextBlock("채도 · 밝기", 11, Skin.Muted));
            TextBlock hueTitle = Skin.TextBlock("색조", 10, Skin.Muted);
            hueTitle.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(hueTitle, 1);
            spectrum.Children.Add(hueTitle);
            plane = new SaturationValuePlane(this);
            Skin.Id(plane, "color-sv");
            Skin.Label(plane, "채도·밝기 선택. 좌우 키로 채도, 위아래 키로 밝기를 조절하십시오.");
            Grid.SetRow(plane, 1);
            spectrum.Children.Add(plane);
            Grid hueColumn = new Grid { RowDefinitions = new RowDefinitions("*,18") };
            Grid.SetColumn(hueColumn, 1);
            Grid.SetRow(hueColumn, 1);
            Grid hueTrack = new Grid();
            Border rainbow = new Border
            {
                Margin = new Thickness(6, 12, 6, 12),
                CornerRadius = new CornerRadius(3),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops = new GradientStops
                    {
                        new GradientStop(Colors.Red, 0),
                        new GradientStop(Colors.Yellow, 1.0 / 6),
                        new GradientStop(Colors.Lime, 2.0 / 6),
                        new GradientStop(Colors.Cyan, 3.0 / 6),
                        new GradientStop(Colors.Blue, 4.0 / 6),
                        new GradientStop(Colors.Magenta, 5.0 / 6),
                        new GradientStop(Colors.Red, 1),
                    },
                },
            };
            Skin.Id(rainbow, "color-hue-spectrum");
            hueTrack.Children.Add(rainbow);
            // 고정 28폭으로 늘리지 않고 Fluent의 세로 측정 폭을 28폭 색조 열 중앙에 놓는다.
            hue.Orientation = Orientation.Vertical;
            hue.IsDirectionReversed = true;
            hue.Height = Double.NaN;
            hue.Width = Double.NaN;
            hue.HorizontalAlignment = HorizontalAlignment.Center;
            hue.VerticalAlignment = VerticalAlignment.Stretch;
            hue.Resources["SliderVerticalWidth"] = 24.0;
            foreach (
                string key in new[]
                {
                    "SliderTrackFill",
                    "SliderTrackFillPointerOver",
                    "SliderTrackFillPressed",
                    "SliderTrackValueFill",
                    "SliderTrackValueFillPointerOver",
                    "SliderTrackValueFillPressed",
                }
            )
                hue.Resources[key] = Brushes.Transparent;
            hueTrack.Children.Add(hue);
            hueColumn.Children.Add(hueTrack);
            hueText.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetRow(hueText, 1);
            hueColumn.Children.Add(hueText);
            spectrum.Children.Add(hueColumn);
            body.Children.Add(spectrum);
            body.Children.Add(Palette());
            body.Children.Add(Row("채도", saturation, saturationText));
            body.Children.Add(Row("밝기", brightness, brightnessText));
            body.Children.Add(Row("불투명도", alpha, alphaText));
            note.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(note);
            scroll = new ScrollViewer
            {
                Content = body,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            Skin.Id(scroll, "color-scroll");
            panel.Children.Add(scroll);
            Grid buttons = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 8,
                Height = Skin.ControlHeight,
            };
            Grid.SetRow(buttons, 1);
            Skin.Id(buttons, "color-buttons");
            Button cancel = Skin.Button("취소", "변경 취소", () =>
            {
                canceled = true;
                flyout.Hide();
            });
            cancel.Margin = new Thickness(0);
            Skin.Id(cancel, "color-cancel");
            Button apply = Skin.Button("적용", "색상 적용", () =>
            {
                flyout.Hide();
            });
            apply.Margin = new Thickness(0);
            Skin.Id(apply, "color-apply");
            Grid.SetColumn(apply, 1);
            cancel.MinWidth = 72;
            apply.MinWidth = 72;
            buttons.Children.Add(cancel);
            buttons.Children.Add(apply);
            panel.Children.Add(buttons);
            flyout.Content = panel;
            hue.PropertyChanged += Moved;
            saturation.PropertyChanged += Moved;
            brightness.PropertyChanged += Moved;
            alpha.PropertyChanged += Moved;
            hex.PropertyChanged += (_, e) =>
            {
                if (!updating && e.Property == TextBox.TextProperty)
                    hexDirty = true;
            };
            hex.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    ReadHex();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    canceled = true;
                    flyout.Hide();
                    e.Handled = true;
                }
            };
            hex.LostFocus += delegate
            {
                ReadHex();
            };
            flyout.Closed += delegate
            {
                Finish();
            };
            panel.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && !e.Handled)
                {
                    canceled = true;
                    flyout.Hide();
                    e.Handled = true;
                }
            };
        }

        sealed class SaturationValuePlane : Control
        {
            readonly ColorFlyout owner;
            IPointer pointer;
            static readonly IBrush white = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Colors.White, 0),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
                },
            };
            static readonly IBrush black = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                    new GradientStop(Colors.Black, 1),
                },
            };

            internal SaturationValuePlane(ColorFlyout owner)
            {
                this.owner = owner;
                Focusable = true;
                Cursor = new Cursor(StandardCursorType.Cross);
                ClipToBounds = true;
            }

            public override void Render(DrawingContext context)
            {
                base.Render(context);
                Rect area = new Rect(Bounds.Size);
                if (area.Width <= 0 || area.Height <= 0)
                    return;
                context.FillRectangle(new SolidColorBrush(FromHsv(owner.h, 1, 1)), area);
                context.FillRectangle(white, area);
                context.FillRectangle(black, area);
                context.DrawRectangle(null, new Pen(Skin.Muted, 1), area.Deflate(.5), 3, 3);
                Point marker = new Point(
                    Math.Clamp(owner.s * area.Width, 5, Math.Max(5, area.Width - 5)),
                    Math.Clamp((1 - owner.v) * area.Height, 5, Math.Max(5, area.Height - 5))
                );
                context.DrawEllipse(null, new Pen(Brushes.Black, 3), marker, 4, 4);
                context.DrawEllipse(null, new Pen(Brushes.White, 1.5), marker, 4, 4);
            }

            void Pick(Point point)
            {
                if (!Double.IsFinite(point.X) || !Double.IsFinite(point.Y) || Bounds.Width <= 0 || Bounds.Height <= 0)
                    return;
                owner.PickSv(Math.Clamp(point.X / Bounds.Width, 0, 1), 1 - Math.Clamp(point.Y / Bounds.Height, 0, 1));
            }

            protected override void OnPointerPressed(PointerPressedEventArgs e)
            {
                base.OnPointerPressed(e);
                if (!owner.open || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    return;
                if (pointer != null)
                    return;
                Focus();
                pointer = e.Pointer;
                pointer.Capture(this);
                Pick(e.GetPosition(this));
                e.Handled = true;
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                if (pointer != e.Pointer || !owner.open)
                    return;
                Pick(e.GetPosition(this));
                e.Handled = true;
            }

            protected override void OnPointerReleased(PointerReleasedEventArgs e)
            {
                base.OnPointerReleased(e);
                if (pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
                    return;
                Pick(e.GetPosition(this));
                EndDrag();
                e.Handled = true;
            }

            protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
            {
                base.OnPointerCaptureLost(e);
                if (pointer == e.Pointer)
                    pointer = null;
            }

            protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
            {
                EndDrag();
                base.OnDetachedFromVisualTree(e);
            }

            internal void EndDrag()
            {
                IPointer captured = pointer;
                pointer = null;
                if (captured?.Captured == this)
                    captured.Capture(null);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (!owner.open)
                    return;
                double step = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? .1 : .01;
                double saturationValue = owner.s,
                    value = owner.v;
                switch (e.Key)
                {
                    case Key.Left:
                        saturationValue -= step;
                        break;
                    case Key.Right:
                        saturationValue += step;
                        break;
                    case Key.Up:
                        value += step;
                        break;
                    case Key.Down:
                        value -= step;
                        break;
                    case Key.Home:
                        saturationValue = 0;
                        break;
                    case Key.End:
                        saturationValue = 1;
                        break;
                    default:
                        return;
                }
                owner.PickSv(Math.Clamp(saturationValue, 0, 1), Math.Clamp(value, 0, 1));
                e.Handled = true;
            }
        }

        void PickSv(double saturationValue, double value)
        {
            if (!open || updating)
                return;
            isNone = false;
            exact = null;
            s = saturationValue;
            v = value;
            Publish();
            Refresh(true);
        }

        static IBrush Checker()
        {
            DrawingGroup group = new DrawingGroup();
            group.Children.Add(
                new GeometryDrawing { Brush = Brushes.White, Geometry = new RectangleGeometry(new Rect(0, 0, 12, 12)) }
            );
            group.Children.Add(
                new GeometryDrawing
                {
                    Brush = Skin.Brush("#C6CBCD"),
                    Geometry = new GeometryGroup
                    {
                        Children = new GeometryCollection
                        {
                            new RectangleGeometry(new Rect(0, 0, 6, 6)),
                            new RectangleGeometry(new Rect(6, 6, 6, 6)),
                        },
                    },
                }
            );
            return new DrawingBrush
            {
                Drawing = group,
                TileMode = TileMode.Tile,
                DestinationRect = new RelativeRect(0, 0, 12, 12, RelativeUnit.Absolute),
                Stretch = Stretch.None,
            };
        }

        static Control Row(string name, Slider slider, TextBlock value)
        {
            Grid row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("46,*,36"),
                Height = RowHeight,
                ColumnSpacing = 4,
            };
            TextBlock title = Skin.TextBlock(name, 11, Skin.Muted);
            row.Children.Add(title);
            Grid.SetColumn(slider, 1);
            row.Children.Add(slider);
            value.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            return row;
        }

        Control Palette()
        {
            List<Color> colors = new List<Color>();
            foreach (int g in new[] { 255, 224, 192, 160, 128, 96, 48, 0 })
                colors.Add(Color.FromRgb((byte)g, (byte)g, (byte)g));
            foreach (double hh in new double[] { 0, 28, 52, 130, 176, 212, 268, 322 })
                colors.Add(FromHsv(hh, .85, 1));
            foreach (double hh in new double[] { 0, 28, 52, 130, 176, 212, 268, 322 })
                colors.Add(FromHsv(hh, .38, 1));
            foreach (double hh in new double[] { 0, 28, 52, 130, 176, 212, 268, 322 })
                colors.Add(FromHsv(hh, .9, .62));
            foreach (
                string hexValue in new[]
                {
                    "#F699B7",
                    "#8EE2CE",
                    "#81A5E5",
                    "#F1CD75",
                    "#C5B5EE",
                    "#24282B",
                    "#303437",
                    "#EEF0F1",
                }
            )
                colors.Add(Color.Parse(hexValue));
            UniformGrid grid = new UniformGrid
            {
                Columns = 9,
                Width = 9 * (Cell + Gap),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Skin.Id(grid, "color-swatches");
            // 첫 칸은 체커보드 "없음(투명)" 견본이다. 투명 색 선택은 기존 없음 버튼과 같은 isNone 계약을 쓴다.
            none = new Button
            {
                Background = Checker(),
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0),
                Width = Cell,
                Height = Cell,
                Padding = new Thickness(0),
                BorderBrush = Skin.Brush("#6A7175"),
                BorderThickness = new Thickness(1),
                MinWidth = 0,
                MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = true,
                ClipToBounds = true,
            };
            Skin.Label(none, "없음(투명)");
            Skin.Id(none, "color-none");
            none.Click += delegate
            {
                isNone = true;
                a = 0;
                Publish();
                Refresh(true);
            };
            grid.Children.Add(none);
            foreach (Color color in colors)
            {
                Color pick = color;
                string name = "색상 #" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");
                // 버튼이라 Tab 이동과 Enter·Space 선택이 되고 접근성 이름도 같이 노출된다.
                Button swatch = new Button
                {
                    Background = new SolidColorBrush(color),
                    CornerRadius = new CornerRadius(5),
                    Margin = new Thickness(0),
                    Width = Cell,
                    Height = Cell,
                    Padding = new Thickness(0),
                    BorderBrush = Skin.Brush("#6A7175"),
                    BorderThickness = new Thickness(1),
                    MinWidth = 0,
                    MinHeight = 0,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Focusable = true,
                };
                Skin.Label(swatch, name);
                Skin.Id(
                    swatch,
                    "color-swatch-" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2")
                );
                swatch.Click += delegate
                {
                    double opacity = isNone ? 1 : a;
                    isNone = false;
                    SetRgb(pick, opacity);
                    Publish();
                    Refresh(true);
                };
                grid.Children.Add(swatch);
            }
            return grid;
        }

        public void Open(
            Control anchor,
            Color start,
            bool allowNone,
            bool startNone,
            bool alphaEnabled,
            string message,
            Action<Color?> liveChange,
            Action<bool> closedChange
        )
        {
            if (open)
                return;
            live = liveChange;
            closed = closedChange;
            original = start;
            originalNone = startNone && allowNone;
            isNone = originalNone;
            canceled = false;
            alphaOn = alphaEnabled;
            none.IsVisible = allowNone;
            scroll.MaxHeight = Math.Max(120, (TopLevel.GetTopLevel(anchor)?.ClientSize.Height ?? 600) - 96);
            alpha.IsEnabled = alphaEnabled;
            note.Text = message ?? "";
            note.IsVisible = !String.IsNullOrEmpty(message);
            SetRgb(
                start,
                isNone ? 0
                    : alphaEnabled ? start.A / 255.0
                    : 1
            );
            originalHue = h;
            oldColor.Background = originalNone
                ? Brushes.Transparent
                : new SolidColorBrush(Color.FromArgb(alphaEnabled ? start.A : (byte)255, start.R, start.G, start.B));
            Refresh(true);
            open = true;
            flyout.ShowAt(anchor);
        }

        public void Close(bool cancel)
        {
            if (!open)
                return;
            canceled = cancel;
            flyout.Hide();
            if (open)
                Finish();
        }

        void Finish()
        {
            if (!open)
                return;
            open = false;
            plane.EndDrag();
            if (canceled)
                h = originalHue;
            Action<bool> callback = closed;
            live = null;
            closed = null;
            callback?.Invoke(!canceled);
        }

        void Moved(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (updating || e.Property != RangeBase.ValueProperty)
                return;
            isNone = false;
            if (!ReferenceEquals(sender, alpha))
                exact = null;
            h = hue.Value;
            s = saturation.Value / 100;
            v = brightness.Value / 100;
            a = alphaOn ? alpha.Value / 100 : 1;
            Publish();
            Refresh(false);
        }

        void ReadHex()
        {
            // Enter 확정 뒤 Slider/AX로 바뀐 색을 이전 입력 문자열의 LostFocus가 덮어쓰지 않게 한다.
            if (!hexDirty)
            {
                Refresh(true);
                return;
            }
            string text = (hex.Text ?? "").Trim().TrimStart('#');
            if (text.Length != 6 && text.Length != 8)
            {
                Refresh(true);
                return;
            }
            if (
                !Int32.TryParse(text.Substring(0, 6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)
            )
            {
                Refresh(true);
                return;
            }
            double alphaValue = a;
            if (text.Length == 8)
            {
                if (
                    !alphaOn
                    || !Int32.TryParse(
                        text.Substring(6, 2),
                        NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture,
                        out int aa
                    )
                )
                {
                    Refresh(true);
                    return;
                }
                alphaValue = aa / 255.0;
            }
            Color picked = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            if (
                !isNone
                && ToColor().Equals(Color.FromArgb(ToColor().A, picked.R, picked.G, picked.B))
                && Math.Abs(alphaValue - a) < .002
            )
            {
                Refresh(true);
                return;
            }
            isNone = false;
            SetRgb(picked, alphaValue);
            Publish();
            Refresh(true);
        }

        void SetRgb(Color color, double alphaValue)
        {
            exact = color;
            ToHsv(color, out double pickedHue, out s, out v);
            if (s > 1e-9 && v > 1e-9)
                h = pickedHue;
            a = Math.Clamp(alphaValue, 0, 1);
        }

        Color ToColor()
        {
            Color c = exact.HasValue ? exact.Value : FromHsv(h, s, v);
            return Color.FromArgb((byte)Math.Round(a * 255), c.R, c.G, c.B);
        }

        void Publish()
        {
            live?.Invoke(isNone ? (Color?)null : ToColor());
        }

        void Refresh(bool hexAlso)
        {
            updating = true;
            hue.Value = h;
            saturation.Value = s * 100;
            brightness.Value = v * 100;
            alpha.Value = a * 100;
            hueText.Text = ((int)Math.Round(h)).ToString(CultureInfo.InvariantCulture) + "°";
            saturationText.Text = ((int)Math.Round(s * 100)).ToString(CultureInfo.InvariantCulture) + "%";
            brightnessText.Text = ((int)Math.Round(v * 100)).ToString(CultureInfo.InvariantCulture) + "%";
            alphaText.Text = ((int)Math.Round(a * 100)).ToString(CultureInfo.InvariantCulture) + "%";
            Color c = ToColor();
            newColor.Background = isNone ? Brushes.Transparent : new SolidColorBrush(c);
            plane.InvalidateVisual();
            if (hexAlso || !hex.IsFocused)
            {
                hex.Text = isNone
                    ? "투명"
                    : "#"
                        + c.R.ToString("X2")
                        + c.G.ToString("X2")
                        + c.B.ToString("X2")
                        + (alphaOn && c.A != 255 ? c.A.ToString("X2") : "");
                hexDirty = false;
            }
            updating = false;
        }

        public static Color FromHsv(double hueValue, double saturationValue, double valueValue)
        {
            hueValue = ((hueValue % 360) + 360) % 360;
            double c = valueValue * saturationValue,
                x = c * (1 - Math.Abs((hueValue / 60) % 2 - 1)),
                m = valueValue - c,
                r = 0,
                g = 0,
                b = 0;
            if (hueValue < 60)
            {
                r = c;
                g = x;
            }
            else if (hueValue < 120)
            {
                r = x;
                g = c;
            }
            else if (hueValue < 180)
            {
                g = c;
                b = x;
            }
            else if (hueValue < 240)
            {
                g = x;
                b = c;
            }
            else if (hueValue < 300)
            {
                r = x;
                b = c;
            }
            else
            {
                r = c;
                b = x;
            }
            return Color.FromRgb(
                (byte)Math.Round((r + m) * 255),
                (byte)Math.Round((g + m) * 255),
                (byte)Math.Round((b + m) * 255)
            );
        }

        public static void ToHsv(Color color, out double hueValue, out double saturationValue, out double valueValue)
        {
            double r = color.R / 255.0,
                g = color.G / 255.0,
                b = color.B / 255.0,
                max = Math.Max(r, Math.Max(g, b)),
                min = Math.Min(r, Math.Min(g, b)),
                d = max - min;
            valueValue = max;
            saturationValue = max <= 0 ? 0 : d / max;
            if (d < 1e-9)
                hueValue = 0;
            else if (max == r)
                hueValue = 60 * (((g - b) / d + 6) % 6);
            else if (max == g)
                hueValue = 60 * ((b - r) / d + 2);
            else
                hueValue = 60 * ((r - g) / d + 4);
        }
    }
}
