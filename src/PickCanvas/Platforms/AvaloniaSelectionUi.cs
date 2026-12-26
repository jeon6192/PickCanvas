using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PickCanvas
{
    // 영역·창 선택용 Avalonia 창이다. 모니터마다 오버레이 하나를 만들어 DPI가 달라도 화면 좌표를 유지하므로
    // 한 번에 선택하는 영역은 한 모니터 안으로 제한한다(여러 모니터에 걸친 선택은 지원하지 않는다).
    // 두 OS 모두 ShowActivated=false로 표시만 하고 Esc는 Windows에서 GetAsyncKeyState 폴링으로 받아 기존 앱의 포커스를 유지한다.
    // macOS는 Avalonia 12.1.4(Avalonia.Native)에 비활성 패널 공개 옵션이 없어서(MacOSPlatformOptions에는 앱 단위 옵션만 있음)
    // MacCaptureBackend가 이 UI를 쓰지 않고 helper의 NSPanel(.nonactivatingPanel)로 선택한다. 이 클래스의 macOS 동작은 보장하지 않는다.
    // GUI 실행이 필요하므로 컴파일만 확인했고 동작은 실제 화면에서 따로 확인해야 한다.
    public sealed class AvaloniaSelectionUi : ICaptureSelectionUi
    {
        readonly List<Window> windows = new List<Window>();
        Action cancelCurrent;

        public void SelectRegion(ScreenRect virtualBounds, Action<ScreenRect?, Exception> completed)
        {
            Cancel();
            bool settled = false;
            DispatcherTimer escape = null;
            Action<ScreenRect?, Exception> settle = null;
            settle = delegate(ScreenRect? rect, Exception error)
            {
                if (settled)
                    return;
                settled = true;
                if (escape != null)
                    escape.Stop();
                cancelCurrent = null;
                CloseAll();
                completed(rect, error);
            };
            try
            {
                Window anchor = null;
                foreach (Window w in CreateOverlays(settle))
                {
                    windows.Add(w);
                    if (anchor == null)
                        anchor = w;
                }
                if (windows.Count == 0)
                    throw new InvalidOperationException("영역을 선택할 화면을 찾을 수 없습니다.");
                cancelCurrent = delegate
                {
                    settle(null, null);
                };
                foreach (Window w in windows.ToArray())
                    w.Show();
                if (OperatingSystem.IsWindows())
                {
                    escape = new DispatcherTimer(
                        TimeSpan.FromMilliseconds(30),
                        DispatcherPriority.Input,
                        delegate
                        {
                            if ((WindowsNative.GetAsyncKeyState(0x1B) & 0x8000) != 0)
                                settle(null, null);
                        }
                    );
                    escape.Start();
                }
            }
            catch (Exception e)
            {
                settle(null, e);
            }
        }

        IEnumerable<Window> CreateOverlays(Action<ScreenRect?, Exception> settle)
        {
            // 주 창의 Screens를 쓴다. 주 창이 없을 때만 보이지 않는 임시 창으로 화면 목록을 얻는다.
            IClassicDesktopStyleApplicationLifetime lifetime =
                Application.Current == null
                    ? null
                    : Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            Screens screens = lifetime == null || lifetime.MainWindow == null ? null : lifetime.MainWindow.Screens;
            List<Screen> all;
            if (screens != null)
                all = new List<Screen>(screens.All);
            else
            {
                Window probe = new Window
                {
                    Width = 1,
                    Height = 1,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Opacity = 0,
                    WindowDecorations = WindowDecorations.None,
                };
                probe.Show();
                all = new List<Screen>(probe.Screens.All);
                probe.Close();
            }
            foreach (Screen screen in all)
            {
                double scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
                PixelRect bounds = screen.Bounds;
                RegionSurface surface = new RegionSurface(scaling);
                Window overlay = new Window
                {
                    WindowDecorations = WindowDecorations.None,
                    CanResize = false,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true,
                    Cursor = new Cursor(StandardCursorType.None),
                    Content = surface,
                    Background = Brushes.Transparent,
                    TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
                    Position = bounds.Position,
                    Width = bounds.Width / scaling,
                    Height = bounds.Height / scaling,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                };
                // 오버레이 클라이언트 좌표 → 화면 물리 픽셀(Windows 캡처 단위와 같다).
                Window owner = overlay;
                surface.ToPhysical = owner.PointToScreen;
                surface.Completed = delegate(Point from, Point to)
                {
                    PixelPoint a = owner.PointToScreen(from),
                        b = owner.PointToScreen(to);
                    ScreenRect rect = ScreenRect.FromDrag(
                        new ScreenRect(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                        a.X,
                        a.Y,
                        b.X,
                        b.Y
                    );
                    if (rect.Width < 1 || rect.Height < 1)
                    {
                        settle(null, null);
                        return;
                    }
                    settle(rect, null);
                };
                surface.Cancelled = delegate
                {
                    settle(null, null);
                };
                overlay.KeyDown += delegate(object sender, KeyEventArgs e)
                {
                    if (e.Key == Key.Escape)
                        settle(null, null);
                };
                overlay.Closed += delegate
                {
                    settle(null, null);
                };
                yield return overlay;
            }
        }

        internal sealed class RegionSurface : Control
        {
            Point start,
                current;
            bool dragging,
                pointerVisible;
            readonly double scale;
            internal Func<Point, PixelPoint> ToPhysical;
            internal Action<Point, Point> Completed;
            internal Action Cancelled;
            internal bool IsDragging => dragging;
            internal Rect SelectionBounds => Selection();

            internal RegionSurface(double pixelScale = 1)
            {
                scale = pixelScale > 0 ? pixelScale : 1;
                Cursor = new Cursor(StandardCursorType.None);
                ClipToBounds = true;
            }

            Rect Selection()
            {
                return new Rect(
                    new Point(Math.Min(start.X, current.X), Math.Min(start.Y, current.Y)),
                    new Point(Math.Max(start.X, current.X), Math.Max(start.Y, current.Y))
                );
            }

            internal void BeginSelection(Point point)
            {
                start = current = point;
                dragging = true;
                pointerVisible = true;
                InvalidateVisual();
            }

            internal void UpdateSelection(Point point)
            {
                current = point;
                pointerVisible = true;
                InvalidateVisual();
            }

            internal void FinishSelection(Point point, Action releasePointer = null)
            {
                if (!dragging)
                    return;
                current = point;
                dragging = false;
                releasePointer?.Invoke();
                InvalidateVisual();
                Completed?.Invoke(start, current);
            }

            internal void CancelSelection()
            {
                if (!dragging)
                    return;
                dragging = false;
                pointerVisible = false;
                InvalidateVisual();
                Cancelled?.Invoke();
            }

            protected override void OnPointerPressed(PointerPressedEventArgs e)
            {
                base.OnPointerPressed(e);
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    return;
                BeginSelection(e.GetPosition(this));
                e.Pointer.Capture(this);
                e.Handled = true;
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                UpdateSelection(e.GetPosition(this));
            }

            protected override void OnPointerExited(PointerEventArgs e)
            {
                base.OnPointerExited(e);
                if (!dragging)
                {
                    pointerVisible = false;
                    InvalidateVisual();
                }
            }

            protected override void OnPointerReleased(PointerReleasedEventArgs e)
            {
                base.OnPointerReleased(e);
                if (!dragging)
                    return;
                FinishSelection(e.GetPosition(this), () => e.Pointer.Capture(null));
                e.Handled = true;
            }

            protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
            {
                base.OnPointerCaptureLost(e);
                CancelSelection();
            }

            public override void Render(DrawingContext context)
            {
                Rect bounds = new Rect(Bounds.Size),
                    r = Selection().Intersect(bounds);
                IBrush dim = new SolidColorBrush(Color.FromArgb(112, 10, 15, 18));
                if (dragging && r.Width > 0 && r.Height > 0)
                {
                    context.FillRectangle(dim, new Rect(0, 0, bounds.Width, r.Top));
                    context.FillRectangle(
                        dim,
                        new Rect(0, r.Bottom, bounds.Width, Math.Max(0, bounds.Height - r.Bottom))
                    );
                    context.FillRectangle(dim, new Rect(0, r.Top, r.Left, r.Height));
                    context.FillRectangle(dim, new Rect(r.Right, r.Top, Math.Max(0, bounds.Width - r.Right), r.Height));
                    context.DrawRectangle(
                        new SolidColorBrush(Color.FromArgb(9, 142, 226, 206)),
                        new Pen(Skin.Brush("#151D20"), 4),
                        r
                    );
                    context.DrawRectangle(null, new Pen(Skin.Brush("#8EE2CE"), 1.5), r);
                    double corner = Math.Min(14, Math.Min(r.Width, r.Height) / 2);
                    Pen bright = new Pen(Brushes.White, 2.5);
                    foreach (Point p in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                    {
                        double x = p.X == r.Left ? corner : -corner,
                            y = p.Y == r.Top ? corner : -corner;
                        context.DrawLine(bright, p, new Point(p.X + x, p.Y));
                        context.DrawLine(bright, p, new Point(p.X, p.Y + y));
                    }
                    PixelPoint a = ToPhysical != null
                            ? ToPhysical(start)
                            : new PixelPoint((int)Math.Round(start.X * scale), (int)Math.Round(start.Y * scale)),
                        b = ToPhysical != null
                            ? ToPhysical(current)
                            : new PixelPoint((int)Math.Round(current.X * scale), (int)Math.Round(current.Y * scale));
                    Badge(
                        context,
                        $"{Math.Abs(b.X - a.X)} × {Math.Abs(b.Y - a.Y)} px",
                        new Point(r.Left + 8, r.Bottom + 10),
                        bounds,
                        true
                    );
                }
                else
                    context.FillRectangle(dim, bounds);
                Badge(
                    context,
                    "영역을 드래그하십시오   ·   Esc 취소",
                    new Point(Math.Max(8, (bounds.Width - 285) / 2), 18),
                    bounds,
                    false,
                    dragging ? r : null
                );
                if (pointerVisible)
                    DrawCrosshair(context, current);
            }

            static void Badge(
                DrawingContext dc,
                string label,
                Point at,
                Rect bounds,
                bool strong,
                Rect? avoiding = null
            )
            {
                FormattedText text = new FormattedText(
                    label,
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(FontCatalog.Resolve(FontCatalog.DefaultName), FontStyle.Normal, FontWeight.SemiBold),
                    12,
                    strong ? Brushes.White : Skin.Brush("#D2DEDE")
                );
                double width = text.Width + 24,
                    height = text.Height + 16;
                double x = Math.Clamp(at.X, 4, Math.Max(4, bounds.Width - width - 4)),
                    y = at.Y + height > bounds.Height - 4 ? Math.Max(4, at.Y - height - 20) : at.Y;
                if (avoiding.HasValue && new Rect(x, y, width, height).Intersects(avoiding.Value))
                    return;
                dc.DrawRectangle(
                    Skin.Brush("#E8242D30"),
                    new Pen(Skin.Brush("#668EE2CE"), 1),
                    new Rect(x, y, width, height),
                    7,
                    7
                );
                dc.DrawText(text, new Point(x + 12, y + 8));
            }

            static void DrawCrosshair(DrawingContext dc, Point p)
            {
                Pen shadow = new Pen(Skin.Brush("#D90D1418"), 3),
                    mint = new Pen(Skin.Brush("#8EE2CE"), 1);
                foreach (
                    (double x1, double y1, double x2, double y2) in new[]
                    {
                        (-17d, 0d, -5d, 0d),
                        (5d, 0d, 17d, 0d),
                        (0d, -17d, 0d, -5d),
                        (0d, 5d, 0d, 17d),
                    }
                )
                {
                    Point a = new Point(p.X + x1, p.Y + y1),
                        b = new Point(p.X + x2, p.Y + y2);
                    dc.DrawLine(shadow, a, b);
                    dc.DrawLine(mint, a, b);
                }
                dc.DrawEllipse(Brushes.White, null, p, 1.5, 1.5);
            }
        }

        public void PickWindow(IReadOnlyList<CaptureWindowInfo> list, Action<long?> completed)
        {
            Cancel();
            bool settled = false;
            DispatcherTimer escape = null;
            Window picker = null;
            Action<long?> settle = delegate(long? handle)
            {
                if (settled)
                    return;
                settled = true;
                if (escape != null)
                    escape.Stop();
                cancelCurrent = null;
                CloseAll();
                completed(handle);
            };
            StackPanel choices = new StackPanel { Spacing = 5 };
            foreach (CaptureWindowInfo info in list)
            {
                long target = info.Handle;
                Button choice = new Button
                {
                    Content = new TextBlock { Text = info.Title, TextTrimming = TextTrimming.CharacterEllipsis },
                    Focusable = false,
                    IsTabStop = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(10, 8),
                };
                choice.Click += delegate
                {
                    settle(target);
                };
                choices.Children.Add(choice);
            }
            if (list.Count == 0)
                choices.Children.Add(new TextBlock { Text = "캡처할 수 있는 창이 없습니다." });
            Button cancel = new Button
            {
                Content = "취소",
                Focusable = false,
                IsTabStop = false,
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(12, 6),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            cancel.Click += delegate
            {
                settle(null);
            };
            DockPanel root = new DockPanel { Margin = new Thickness(16) };
            TextBlock title = new TextBlock
            {
                Text = "캡처할 창을 선택하십시오.",
                FontSize = 16,
                Margin = new Thickness(0, 0, 0, 12),
            };
            DockPanel.SetDock(title, Dock.Top);
            DockPanel.SetDock(cancel, Dock.Bottom);
            root.Children.Add(title);
            root.Children.Add(cancel);
            root.Children.Add(new ScrollViewer { Content = choices, Focusable = false });
            picker = new Window
            {
                Title = "캡처할 창 선택",
                Width = 480,
                Height = 460,
                CanResize = false,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = root,
            };
            picker.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                    settle(null);
            };
            picker.Closed += delegate
            {
                settle(null);
            };
            windows.Add(picker);
            cancelCurrent = delegate
            {
                settle(null);
            };
            picker.Show();
            if (OperatingSystem.IsWindows())
            {
                escape = new DispatcherTimer(
                    TimeSpan.FromMilliseconds(30),
                    DispatcherPriority.Input,
                    delegate
                    {
                        if ((WindowsNative.GetAsyncKeyState(0x1B) & 0x8000) != 0)
                            settle(null);
                    }
                );
                escape.Start();
            }
        }

        void CloseAll()
        {
            foreach (Window w in windows.ToArray())
            {
                try
                {
                    w.Close();
                }
                catch (InvalidOperationException) { }
            }
            windows.Clear();
        }

        public void Cancel()
        {
            Action cancel = cancelCurrent;
            if (cancel != null)
                cancel();
        }
    }
}
