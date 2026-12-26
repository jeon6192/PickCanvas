using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace PickCanvas
{
    public sealed class CanvasView : Control
    {
        public EditorWindow Owner;
        double zoom = 1;
        string tool = "move";
        Point? cursorPosition;
        readonly Dictionary<string, Cursor> cursors = new Dictionary<string, Cursor>();
        public double Zoom
        {
            get => zoom;
            set
            {
                zoom = value;
                RefreshCursor();
            }
        }
        public string Tool
        {
            get => tool;
            set
            {
                tool = value;
                RefreshCursor();
            }
        }
        public Ink Ink = new Ink
        {
            R = 1,
            G = 1,
            B = 1,
        };
        public double StrokeWidth = 8;
        public Ink TextBackground;
        public PaintScope PaintScope = PaintScope.All;
        public Action<Element> CompleteElementCreation;
        Box canvasPreview;
        Element paintPreview;
        Point pointerRootStart;
        double pointerZoom;
        TopLevel canvasAnchorRoot;
        Point canvasAnchorOrigin;
        Vector canvasAnchorOffset;
        ITransform canvasOriginalTransform;
        internal Box PreviewCanvasBox
        {
            get { return canvasPreview?.Clone(); }
        }
        public EraserScope EraserScope = EraserScope.All;
        internal StandardCursorType CurrentCursorType { get; private set; } = StandardCursorType.Arrow;
        internal string CurrentCursorRole { get; private set; } = "move";
        internal bool CurrentCursorUsesBitmap { get; private set; }
        bool navigationPan;
        internal bool NavigationPan
        {
            get => navigationPan;
            set
            {
                navigationPan = value;
                RefreshCursor();
            }
        }
        public Document Document;
        Page before;
        Document gestureDocument;
        Point start,
            previous;
        string gesture;
        int handle = -1;
        Box initialBox;
        Box initialClip;
        Point[] initialEndpoints;
        Raster lifted;
        readonly List<Point> points = new List<Point>();
        Bitmap cache;
        Raster cachedRaster;
        long cacheBytes;
        internal string RenderFailure { get; private set; }
        IPointer capturedPointer;
        KeyModifiers modifiers;
        long gestureReservation;
        public bool HasGesture
        {
            get { return before != null; }
        }
        public const double Padding = 32;

        public CanvasView()
        {
            AutomationProperties.SetName(this, "캔버스 편집 영역");
            Focusable = true;
            ClipToBounds = false;
            SetCursor(StandardCursorType.Arrow, "move");
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
            PointerPressed += Down;
            PointerMoved += Move;
            PointerReleased += Up;
            PointerExited += delegate
            {
                if (!HasGesture && !navigationPan)
                {
                    cursorPosition = null;
                    SetCursor(StandardCursorType.Arrow, "outside");
                }
            };
            KeyDown += (_, e) =>
            {
                modifiers = e.KeyModifiers;
                RefreshCursor();
            };
            KeyUp += (_, e) =>
            {
                modifiers = e.KeyModifiers;
                RefreshCursor();
            };
            AttachedToVisualTree += delegate
            {
                RefreshCursor();
            };
            PointerCaptureLost += delegate
            {
                if (before != null)
                    Cancel();
            };
            LayoutUpdated += delegate
            {
                UpdateCanvasAnchor();
            };
            DetachedFromVisualTree += delegate
            {
                Cancel();
                ClearCache();
                foreach (Cursor cursor in cursors.Values)
                    cursor.Dispose();
                cursors.Clear();
                Cursor = null;
            };
        }

        protected override AutomationPeer OnCreateAutomationPeer()
        {
            return new CanvasPeer(this);
        }

        sealed class CanvasPeer : ControlAutomationPeer
        {
            internal CanvasPeer(CanvasView view)
                : base(view) { }

            protected override string GetClassNameCore()
            {
                return "PickCanvasCanvas";
            }

            protected override AutomationControlType GetAutomationControlTypeCore()
            {
                return AutomationControlType.Custom;
            }
        }

        internal void ClearCache()
        {
            cache?.Dispose();
            cache = null;
            cachedRaster = null;
            if (cacheBytes != 0)
            {
                Document.ReleaseTransient(cacheBytes);
                cacheBytes = 0;
            }
        }

        public void Refresh(bool pixels)
        {
            if (before != null && !Object.ReferenceEquals(Document, gestureDocument))
                Cancel();
            if (pixels)
                ClearCache();
            if (Document != null)
            {
                Width = (canvasPreview?.W ?? Document.Page.W) * Zoom + Padding * 2;
                Height = (canvasPreview?.H ?? Document.Page.H) * Zoom + Padding * 2;
            }
            RefreshCursor();
            InvalidateVisual();
        }

        void BeginCanvasAnchor()
        {
            TopLevel root = TopLevel.GetTopLevel(this);
            if (root == null)
                return;
            Point? origin = this.TranslatePoint(new Point(0, 0), root);
            if (!origin.HasValue)
                return;
            canvasAnchorRoot = root;
            canvasAnchorOrigin = origin.Value;
            canvasAnchorOffset = default(Vector);
            canvasOriginalTransform = RenderTransform;
        }

        void UpdateCanvasAnchor()
        {
            if (canvasAnchorRoot == null || canvasPreview == null || gesture != "canvas")
                return;
            Point? origin = this.TranslatePoint(new Point(0, 0), canvasAnchorRoot);
            if (!origin.HasValue)
                return;
            Vector correction =
                canvasAnchorOrigin + new Vector(canvasPreview.X * Zoom, canvasPreview.Y * Zoom) - origin.Value;
            if (Math.Abs(correction.X) < .001 && Math.Abs(correction.Y) < .001)
                return;
            canvasAnchorOffset += correction;
            RenderTransform = new MatrixTransform(
                (canvasOriginalTransform?.Value ?? Matrix.Identity)
                    * Matrix.CreateTranslation(canvasAnchorOffset.X, canvasAnchorOffset.Y)
            );
        }

        void EndCanvasAnchor()
        {
            if (canvasAnchorRoot == null)
                return;
            canvasAnchorRoot = null;
            RenderTransform = canvasOriginalTransform;
            canvasOriginalTransform = null;
            canvasAnchorOffset = default(Vector);
        }

        public override void Render(DrawingContext dc)
        {
            base.Render(dc);
            dc.DrawRectangle(Skin.Stage, null, new Rect(Bounds.Size));
            if (Document == null)
                return;
            try
            {
                Page page = Document.Page;
                if (!ReferenceEquals(cachedRaster, page.Base))
                    ClearCache();
                long elementBitmapBytes = page
                    .Elements.Where(x => x.Raster != null)
                    .Select(x => x.Raster.Data.LongLength)
                    .DefaultIfEmpty(0)
                    .Max();
                Document.ReserveWorkspace((cache == null ? page.Base.Data.LongLength : 0) + elementBitmapBytes);
                Guid? editingText = Owner?.EditingTextElementId;
                using (dc.PushTransform(Matrix.CreateTranslation(Padding, Padding)))
                using (dc.PushTransform(Matrix.CreateScale(Zoom, Zoom)))
                {
                    using (dc.PushClip(new Rect(0, 0, canvasPreview?.W ?? page.W, canvasPreview?.H ?? page.H)))
                    using (
                        dc.PushTransform(Matrix.CreateTranslation(-(canvasPreview?.X ?? 0), -(canvasPreview?.Y ?? 0)))
                    )
                    {
                        if (cache == null)
                        {
                            Bitmap created = page.Base.ToBitmapSource();
                            try
                            {
                                Document.AcquireTransient(page.Base.Data.LongLength);
                            }
                            catch
                            {
                                created.Dispose();
                                throw;
                            }
                            cache = created;
                            cachedRaster = page.Base;
                            cacheBytes = page.Base.Data.LongLength;
                        }
                        if (canvasPreview != null)
                        {
                            Geometry expanded = new CombinedGeometry(
                                GeometryCombineMode.Exclude,
                                new RectangleGeometry(canvasPreview.Rect),
                                new RectangleGeometry(new Rect(0, 0, page.W, page.H))
                            );
                            dc.DrawGeometry(Brushes.White, null, expanded);
                        }
                        dc.DrawImage(cache, new Rect(0, 0, page.Base.W, page.Base.H));
                        if (paintPreview != null && PaintScope == PaintScope.Base)
                            paintPreview.Draw(dc);
                        foreach (Element el in page.Elements)
                            if (el.Kind != "text" || el.Id != editingText)
                            {
                                if (
                                    paintPreview != null
                                    && PaintScope == PaintScope.SelectedElement
                                    && el.Id == paintPreview.Id
                                )
                                    paintPreview.Draw(dc);
                                else
                                    el.Draw(dc);
                            }
                        if (paintPreview != null && PaintScope == PaintScope.All)
                            paintPreview.Draw(dc);
                    }
                    // 어두운 선 위에 민트 점선을 겹쳐 흰 바탕과 어두운 바탕 모두에서 보이게 한다.
                    Pen halo = new Pen(new SolidColorBrush(Color.FromArgb(190, 36, 40, 43)), 1 / Zoom),
                        outline = new Pen(new SolidColorBrush(Color.FromRgb(132, 226, 207)), 1 / Zoom, DashStyle.Dash);
                    void Outline(Rect area)
                    {
                        dc.DrawRectangle(null, halo, area);
                        dc.DrawRectangle(null, outline, area);
                    }
                    // 평소에는 회색으로 두어 선택 표시와 구분하고, 가장자리를 가리키거나 크기를 바꿀 때만 로즈로 강조한다.
                    IBrush edge = CanvasEdgeActive ? new SolidColorBrush(Color.FromRgb(233, 150, 184)) : Skin.Muted;
                    Box frame = new Box(0, 0, canvasPreview?.W ?? page.W, canvasPreview?.H ?? page.H);
                    dc.DrawRectangle(null, new Pen(CanvasEdgeActive ? edge : Skin.Edge, 1 / Zoom), RectFor(frame));
                    foreach (Point p in Handles(frame))
                        DrawHandle(dc, p, edge, CanvasEdgeActive ? 8 : 6);
                    Element selected = editingText.HasValue
                        ? null
                        : page.Elements.FirstOrDefault(e => page.Selected == e.Id);
                    if (selected != null && canvasPreview == null)
                    {
                        if (selected.IsLine)
                        {
                            Point[] ends = selected.LineEndpoints();
                            dc.DrawLine(halo, ends[0], ends[1]);
                            dc.DrawLine(outline, ends[0], ends[1]);
                            foreach (Point end in ends)
                                DrawHandle(dc, end, Brushes.White);
                        }
                        else
                        {
                            Outline(
                                selected.Clip == null
                                    ? RectFor(selected.Box)
                                    : selected.Box.Rect.Intersect(selected.Clip.Rect)
                            );
                            DrawHandles(dc, selected.Box, Brushes.White);
                        }
                    }
                    if (page.Selection != null && canvasPreview == null)
                        Outline(RectFor(page.Selection));
                }
                if (RenderFailure != null)
                {
                    RenderFailure = null;
                    Owner?.ReportRenderRecovery();
                }
            }
            catch (InvalidDataException error) when (ImageLimits.IsWorkspaceLimit(error))
            {
                ClearCache();
                dc.DrawRectangle(Skin.Stage, null, new Rect(Bounds.Size));
                if (RenderFailure != error.Message)
                {
                    RenderFailure = error.Message;
                    Owner?.ReportRenderFailure(error.Message);
                }
                if (before != null)
                    Cancel();
                SetToolCursor();
                ScrollViewer viewport = this.FindAncestorOfType<ScrollViewer>();
                Point? at = viewport?.TranslatePoint(new Point(24, 24), this);
                var text = new FormattedText(
                    "메모리 여유가 부족하여 표시를 중지했습니다.\n문서는 유지됩니다. 다른 탭을 저장 후 닫아 주십시오.",
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(FontCatalog.Resolve(FontCatalog.DefaultTextName)),
                    13,
                    Skin.Text
                );
                dc.DrawText(text, at ?? new Point(24, 24));
            }
        }

        static Rect RectFor(Box b)
        {
            return new Rect(b.X, b.Y, b.W, b.H);
        }

        Point[] Handles(Box b)
        {
            double x = b.X,
                y = b.Y,
                w = b.W,
                h = b.H;
            return new[]
            {
                new Point(x, y),
                new Point(x + w / 2, y),
                new Point(x + w, y),
                new Point(x, y + h / 2),
                new Point(x + w, y + h / 2),
                new Point(x, y + h),
                new Point(x + w / 2, y + h),
                new Point(x + w, y + h),
            };
        }

        void DrawHandles(DrawingContext dc, Box b, IBrush brush)
        {
            foreach (Point p in Handles(b))
                DrawHandle(dc, p, brush);
        }

        void DrawHandle(DrawingContext dc, Point p, IBrush brush, double size = 8)
        {
            dc.DrawRectangle(
                brush,
                new Pen(Brushes.Black, 1 / Zoom),
                new Rect(p.X - size / 2 / Zoom, p.Y - size / 2 / Zoom, size / Zoom, size / Zoom)
            );
        }

        int HitHandle(Box b, Point p)
        {
            Point[] hs = Handles(b);
            for (int i = 0; i < hs.Length; i++)
                if (Math.Abs(p.X - hs[i].X) < 7 / Zoom && Math.Abs(p.Y - hs[i].Y) < 7 / Zoom)
                    return i;
            return -1;
        }

        public Point ImagePoint(PointerEventArgs e)
        {
            if (gesture == "canvas" && capturedPointer != null)
                return AnchoredPoint(start, pointerRootStart, e.GetPosition(TopLevel.GetTopLevel(this)), pointerZoom);
            return ImagePoint(e.GetPosition(this));
        }

        public Point ImagePoint(Point position)
        {
            if (Tool == "eyedropper")
                return new Point(Math.Floor((position.X - Padding) / Zoom), Math.Floor((position.Y - Padding) / Zoom));
            return new Point(Math.Round((position.X - Padding) / Zoom), Math.Round((position.Y - Padding) / Zoom));
        }

        internal static Point AnchoredPoint(Point imageStart, Point rootStart, Point current, double zoom)
        {
            return new Point(
                imageStart.X + Math.Round((current.X - rootStart.X) / zoom),
                imageStart.Y + Math.Round((current.Y - rootStart.Y) / zoom)
            );
        }

        void Down(object sender, PointerPressedEventArgs e)
        {
            if (Document == null || RenderFailure != null)
                return;
            Point p = ImagePoint(e);
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
            {
                Cancel();
                Element hit = Document.Page.Elements.LastOrDefault(x => x.HitTest(p, 4 / Zoom));
                if (hit != null)
                {
                    Document.Page.Selected = hit.Id;
                    Document.Page.Selection = null;
                    Owner.Changed();
                    Owner.ElementMenu(this);
                    e.Handled = true;
                }
                return;
            }
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
                return;
            Focus();
            // 확정한 글자는 이동 도구에서 두 번 눌러 바로 고친다.
            if (
                Tool == "move"
                && e.ClickCount == 2
                && !Document.EditingLocked
                && Owner.EditingTextElementId == null
                && Document.Page.Elements.LastOrDefault(x => x.HitTest(p, 4 / Zoom)) is { Kind: "text" } text
            )
            {
                Cancel();
                Owner.EditText(text, p);
                e.Handled = true;
                return;
            }
            pointerRootStart = e.GetPosition(TopLevel.GetTopLevel(this));
            pointerZoom = Zoom;
            BeginGesture(p, e.KeyModifiers);
            if (before != null)
            {
                capturedPointer = e.Pointer;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
        }

        void BeginGesture(Point pnt, KeyModifiers keys)
        {
            if (RenderFailure != null)
                return;
            bool wasEditing = Owner.EditingTextElementId.HasValue;
            Cancel();
            if (Document == null || Document.EditingLocked || !Owner.CommitText())
                return;
            if (Tool == "eyedropper")
            {
                if (pnt.X >= 0 && pnt.Y >= 0 && pnt.X < Document.Page.W && pnt.Y < Document.Page.H)
                    Owner.Safe(() => Owner.AcceptSampledInk(SampleInk((int)pnt.X, (int)pnt.Y)));
                UpdateCursor(pnt);
                return;
            }
            modifiers = keys;
            start = previous = pnt;
            Page p = Document.Page;
            try
            {
                gestureReservation = Owner.HoldBytes(p.MemoryBytes);
                before = p.Clone();
            }
            catch (Exception ex)
            {
                if (gestureReservation != 0)
                {
                    Owner.ReleaseBytes(gestureReservation);
                    gestureReservation = 0;
                }
                Owner.ShowError(ex);
                return;
            }
            gestureDocument = Document;
            initialBox = new Box(0, 0, p.Base.W, p.Base.H);
            Element selected = wasEditing ? null : p.Elements.FirstOrDefault(x => p.Selected == x.Id);
            string transform = TransformAt(start, keys, selected, out handle);
            if (transform == "canvas")
            {
                gesture = transform;
                BeginCanvasAnchor();
            }
            else if (transform == "endpoint" || transform == "resize")
            {
                p.Selection = null;
                gesture = transform;
                initialBox = selected.Box.Clone();
                initialClip = selected.Clip == null ? null : selected.Clip.Clone();
                initialEndpoints = selected.LineEndpoints();
            }
            else if (transform == "element")
            {
                p.Selection = null;
                gesture = transform;
                initialBox = selected.Box.Clone();
            }
            else if (start.X < 0 || start.Y < 0 || start.X > p.Base.W || start.Y > p.Base.H)
            {
                Cancel();
                return;
            }
            else if (Tool == "move")
            {
                Element hit = p.Elements.LastOrDefault(x => x.HitTest(start, 4 / Zoom));
                if (hit != null)
                {
                    p.Selected = hit.Id;
                    p.Selection = null;
                    initialBox = hit.Box.Clone();
                    gesture = "element";
                }
                else if (p.Selection != null && RectFor(p.Selection).Contains(start))
                {
                    initialBox = p.Selection.Clone();
                    try
                    {
                        gestureReservation += Owner.HoldBytes(ImageLimits.ByteCount(initialBox.W, initialBox.H));
                        lifted = p.Base.Crop(initialBox);
                    }
                    catch (Exception ex)
                    {
                        Cancel();
                        Owner.ShowError(ex);
                        return;
                    }
                    gesture = "pixels";
                }
                else
                {
                    p.Selected = null;
                    p.Selection = null;
                    gesture = "none";
                }
            }
            else if (Tool == "select")
            {
                p.Selected = null;
                if (p.Selection != null && p.Selection.Rect.Contains(start))
                {
                    initialBox = p.Selection.Clone();
                    try
                    {
                        gestureReservation += Owner.HoldBytes(ImageLimits.ByteCount(initialBox.W, initialBox.H));
                        lifted = p.Base.Crop(initialBox);
                    }
                    catch (Exception ex)
                    {
                        Cancel();
                        Owner.ShowError(ex);
                        return;
                    }
                    gesture = "pixels";
                }
                else
                {
                    p.Selection = null;
                    gesture = "selection";
                }
            }
            else if (Tool == "text")
            {
                Element hit = p.Elements.LastOrDefault(x => x.Kind == "text" && RectFor(x.Box).Contains(start));
                Cancel();
                Owner.EditText(hit, start);
                return;
            }
            else if (Tool == "brush" || Tool == "eraser" || Tool == "highlighter")
            {
                gesture = Tool;
                points.Clear();
                points.Add(start);
                try
                {
                    Paint(previous, start);
                }
                catch (Exception ex)
                {
                    Cancel();
                    Owner.ShowError(ex);
                    return;
                }
            }
            else
            {
                gesture = "shape";
                p.Selected = null;
                p.Selection = null;
            }
            UpdateCursor(start);
            Refresh(true);
            Owner.RefreshInfo();
        }

        // 새 글자색과 대비 안내를 정할 때 쓰는 바탕 밝기(0~1, 흰 바탕 기준). 글자 입력이 메모리 한도에 막히지 않도록
        // 그리지 않고 바탕과 이미지 요소의 픽셀만 직접 읽는다. 선·글자·부분 지우개는 넣지 않은 근사값이다.
        internal double Brightness(Rect area)
        {
            Page page = Document.Page;
            area = area.Intersect(new Rect(0, 0, page.W, page.H));
            if (area.Width < 1 || area.Height < 1)
                return 1;
            double sum = 0;
            const int columns = 16,
                rows = 8;
            for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                Point at = new Point(
                    area.X + (column + .5) * area.Width / columns,
                    area.Y + (row + .5) * area.Height / rows
                );
                double value = Over(page.Base, (int)at.X, (int)at.Y, 1);
                foreach (Element el in page.Elements)
                    if (
                        el.Kind == "image"
                        && el.Box.Rect.Contains(at)
                        && (el.Clip == null || el.Clip.Rect.Contains(at))
                    )
                        value = Over(
                            el.Raster,
                            (int)((at.X - el.Box.X) / el.Box.W * el.Raster.W),
                            (int)((at.Y - el.Box.Y) / el.Box.H * el.Raster.H),
                            value
                        );
                sum += value;
            }
            return sum / (columns * rows);
        }

        static double Over(Raster raster, int x, int y, double under)
        {
            int i = (Math.Clamp(y, 0, raster.H - 1) * raster.W + Math.Clamp(x, 0, raster.W - 1)) * 4;
            byte[] d = raster.Data;
            return (d[i] * .2126 + d[i + 1] * .7152 + d[i + 2] * .0722) / 255 + (1 - d[i + 3] / 255.0) * under;
        }

        // 큰 이미지도 일정한 비용으로 보도록 64×64개 점만 고른다.
        internal static double Luminance(Raster raster)
        {
            double sum = 0;
            const int side = 64;
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                sum += Over(raster, (int)((x + .5) * raster.W / side), (int)((y + .5) * raster.H / side), 1);
            return sum / (side * side);
        }

        Ink SampleInk(int x, int y)
        {
            Page page = Document.Page;
            Raster pixel = page.Base;
            int offset = (y * page.W + x) * 4;
            if (page.Elements.Count != 0)
            {
                long held = 0;
                Bitmap source = null;
                try
                {
                    long largest = page
                        .Elements.Where(e => e.Raster != null)
                        .Select(e => e.Raster.Data.LongLength)
                        .DefaultIfEmpty(0)
                        .Max();
                    bool useCache = cache != null && ReferenceEquals(cachedRaster, page.Base);
                    held = Owner.HoldBytes((useCache ? 0 : page.Base.Data.LongLength) + largest + 64);
                    if (!useCache)
                        source = page.Base.ToBitmapSource();
                    pixel = Raster.Draw(1, 1, dc =>
                    {
                        using (dc.PushTransform(Matrix.CreateTranslation(-x, -y)))
                        {
                            dc.DrawImage(useCache ? cache : source, new Rect(0, 0, page.W, page.H));
                            foreach (Element element in page.Elements)
                                element.Draw(dc);
                        }
                    });
                    offset = 0;
                }
                finally
                {
                    source?.Dispose();
                    if (held != 0)
                        Owner.ReleaseBytes(held);
                }
            }
            byte alpha = pixel.Data[offset + 3];
            return new Ink(
                alpha == 0 ? 0 : Math.Clamp(pixel.Data[offset] / (double)alpha, 0, 1),
                alpha == 0 ? 0 : Math.Clamp(pixel.Data[offset + 1] / (double)alpha, 0, 1),
                alpha == 0 ? 0 : Math.Clamp(pixel.Data[offset + 2] / (double)alpha, 0, 1)
            )
            {
                A = alpha / 255.0,
            };
        }

        Box DragBox(Point p)
        {
            return new Box(
                (int)Math.Min(start.X, p.X),
                (int)Math.Min(start.Y, p.Y),
                Math.Max(1, (int)Math.Abs(p.X - start.X)),
                Math.Max(1, (int)Math.Abs(p.Y - start.Y))
            );
        }

        Element NewShape(Point p)
        {
            Element el = new Element
            {
                Kind = Tool,
                Box = DragBox(p),
                Ink = Ink.Clone(),
                LineWidth = StrokeWidth,
            };
            if (el.IsLine)
                el.SetLineEndpoints(start, p);
            return el;
        }

        void Paint(Point a, Point b)
        {
            if (gesture == "eraser")
                gestureDocument.Page.Erase(a, b, StrokeWidth, EraserScope);
            else
                paintPreview = gestureDocument.Page.PaintPreview(
                    points,
                    Ink,
                    StrokeWidth,
                    gesture == "highlighter",
                    PaintScope
                );
        }

        void Move(object sender, PointerEventArgs e)
        {
            if (before == null)
            {
                modifiers = e.KeyModifiers;
                UpdateCursor(ImagePoint(e));
                return;
            }
            if (capturedPointer != e.Pointer)
                return;
            UpdateGesture(ImagePoint(e), e.KeyModifiers);
            e.Handled = true;
        }

        void UpdateGesture(Point p, KeyModifiers keys)
        {
            if (before == null)
                return;
            if (RenderFailure != null)
            {
                Cancel();
                return;
            }
            if (!Object.ReferenceEquals(Document, gestureDocument) || gestureDocument.EditingLocked)
            {
                Cancel();
                return;
            }
            modifiers = keys;
            Page page = gestureDocument.Page;
            int dx = (int)(p.X - start.X),
                dy = (int)(p.Y - start.Y);
            if (gesture == "canvas")
            {
                Box preview = ResizeBox(initialBox.Clone(), dx, dy, false);
                try
                {
                    ImageLimits.ByteCount(preview.W, preview.H);
                    ImageLimits.Reserve(Document.WorkspaceBytes + ImageLimits.ByteCount(preview.W, preview.H));
                    canvasPreview = preview;
                    Owner.PreviewSize(preview.W, preview.H);
                }
                catch (Exception ex)
                {
                    Cancel();
                    Owner.ShowError(ex);
                    return;
                }
            }
            if (gesture == "endpoint")
            {
                Element el = page.Elements.FirstOrDefault(x => page.Selected == x.Id);
                if (el != null)
                {
                    Element source = before.Elements.First(e => e.Id == el.Id);
                    el.Box = source.Box.Clone();
                    el.Reverse = source.Reverse;
                    el.Backwards = source.Backwards;
                    el.LineHorizontal = source.LineHorizontal;
                    el.LineVertical = source.LineVertical;
                    el.Erasures = source.Erasures.Select(m => m.Clone()).ToList();
                    el.Paints = source.Paints.Select(stroke => stroke.Clone()).ToList();
                    Point a = initialEndpoints[0],
                        b = initialEndpoints[1];
                    if (handle == 0)
                        a = p;
                    else
                        b = p;
                    if (a == initialEndpoints[0] && b == initialEndpoints[1])
                        el.Clip = initialClip == null ? null : initialClip.Clone();
                    else
                    {
                        el.SetLineEndpoints(a, b);
                        if (initialClip != null)
                        {
                            Box clip = ScaledClip(initialBox, initialClip, el.Box);
                            if ((initialEndpoints[1].X - initialEndpoints[0].X) * (b.X - a.X) < 0)
                                clip.X = el.Box.X + el.Box.W - (clip.X - el.Box.X + clip.W);
                            if ((initialEndpoints[1].Y - initialEndpoints[0].Y) * (b.Y - a.Y) < 0)
                                clip.Y = el.Box.Y + el.Box.H - (clip.Y - el.Box.Y + clip.H);
                            el.Clip = clip;
                        }
                    }
                }
            }
            else if (gesture == "element" || gesture == "resize")
            {
                Element el = page.Elements.FirstOrDefault(x => page.Selected == x.Id);
                if (el != null)
                {
                    Box b = initialBox.Clone();
                    if (gesture == "element")
                    {
                        b.X += dx;
                        b.Y += dy;
                        if ((modifiers & KeyModifiers.Control) == 0)
                            Snap(b, el.Id, page);
                        if (el.Clip != null)
                        {
                            el.Clip.X += b.X - el.Box.X;
                            el.Clip.Y += b.Y - el.Box.Y;
                        }
                    }
                    else
                    {
                        b = ResizeBox(
                            b,
                            dx,
                            dy,
                            el.Kind == "image"
                                && (modifiers & KeyModifiers.Shift) == 0
                                && (handle == 0 || handle == 2 || handle == 5 || handle == 7)
                        );
                        if (initialClip != null)
                            el.Clip = ScaledClip(initialBox, initialClip, b);
                    }
                    el.Box = b;
                }
            }
            else if (gesture == "selection")
                page.Selection = DragBox(p).Intersect(new Box(0, 0, page.W, page.H));
            else if (gesture == "pixels")
            {
                page.Base = before.Base.Clone();
                page.Base.Fill(initialBox);
                page.Base.Stamp(lifted, initialBox.X + dx, initialBox.Y + dy);
                page.Selection = initialBox.Clone();
                page.Selection.X += dx;
                page.Selection.Y += dy;
            }
            else if (gesture == "shape")
            {
                page.Elements = new List<Element>(before.Elements);
                Element el = NewShape(p);
                page.Elements.Add(el);
            }
            else if (gesture == "brush" || gesture == "eraser" || gesture == "highlighter")
            {
                if (points.Count >= 16384)
                {
                    Cancel();
                    Owner.ShowError(
                        new System.IO.InvalidDataException("한 번의 그리기는 16,384점까지 사용할 수 있습니다.")
                    );
                    return;
                }
                points.Add(p);
                try
                {
                    Paint(previous, p);
                }
                catch (Exception ex)
                {
                    Cancel();
                    Owner.ShowError(ex);
                    return;
                }
            }
            // 바탕 픽셀이 바뀌는 조작만 비트맵을 다시 만든다. 나머지는 요소만 새로 그린다.
            previous = p;
            UpdateCursor(p);
            Refresh(gesture == "pixels" || gesture == "eraser");
            if (gesture != "canvas")
                Owner.RefreshGestureInfo();
        }

        void Snap(Box b, Guid id, Page page)
        {
            double tolerance = 6 / Zoom;
            List<int> xs = new List<int> { 0, page.Base.W / 2, page.Base.W },
                ys = new List<int> { 0, page.Base.H / 2, page.Base.H };
            foreach (Element el in page.Elements.Where(x => x.Id != id))
            {
                xs.AddRange(new[] { el.Box.X, el.Box.X + el.Box.W / 2, el.Box.X + el.Box.W });
                ys.AddRange(new[] { el.Box.Y, el.Box.Y + el.Box.H / 2, el.Box.Y + el.Box.H });
            }
            double bx = tolerance + 1,
                by = tolerance + 1;
            foreach (int x in xs)
            foreach (int a in new[] { b.X, b.X + b.W / 2, b.X + b.W })
                if (Math.Abs(x - a) < Math.Abs(bx))
                    bx = x - a;
            foreach (int y in ys)
            foreach (int a in new[] { b.Y, b.Y + b.H / 2, b.Y + b.H })
                if (Math.Abs(y - a) < Math.Abs(by))
                    by = y - a;
            if (Math.Abs(bx) <= tolerance)
                b.X += (int)bx;
            if (Math.Abs(by) <= tolerance)
                b.Y += (int)by;
        }

        public static Box ScaledClip(Box oldBox, Box clip, Box box)
        {
            double sx = (double)box.W / oldBox.W,
                sy = (double)box.H / oldBox.H;
            int x = box.X + (int)Math.Round((clip.X - oldBox.X) * sx),
                y = box.Y + (int)Math.Round((clip.Y - oldBox.Y) * sy);
            int r = box.X + (int)Math.Round((clip.X + clip.W - oldBox.X) * sx),
                b = box.Y + (int)Math.Round((clip.Y + clip.H - oldBox.Y) * sy);
            Box scaled = clip.Clone();
            scaled.X = x;
            scaled.Y = y;
            scaled.W = Math.Max(1, r - x);
            scaled.H = Math.Max(1, b - y);
            return scaled;
        }

        Box ResizeBox(Box b, int dx, int dy, bool ratio)
        {
            int right = b.X + b.W,
                bottom = b.Y + b.H;
            if (handle == 0 || handle == 3 || handle == 5)
            {
                b.X = Math.Min(right - 1, b.X + dx);
                b.W = right - b.X;
            }
            if (handle == 2 || handle == 4 || handle == 7)
                b.W = Math.Max(1, b.W + dx);
            if (handle == 0 || handle == 1 || handle == 2)
            {
                b.Y = Math.Min(bottom - 1, b.Y + dy);
                b.H = bottom - b.Y;
            }
            if (handle == 5 || handle == 6 || handle == 7)
                b.H = Math.Max(1, b.H + dy);
            if (ratio)
            {
                double scaleX = (double)b.W / initialBox.W,
                    scaleY = (double)b.H / initialBox.H;
                double scale = Math.Abs(scaleX - 1) >= Math.Abs(scaleY - 1) ? scaleX : scaleY;
                b.W = Math.Max(1, (int)Math.Round(initialBox.W * scale));
                b.H = Math.Max(1, (int)Math.Round(initialBox.H * scale));
                if (handle == 0 || handle == 5)
                    b.X = right - b.W;
                if (handle == 0 || handle == 2)
                    b.Y = bottom - b.H;
            }
            return b;
        }

        void Up(object sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left || capturedPointer != e.Pointer)
                return;
            EndGesture(ImagePoint(e), e.KeyModifiers);
            e.Handled = true;
        }

        void EndGesture(Point position, KeyModifiers keys)
        {
            if (before == null)
                return;
            if (RenderFailure != null)
            {
                Cancel();
                return;
            }
            if (!Object.ReferenceEquals(Document, gestureDocument) || gestureDocument.EditingLocked)
            {
                Cancel();
                return;
            }
            if (position != previous)
                UpdateGesture(position, keys);
            if (before == null)
                return;
            Page old = before;
            Document target = gestureDocument;
            Element completed = null;
            if (gestureReservation != 0)
            {
                Owner.ReleaseBytes(gestureReservation);
                gestureReservation = 0;
            }
            try
            {
                if (gesture == "pixels" && previous == start)
                    target.Page = old;
                else if (gesture == "canvas")
                {
                    Point p = position;
                    Box b = ResizeBox(initialBox.Clone(), (int)(p.X - start.X), (int)(p.Y - start.Y), false);
                    if (!b.Same(initialBox))
                        target.Page.Resize(b);
                }
                else if (gesture == "brush" || gesture == "highlighter")
                    target.Page.Paint(points, Ink, StrokeWidth, gesture == "highlighter", PaintScope);
                else if (
                    gesture == "shape"
                    && (
                        previous == start
                        || (
                            (Tool == "rectangle" || Tool == "ellipse")
                            && (previous.X == start.X || previous.Y == start.Y)
                        )
                    )
                )
                    target.Page = old;
                target.Page.Validate();
                if (!old.SameContent(target.Page))
                {
                    target.Record(old);
                    if (gesture == "shape")
                        completed = target.Page.Elements.LastOrDefault();
                }
            }
            catch (Exception ex)
            {
                target.Page = old;
                Owner.ShowError(ex);
            }
            before = null;
            gesture = null;
            gestureDocument = null;
            lifted = null;
            canvasPreview = null;
            paintPreview = null;
            EndCanvasAnchor();
            ReleasePointer();
            UpdateCursor(position);
            Owner.Changed();
            Refresh(true);
            if (completed != null)
                CompleteElementCreation?.Invoke(completed);
        }

        public void Cancel()
        {
            if (
                before != null
                && gestureDocument != null
                && gesture != "canvas"
                && gesture != "brush"
                && gesture != "highlighter"
            )
                gestureDocument.Page = before;
            if (gestureReservation != 0)
            {
                Owner.ReleaseBytes(gestureReservation);
                gestureReservation = 0;
            }
            before = null;
            gesture = null;
            gestureDocument = null;
            lifted = null;
            canvasPreview = null;
            paintPreview = null;
            EndCanvasAnchor();
            ReleasePointer();
            Refresh(true);
        }

        int HitElementHandle(Element el, Point p)
        {
            double radius = Math.Min(7 / Zoom, Math.Min(el.Box.W, el.Box.H) / 3.0);
            Point[] handles = Handles(el.Box);
            for (int i = 0; i < handles.Length; i++)
                if (Math.Abs(p.X - handles[i].X) < radius && Math.Abs(p.Y - handles[i].Y) < radius)
                    return i;
            return -1;
        }

        int HitEndpoint(Element el, Point p)
        {
            Point[] ends = el.LineEndpoints();
            double length = Math.Sqrt(Math.Pow(ends[1].X - ends[0].X, 2) + Math.Pow(ends[1].Y - ends[0].Y, 2)),
                radius = Math.Min(8 / Zoom, length / 3);
            for (int i = 0; i < 2; i++)
            {
                double dx = ends[i].X - p.X,
                    dy = ends[i].Y - p.Y;
                if (Math.Sqrt(dx * dx + dy * dy) < radius)
                    return i;
            }
            return -1;
        }

        bool HitElementFrame(Element el, Point p)
        {
            if (el.IsLine)
                return el.HitTest(p, 4 / Zoom);
            Rect bounds = el.Clip == null ? el.Box.Rect : el.Box.Rect.Intersect(el.Clip.Rect);
            double band = Math.Min(4 / Zoom, Math.Min(bounds.Width, bounds.Height) / 3);
            return bounds.Width > 0
                && bounds.Height > 0
                && bounds.Inflate(band).Contains(p)
                && (bounds.Width <= band * 2 || bounds.Height <= band * 2 || !bounds.Deflate(band).Contains(p));
        }

        bool CanDragElementFrame(Element el, Point p)
        {
            if (!HitElementFrame(el, p))
                return false;
            if (Tool != "move")
                return true;
            Element top = Document.Page.Elements.LastOrDefault(x => x.HitTest(p, 4 / Zoom));
            return top == null || top.Id == el.Id;
        }

        bool PreferCanvasHandle(Point p, KeyModifiers keys) =>
            HitCanvas(p) >= 0
            && ((keys & KeyModifiers.Alt) != 0 || p.X < 0 || p.Y < 0 || p.X > Document.Page.W || p.Y > Document.Page.H);

        int HitCanvas(Point p)
        {
            Box b = new Box(0, 0, Document.Page.W, Document.Page.H);
            int h = HitHandle(b, p);
            if (h >= 0)
                return h;
            if (p.X >= 0 && p.X <= b.W)
            {
                if (Math.Abs(p.Y) < 5 / Zoom)
                    return 1;
                if (Math.Abs(p.Y - b.H) < 5 / Zoom)
                    return 6;
            }
            if (p.Y >= 0 && p.Y <= b.H)
            {
                if (Math.Abs(p.X) < 5 / Zoom)
                    return 3;
                if (Math.Abs(p.X - b.W) < 5 / Zoom)
                    return 4;
            }
            return -1;
        }

        // hover와 press가 같은 손잡이/선택테두리/캔버스 우선순위를 사용한다.
        string TransformAt(Point p, KeyModifiers keys, Element selected, out int hit)
        {
            if (PreferCanvasHandle(p, keys))
            {
                hit = HitCanvas(p);
                return "canvas";
            }
            hit =
                selected == null ? -1
                : selected.IsLine ? HitEndpoint(selected, p)
                : HitElementHandle(selected, p);
            if (hit >= 0)
                return selected.IsLine ? "endpoint" : "resize";
            if (selected != null && CanDragElementFrame(selected, p))
                return "element";
            hit = HitCanvas(p);
            return hit >= 0 ? "canvas" : null;
        }

        void RefreshCursor()
        {
            if (cursorPosition.HasValue)
                UpdateCursor(ImagePoint(cursorPosition.Value));
            else
                SetToolCursor();
        }

        void SetToolCursor()
        {
            if (navigationPan)
            {
                SetCursor(StandardCursorType.SizeAll, "pan");
                return;
            }
            if (Document == null)
            {
                SetCursor(StandardCursorType.Arrow, "outside");
                return;
            }
            if (Document.EditingLocked || Owner?.CanvasInputBlocked == true)
            {
                SetCursor(StandardCursorType.No, "blocked");
                return;
            }
            SetCursor(
                Tool == "move" ? StandardCursorType.Hand
                    : Tool == "text" ? StandardCursorType.Ibeam
                    : StandardCursorType.Cross,
                Tool
            );
        }

        internal bool CanvasEdgeActive => CurrentCursorRole == "canvas";

        void SetCursor(StandardCursorType type, string role)
        {
            bool edge = CanvasEdgeActive;
            CurrentCursorType = type;
            CurrentCursorRole = role;
            if (edge != CanvasEdgeActive)
                InvalidateVisual();
            bool painted = role == "brush" || role == "highlighter" || role == "eraser";
            bool eyedropper = role == "eyedropper",
                hand = type == StandardCursorType.Hand,
                grabbing = hand && before != null && (gesture == "element" || gesture == "pixels");
            // Avalonia의 Mac 기본 SizeAll/대각선 resize는 모두 crosshair로 매핑된다.
            bool transform =
                type == StandardCursorType.SizeAll
                || type == StandardCursorType.TopLeftCorner
                || type == StandardCursorType.TopRightCorner;
            CurrentCursorUsesBitmap = painted || transform || hand || eyedropper;
            string key =
                hand ? (grabbing ? "hand-grabbing" : "hand-open")
                : painted || eyedropper ? role
                : type.ToString();
            if (!cursors.TryGetValue(key, out Cursor cursor))
            {
                if (painted || transform || hand || eyedropper)
                {
                    string path = transform
                        ? type == StandardCursorType.SizeAll
                            ? "M13,1 L18,6 L15,6 L15,11 L20,11 L20,8 L25,13 L20,18 L20,15 L15,15 L15,20 L18,20 L13,25 L8,20 L11,20 L11,15 L6,15 L6,18 L1,13 L6,8 L6,11 L11,11 L11,6 L8,6 Z"
                            : type == StandardCursorType.TopLeftCorner
                                ? "M3,3 L11,3 L8,6 L20,18 L23,15 L23,23 L15,23 L18,20 L6,8 L3,11 Z"
                                : "M23,3 L23,11 L20,8 L8,20 L11,23 L3,23 L3,15 L6,18 L18,6 L15,3 Z"
                        : role == "brush"
                            ? "M 3,20 L 6,12 L 16,2 L 22,8 L 11,18 Z"
                            : role == "highlighter"
                                ? "M 3,20 L 5,13 L 15,3 L 23,11 L 13,21 L 7,21 Z"
                                : "M 3,20 L 3,12 L 13,2 L 23,12 L 15,20 Z";
                    if (hand)
                        path = grabbing
                            ? "M6,14 L6,9 C6,6 10,6 10,9 L10,7 C10,4 14,4 14,7 L14,8 C14,5 18,5 18,8 L18,10 C18,7 22,7 22,10 L22,16 C22,20 19,23 15,23 L12,23 C9,23 6,19 4,17 C2,14 4,12 6,14 Z"
                            : "M8,15 L8,5 C8,2 12,2 12,5 L12,11 L12,3 C12,0 16,0 16,3 L16,11 L16,5 C16,2 20,2 20,5 L20,12 L20,8 C20,5 24,5 24,8 L24,16 C24,21 20,24 15,24 L12,24 C9,24 7,20 3,15 C1,12 4,10 6,12 Z";
                    if (eyedropper)
                        path = "M3,22 L5,16 L16,5 L21,10 L10,21 Z M14,3 L23,12 M17,5 L20,2 C23,0 26,3 24,5 L21,8";
                    using RenderTargetBitmap image = new RenderTargetBitmap(new PixelSize(26, 26), new Vector(96, 96));
                    using (DrawingContext dc = image.CreateDrawingContext())
                    {
                        dc.DrawGeometry(
                            Brushes.White,
                            new Pen(Brushes.Black, transform ? 1.5 : 2),
                            Geometry.Parse(path)
                        );
                        if (painted)
                            dc.DrawLine(new Pen(Brushes.Black, 1), new Point(3, 20), new Point(9, 20));
                    }
                    cursor = new Cursor(
                        image,
                        hand || transform ? new PixelPoint(13, 13)
                            : eyedropper ? new PixelPoint(3, 22)
                            : new PixelPoint(3, 20)
                    );
                }
                else
                    cursor = new Cursor(type);
                cursors.Add(key, cursor);
            }
            Cursor = cursor;
        }

        void UpdateCursor(Point p)
        {
            cursorPosition = new Point(p.X * Zoom + Padding, p.Y * Zoom + Padding);
            if (navigationPan)
            {
                SetCursor(StandardCursorType.SizeAll, "pan");
                return;
            }
            if (Document == null || Document.EditingLocked || Owner?.CanvasInputBlocked == true)
            {
                SetToolCursor();
                return;
            }
            if (before != null)
            {
                if (gesture == "element" || gesture == "pixels")
                {
                    SetCursor(StandardCursorType.Hand, gesture);
                    return;
                }
                if (gesture == "endpoint")
                {
                    SetEndpointCursor(initialEndpoints, gesture);
                    return;
                }
                if (gesture == "canvas" || gesture == "resize")
                {
                    SetResizeCursor(handle, gesture);
                    return;
                }
                SetToolCursor();
                return;
            }
            if (Tool == "eyedropper")
            {
                if (p.X < 0 || p.Y < 0 || p.X >= Document.Page.W || p.Y >= Document.Page.H)
                    SetCursor(StandardCursorType.Arrow, "outside");
                else
                    SetToolCursor();
                return;
            }
            Element selected =
                Owner?.EditingTextElementId.HasValue == true
                    ? null
                    : Document.Page.Elements.FirstOrDefault(e => e.Id == Document.Page.Selected);
            string transform = TransformAt(p, modifiers, selected, out int hit);
            if (transform == "canvas" || transform == "resize")
            {
                SetResizeCursor(hit, transform);
                return;
            }
            if (transform == "endpoint")
            {
                SetEndpointCursor(selected.LineEndpoints(), transform);
                return;
            }
            if (transform == "element")
            {
                SetCursor(StandardCursorType.Hand, transform);
                return;
            }
            if (p.X < 0 || p.Y < 0 || p.X > Document.Page.W || p.Y > Document.Page.H)
            {
                SetCursor(StandardCursorType.Arrow, "outside");
                return;
            }
            if (
                (Tool == "move" && Document.Page.Elements.Any(e => e.HitTest(p, 4 / Zoom)))
                || ((Tool == "move" || Tool == "select") && Document.Page.Selection?.Rect.Contains(p) == true)
            )
            {
                SetCursor(StandardCursorType.Hand, "move-content");
                return;
            }
            SetToolCursor();
        }

        void SetEndpointCursor(Point[] ends, string role)
        {
            double dx = ends[1].X - ends[0].X,
                dy = ends[1].Y - ends[0].Y;
            SetCursor(
                Math.Abs(dy) < .0001 ? StandardCursorType.SizeWestEast
                    : Math.Abs(dx) < .0001 ? StandardCursorType.SizeNorthSouth
                    : dx * dy >= 0 ? StandardCursorType.TopLeftCorner
                    : StandardCursorType.TopRightCorner,
                role
            );
        }

        void SetResizeCursor(int hit, string role) =>
            SetCursor(
                hit == 0 || hit == 7 ? StandardCursorType.TopLeftCorner
                    : hit == 2 || hit == 5 ? StandardCursorType.TopRightCorner
                    : hit == 1 || hit == 6 ? StandardCursorType.SizeNorthSouth
                    : StandardCursorType.SizeWestEast,
                role
            );

        void ReleasePointer()
        {
            IPointer pointer = capturedPointer;
            capturedPointer = null;
            if (pointer != null && pointer.Captured == this)
                pointer.Capture(null);
        }

        // 실제 포인터/IME 검증이 아니라 같은 편집 상태 머신의 격리 fixture 진입점이다.
        internal void FixtureBegin(string tool, Point p)
        {
            Tool = tool;
            BeginGesture(p, KeyModifiers.None);
        }

        internal void FixtureMove(Point p)
        {
            UpdateGesture(p, KeyModifiers.None);
        }

        internal void FixtureEnd(Point p)
        {
            EndGesture(p, KeyModifiers.None);
        }

        internal void FixtureGesture(string tool, Point from, Point to, KeyModifiers keys)
        {
            FixtureGesture(tool, new[] { from, to }, keys);
        }

        internal void FixtureGesture(string tool, IEnumerable<Point> path, KeyModifiers keys)
        {
            Tool = tool;
            try
            {
                using (IEnumerator<Point> it = path.GetEnumerator())
                {
                    if (!it.MoveNext())
                        return;
                    BeginGesture(it.Current, keys);
                    Point last = it.Current;
                    while (it.MoveNext())
                    {
                        last = it.Current;
                        UpdateGesture(last, keys);
                    }
                    EndGesture(last, keys);
                }
            }
            finally
            {
                if (before != null)
                    Cancel();
            }
        }
    }
}
