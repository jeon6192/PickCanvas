using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;

namespace PickCanvas
{
    public enum PaintScope
    {
        All,
        SelectedElement,
        Base,
    }

    public sealed class PaintPoint : Extensible
    {
        public double X,
            Y;

        internal PaintPoint Clone()
        {
            PaintPoint p = (PaintPoint)MemberwiseClone();
            CopyExtra(p);
            return p;
        }

        internal bool Same(PaintPoint p)
        {
            return X == p.X && Y == p.Y && Json.Equal(Extra, p.Extra);
        }
    }

    // 경로는 요소의 정규화 좌표다. 이후 지우개만 적용해 지움/다시 그리기 순서를 보존한다.
    public sealed class PaintStroke : Extensible
    {
        public List<PaintPoint> Points = new List<PaintPoint>();
        public Ink Ink = new Ink();
        public double RX,
            RY;
        public bool Highlight;
        public int ErasureOffset;
        internal long MemoryBytes
        {
            get
            {
                return 128 + Json.Memory(Extra) + Json.Memory(Ink.Extra) + Points.Sum(p => 48L + Json.Memory(p.Extra));
            }
        }

        internal PaintStroke Clone()
        {
            PaintStroke s = (PaintStroke)MemberwiseClone();
            s.Ink = Ink.Clone();
            s.Points = Points.Select(p => p.Clone()).ToList();
            CopyExtra(s);
            return s;
        }

        internal bool Same(PaintStroke s)
        {
            return RX == s.RX
                && RY == s.RY
                && Highlight == s.Highlight
                && ErasureOffset == s.ErasureOffset
                && Ink.Same(s.Ink)
                && Json.Equal(Extra, s.Extra)
                && Points.Count == s.Points.Count
                && Points.Zip(s.Points, (a, b) => a.Same(b)).All(v => v);
        }

        internal void Validate(int erasures)
        {
            if (
                Ink == null
                || Points == null
                || Points.Count < 1
                || Points.Count > 16384
                || ErasureOffset < 0
                || ErasureOffset > erasures
                || !Json.Range(RX, .0000001, 256)
                || !Json.Range(RY, .0000001, 256)
            )
                throw new InvalidDataException("그리기 경로 또는 두께가 올바르지 않습니다.");
            Ink.Validate();
            foreach (PaintPoint p in Points)
                if (p == null || !Json.Range(p.X, -2000000, 2000000) || !Json.Range(p.Y, -2000000, 2000000))
                    throw new InvalidDataException("그리기 좌표가 올바르지 않습니다.");
        }

        internal static PaintStroke Create(
            IList<Point> path,
            Ink ink,
            double width,
            bool highlight,
            Box box,
            int erased
        )
        {
            if (path == null || path.Count == 0 || path.Count > 16384 || !Json.Range(width, 1, 256))
                throw new InvalidDataException("그리기 경로는 16,384점까지 사용할 수 있습니다.");
            PaintStroke s = new PaintStroke
            {
                Ink = ink.Clone(),
                RX = width / 2 / box.W,
                RY = width / 2 / box.H,
                Highlight = highlight,
                ErasureOffset = erased,
            };
            foreach (Point p in path)
            {
                if (!Json.Range(p.X, -1000000, 1000000) || !Json.Range(p.Y, -1000000, 1000000))
                    throw new InvalidDataException("그리기 좌표가 올바르지 않습니다.");
                s.Points.Add(new PaintPoint { X = (p.X - box.X) / box.W, Y = (p.Y - box.Y) / box.H });
            }
            return s;
        }

        internal bool Contains(double x, double y)
        {
            for (int i = 0; i < Points.Count; i++)
            {
                PaintPoint a = Points[Math.Max(0, i - 1)],
                    b = Points[i];
                double dx = (b.X - a.X) / RX,
                    dy = (b.Y - a.Y) / RY,
                    px = (x - a.X) / RX,
                    py = (y - a.Y) / RY,
                    n = dx * dx + dy * dy,
                    t = n == 0 ? 0 : Math.Clamp((px * dx + py * dy) / n, 0, 1);
                if (Highlight)
                {
                    double length = Math.Sqrt(n),
                        ux = length == 0 ? 1 : dx / length,
                        uy = length == 0 ? 0 : dy / length,
                        along = px * ux + py * uy,
                        across = -px * uy + py * ux;
                    if (along >= -1 && along <= length + 1 && Math.Abs(across) <= 1)
                        return true;
                }
                else if (Math.Pow(px - t * dx, 2) + Math.Pow(py - t * dy, 2) <= 1)
                    return true;
            }
            return false;
        }

        internal Rect GeometryBounds(Box box)
        {
            double left = Double.PositiveInfinity,
                top = left,
                right = Double.NegativeInfinity,
                bottom = right;
            for (int i = 0; i < Points.Count; i++)
            {
                PaintPoint a = Points[Math.Max(0, i - 1)],
                    b = Points[i];
                double factor = 1;
                if (Highlight)
                {
                    double dx = (b.X - a.X) / RX,
                        dy = (b.Y - a.Y) / RY,
                        length = Math.Sqrt(dx * dx + dy * dy);
                    if (length != 0)
                        factor = (Math.Abs(dx) + Math.Abs(dy)) / length;
                }
                left = Math.Min(left, Math.Min(a.X, b.X) - RX * factor);
                right = Math.Max(right, Math.Max(a.X, b.X) + RX * factor);
                top = Math.Min(top, Math.Min(a.Y, b.Y) - RY * factor);
                bottom = Math.Max(bottom, Math.Max(a.Y, b.Y) + RY * factor);
            }
            return new Rect(box.X + left * box.W, box.Y + top * box.H, (right - left) * box.W, (bottom - top) * box.H);
        }

        internal void Draw(DrawingContext dc, Box box)
        {
            StreamGeometry geometry = new StreamGeometry();
            using (StreamGeometryContext c = geometry.Open())
            {
                c.SetFillRule(FillRule.NonZero);
                for (int i = 0; i < Points.Count; i++)
                {
                    PaintPoint a = Points[Math.Max(0, i - 1)],
                        b = Points[i];
                    Erasure capsule = new Erasure
                    {
                        AX = a.X,
                        AY = a.Y,
                        BX = b.X,
                        BY = b.Y,
                        RX = RX,
                        RY = RY,
                    };
                    if (!Highlight)
                        capsule.Append(c, box);
                    else
                    {
                        double dx = (b.X - a.X) / RX,
                            dy = (b.Y - a.Y) / RY,
                            length = Math.Sqrt(dx * dx + dy * dy),
                            ux = length == 0 ? 1 : dx / length,
                            uy = length == 0 ? 0 : dy / length;
                        double ax = a.X - RX * ux,
                            ay = a.Y - RY * uy,
                            bx = b.X + RX * ux,
                            by = b.Y + RY * uy;
                        c.BeginFigure(new Point(box.X + (ax - RX * uy) * box.W, box.Y + (ay + RY * ux) * box.H), true);
                        c.LineTo(new Point(box.X + (bx - RX * uy) * box.W, box.Y + (by + RY * ux) * box.H));
                        c.LineTo(new Point(box.X + (bx + RX * uy) * box.W, box.Y + (by - RY * ux) * box.H));
                        c.LineTo(new Point(box.X + (ax + RX * uy) * box.W, box.Y + (ay - RY * ux) * box.H));
                        c.EndFigure(true);
                    }
                }
            }
            Ink color = Ink.Clone();
            if (Highlight)
                color.A *= .3;
            dc.DrawGeometry(new SolidColorBrush(color.Color), null, geometry);
        }
    }

    public sealed partial class Element
    {
        public List<PaintStroke> Paints = new List<PaintStroke>();

        public void SetStrokeInk(Ink ink)
        {
            if (Kind != "stroke" || Paints.Count == 0)
                throw new InvalidOperationException("독립 획을 선택하십시오.");
            if (ink == null)
                throw new ArgumentNullException(nameof(ink));
            ink.Validate();
            Ink = ink.Clone();
            Paints[0] = Paints[0].Clone();
            Paints[0].Ink = ink.Clone();
        }

        public void SetStrokeWidth(double width)
        {
            if (Kind != "stroke" || Paints.Count == 0)
                throw new InvalidOperationException("독립 획을 선택하십시오.");
            if (!Json.Range(width, 1, 256))
                throw new InvalidDataException("선 두께는 1~256 px 범위여야 합니다.");
            if (width == StrokeWidth)
                return;
            PaintStroke stroke = Paints[0].Clone();
            double ratio = width / StrokeWidth;
            stroke.RX *= ratio;
            stroke.RY *= ratio;
            stroke.Validate(Erasures.Count);
            Paints[0] = stroke;
            LineWidth = width;
        }

        internal void DrawPaints(DrawingContext dc)
        {
            for (int i = 0; i < Paints.Count; i++)
            {
                PaintStroke s = Paints[i];
                void Draw()
                {
                    if (s.ErasureOffset == Erasures.Count)
                        s.Draw(dc, Box);
                    else
                        using (dc.PushGeometryClip(VisibleGeometry(s.ErasureOffset)))
                            s.Draw(dc, Box);
                }
                // 독립 원래 획은 두께 확대가 기준 Box 밖으로 나갈 수 있다. 추가 선택 획의 영역은 유지한다.
                if (Kind == "stroke" && i == 0)
                    Draw();
                else
                    using (dc.PushClip(Box.Rect))
                        Draw();
            }
        }
    }

    public sealed partial class Page
    {
        internal Element PaintPreview(IList<Point> path, Ink ink, double width, bool highlight, PaintScope scope)
        {
            if (path == null || path.Count < 1 || path.Count > 16384 || ink == null || !Json.Range(width, 1, 256))
                throw new InvalidDataException("그리기 경로·색상·두께가 올바르지 않습니다.");
            if (!Enum.IsDefined(typeof(PaintScope), scope))
                throw new InvalidDataException("그리기 범위가 올바르지 않습니다.");
            Element target =
                scope == PaintScope.SelectedElement ? Elements.FirstOrDefault(e => e.Id == Selected) : null;
            if (scope == PaintScope.SelectedElement && target == null)
                return null;
            if (
                scope != PaintScope.Base
                && Elements.Sum(e => e.Paints.Sum(s => (long)s.Points.Count)) + path.Count > 131072
            )
                throw new InvalidDataException("문서 그리기 경로는 131,072점까지 사용할 수 있습니다.");
            if (scope == PaintScope.All && Elements.Count >= 10000)
                throw new InvalidDataException("요소는 최대 10,000개까지 사용할 수 있습니다.");
            Element preview;
            if (target != null)
            {
                preview = target.MemberClone();
                preview.Paints = new List<PaintStroke>(target.Paints);
            }
            else
            {
                int radius = (int)Math.Ceiling(width);
                int x = (int)Math.Floor(path.Min(p => p.X)) - radius,
                    y = (int)Math.Floor(path.Min(p => p.Y)) - radius;
                preview = new Element
                {
                    Kind = "stroke",
                    Ink = ink.Clone(),
                    LineWidth = width,
                    Box = new Box(
                        x,
                        y,
                        Math.Max(1, (int)Math.Ceiling(path.Max(p => p.X)) - x + radius),
                        Math.Max(1, (int)Math.Ceiling(path.Max(p => p.Y)) - y + radius)
                    ),
                };
            }
            preview.Paints.Add(PaintStroke.Create(path, ink, width, highlight, preview.Box, preview.Erasures.Count));
            preview.ValidateEditing();
            ImageLimits.Reserve(Document.WorkspaceBytes + preview.EditingMemory * 2);
            return preview;
        }

        public void Paint(IList<Point> path, Ink ink, double width, bool highlight, PaintScope scope)
        {
            Element preview = PaintPreview(path, ink, width, highlight, scope);
            if (preview == null)
                return;
            if (scope == PaintScope.Base)
            {
                if (highlight)
                    Base.Highlight(path, ink, width);
                else
                {
                    for (int i = 0; i < path.Count; i++)
                        Base.Line(path[Math.Max(0, i - 1)], path[i], ink, width, false);
                }
            }
            else if (scope == PaintScope.SelectedElement)
                Elements[Elements.FindIndex(e => e.Id == Selected)] = preview;
            else
            {
                Elements.Add(preview);
                Selected = null;
                Selection = null;
            }
        }
    }
}
