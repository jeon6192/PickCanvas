using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace PickCanvas
{
    // 고정 UI 문구는 글꼴 외곽선을 WPF 벡터로 그려 거친 glyph 래스터 영향을 줄인다.
    // 문서 렌더나 IME 입력기는 이 클래스를 쓰지 않는다.
    public sealed class SmoothTextBlock : Control
    {
        const FrameworkPropertyMetadataOptions Layout =
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender;
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            "Text",
            typeof(string),
            typeof(SmoothTextBlock),
            new FrameworkPropertyMetadata("", Layout)
        );
        public static readonly DependencyProperty TextWrappingProperty = DependencyProperty.Register(
            "TextWrapping",
            typeof(TextWrapping),
            typeof(SmoothTextBlock),
            new FrameworkPropertyMetadata(TextWrapping.NoWrap, Layout)
        );
        public static readonly DependencyProperty TextTrimmingProperty = DependencyProperty.Register(
            "TextTrimming",
            typeof(TextTrimming),
            typeof(SmoothTextBlock),
            new FrameworkPropertyMetadata(TextTrimming.None, Layout)
        );
        public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(
            "TextAlignment",
            typeof(TextAlignment),
            typeof(SmoothTextBlock),
            new FrameworkPropertyMetadata(TextAlignment.Left, Layout)
        );
        public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
            "LineHeight",
            typeof(double),
            typeof(SmoothTextBlock),
            new FrameworkPropertyMetadata(double.NaN, Layout)
        );
        public string Text
        {
            get { return (string)GetValue(TextProperty); }
            set { SetValue(TextProperty, value); }
        }
        public TextWrapping TextWrapping
        {
            get { return (TextWrapping)GetValue(TextWrappingProperty); }
            set { SetValue(TextWrappingProperty, value); }
        }
        public TextTrimming TextTrimming
        {
            get { return (TextTrimming)GetValue(TextTrimmingProperty); }
            set { SetValue(TextTrimmingProperty, value); }
        }
        public TextAlignment TextAlignment
        {
            get { return (TextAlignment)GetValue(TextAlignmentProperty); }
            set { SetValue(TextAlignmentProperty, value); }
        }
        public double LineHeight
        {
            get { return (double)GetValue(LineHeightProperty); }
            set { SetValue(LineHeightProperty, value); }
        }

        public SmoothTextBlock()
        {
            Focusable = false;
            IsTabStop = false;
        }

        FormattedText Format(double width)
        {
            FormattedText formatted = new FormattedText(
                Text ?? "",
                CultureInfo.CurrentUICulture,
                FlowDirection,
                new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
                FontSize,
                Foreground ?? Brushes.Transparent,
                VisualTreeHelper.GetDpi(this).PixelsPerDip
            );
            if (!double.IsNaN(LineHeight) && LineHeight > 0)
                formatted.LineHeight = LineHeight;
            if (!double.IsInfinity(width) && (TextWrapping != TextWrapping.NoWrap || TextTrimming != TextTrimming.None))
                formatted.MaxTextWidth = Math.Max(.01, width);
            if (TextWrapping == TextWrapping.NoWrap && TextTrimming != TextTrimming.None)
                formatted.MaxLineCount = 1;
            formatted.TextAlignment = TextAlignment;
            formatted.Trimming = TextTrimming;
            return formatted;
        }

        protected override Size MeasureOverride(Size available)
        {
            FormattedText formatted = Format(Math.Max(.01, available.Width - Padding.Left - Padding.Right));
            return new Size(
                Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + Padding.Left + Padding.Right,
                Math.Ceiling(formatted.Height) + Padding.Top + Padding.Bottom
            );
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (string.IsNullOrEmpty(Text) || Foreground == null || ActualWidth <= 0 || ActualHeight <= 0)
                return;
            double width = Math.Max(.01, ActualWidth - Padding.Left - Padding.Right);
            FormattedText formatted = Format(width);
            Geometry outline = formatted.BuildGeometry(new Point(Padding.Left, Padding.Top));
            drawing.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
            drawing.DrawGeometry(Foreground, null, outline);
            drawing.Pop();
        }

        protected override AutomationPeer OnCreateAutomationPeer()
        {
            return new TextPeer(this);
        }

        sealed class TextPeer : FrameworkElementAutomationPeer
        {
            public TextPeer(SmoothTextBlock owner)
                : base(owner) { }

            protected override string GetClassNameCore()
            {
                return "PickCanvasText";
            }

            protected override AutomationControlType GetAutomationControlTypeCore()
            {
                return AutomationControlType.Text;
            }

            protected override string GetNameCore()
            {
                string name = base.GetNameCore();
                return string.IsNullOrEmpty(name) ? ((SmoothTextBlock)Owner).Text : name;
            }
        }
    }
}
