using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;

namespace PickCanvas
{
    public enum EraserScope
    {
        All,
        SelectedElement,
        Base,
    }

    // 요소의 정규화 좌표로 저장한 원형 브러시 구간이다. 원본 도형/픽셀을 평탄화하지 않는다.
    public sealed class Erasure : Extensible
    {
        public double AX,
            AY,
            BX,
            BY,
            RX,
            RY;

        public Erasure Clone()
        {
            Erasure m = (Erasure)MemberwiseClone();
            CopyExtra(m);
            return m;
        }

        internal void Validate()
        {
            if (
                !Json.Range(AX, -2000000, 2000000)
                || !Json.Range(AY, -2000000, 2000000)
                || !Json.Range(BX, -2000000, 2000000)
                || !Json.Range(BY, -2000000, 2000000)
                || !Json.Range(RX, 0.0000001, 256)
                || !Json.Range(RY, 0.0000001, 256)
            )
                throw new InvalidDataException("지우개 마스크 좌표가 올바르지 않습니다.");
        }

        internal bool Same(Erasure e)
        {
            return AX == e.AX
                && AY == e.AY
                && BX == e.BX
                && BY == e.BY
                && RX == e.RX
                && RY == e.RY
                && Json.Equal(Extra, e.Extra);
        }

        internal bool Contains(double x, double y)
        {
            double dx = (BX - AX) / RX,
                dy = (BY - AY) / RY,
                px = (x - AX) / RX,
                py = (y - AY) / RY;
            double n = dx * dx + dy * dy,
                t = n == 0 ? 0 : Math.Clamp((px * dx + py * dy) / n, 0, 1);
            return Math.Pow(px - t * dx, 2) + Math.Pow(py - t * dy, 2) <= 1;
        }

        internal void Append(StreamGeometryContext c, Box b)
        {
            double angle = Math.Atan2((BY - AY) / RY, (BX - AX) / RX);
            Point At(double x, double y, double a)
            {
                return new Point(b.X + (x + RX * Math.Cos(a)) * b.W, b.Y + (y + RY * Math.Sin(a)) * b.H);
            }
            // 전체 구간을 같은 winding으로 추가하므로 겹친 지우개가 다시 나타나지 않는다.
            c.BeginFigure(At(AX, AY, angle + Math.PI / 2), true);
            c.LineTo(At(BX, BY, angle + Math.PI / 2));
            c.ArcTo(
                At(BX, BY, angle - Math.PI / 2),
                new Size(RX * b.W, RY * b.H),
                0,
                false,
                SweepDirection.CounterClockwise
            );
            c.LineTo(At(AX, AY, angle - Math.PI / 2));
            c.ArcTo(
                At(AX, AY, angle + Math.PI / 2),
                new Size(RX * b.W, RY * b.H),
                0,
                false,
                SweepDirection.CounterClockwise
            );
            c.EndFigure(true);
        }
    }

    public sealed partial class Element
    {
        public Ink TextBackground;
        public bool? LineHorizontal,
            LineVertical;
        public List<Erasure> Erasures = new List<Erasure>();
        public bool IsLine
        {
            get { return Kind == "line" || Kind == "arrow"; }
        }

        public Point[] LineEndpoints()
        {
            double right = Box.X + (LineVertical == true ? 0 : Box.W),
                bottom = Box.Y + (LineHorizontal == true ? 0 : Box.H);
            Point a = new Point(Box.X, Reverse ? bottom : Box.Y),
                b = new Point(right, Reverse ? Box.Y : bottom);
            return Backwards == true ? new[] { b, a } : new[] { a, b };
        }

        public void SetLineEndpoints(Point a, Point b)
        {
            if (
                !Json.Range(a.X, -1000000, 1000000)
                || !Json.Range(a.Y, -1000000, 1000000)
                || !Json.Range(b.X, -1000000, 1000000)
                || !Json.Range(b.Y, -1000000, 1000000)
            )
                throw new InvalidDataException("선 끝점이 올바르지 않습니다.");
            Point[] old = LineEndpoints();
            bool flipX = (old[1].X - old[0].X) * (b.X - a.X) < 0,
                flipY = (old[1].Y - old[0].Y) * (b.Y - a.Y) < 0;
            foreach (Erasure m in Erasures)
            {
                if (flipX)
                {
                    m.AX = 1 - m.AX;
                    m.BX = 1 - m.BX;
                }
                if (flipY)
                {
                    m.AY = 1 - m.AY;
                    m.BY = 1 - m.BY;
                }
            }
            foreach (PaintStroke stroke in Paints)
            foreach (PaintPoint point in stroke.Points)
            {
                if (flipX)
                    point.X = 1 - point.X;
                if (flipY)
                    point.Y = 1 - point.Y;
            }
            Box bounds = Box.Clone();
            bounds.X = (int)Math.Min(a.X, b.X);
            bounds.Y = (int)Math.Min(a.Y, b.Y);
            bounds.W = Math.Max(1, (int)Math.Abs(b.X - a.X));
            bounds.H = Math.Max(1, (int)Math.Abs(b.Y - a.Y));
            Box = bounds;
            Reverse = (b.X - a.X) * (b.Y - a.Y) < 0;
            Backwards = b.X < a.X || (b.X == a.X && b.Y < a.Y);
            LineHorizontal = a.Y == b.Y ? true : null;
            LineVertical = a.X == b.X ? true : null;
        }

        internal Point[] ArrowTips()
        {
            Point[] ends = LineEndpoints();
            Point a = ends[0],
                b = ends[1];
            double angle = Math.Atan2(b.Y - a.Y, b.X - a.X),
                length = Math.Max(16, StrokeWidth * 3);
            return new[]
            {
                new Point(b.X - length * Math.Cos(angle - .5), b.Y - length * Math.Sin(angle - .5)),
                new Point(b.X - length * Math.Cos(angle + .5), b.Y - length * Math.Sin(angle + .5)),
            };
        }

        public Rect VisualBounds
        {
            get
            {
                Rect r = Box.Rect;
                if (IsLine)
                {
                    Point[] ends = LineEndpoints();
                    double left = Math.Min(ends[0].X, ends[1].X),
                        top = Math.Min(ends[0].Y, ends[1].Y),
                        right = Math.Max(ends[0].X, ends[1].X),
                        bottom = Math.Max(ends[0].Y, ends[1].Y);
                    if (Kind == "arrow")
                        foreach (Point tip in ArrowTips())
                        {
                            left = Math.Min(left, tip.X);
                            top = Math.Min(top, tip.Y);
                            right = Math.Max(right, tip.X);
                            bottom = Math.Max(bottom, tip.Y);
                        }
                    r = new Rect(left, top, right - left, bottom - top).Inflate(StrokeWidth / 2 + 1);
                }
                if (Paints.Count != 0)
                    r = r.Union(Box.Rect);
                if (Kind == "stroke" && Paints.Count != 0)
                    r = r.Union(Paints[0].GeometryBounds(Box));
                return Clip == null ? r : r.Intersect(Clip.Rect);
            }
        }

        internal Geometry VisibleGeometry(int offset = 0)
        {
            StreamGeometry holes = new StreamGeometry();
            using (StreamGeometryContext c = holes.Open())
            {
                c.SetFillRule(FillRule.NonZero);
                foreach (Erasure m in Erasures.Skip(offset))
                    m.Append(c, Box);
            }
            return new CombinedGeometry(
                GeometryCombineMode.Exclude,
                new RectangleGeometry(VisualBounds.Inflate(1)),
                holes
            );
        }

        static double Distance(Point p, Point a, Point b)
        {
            Vector d = b - a;
            double n = d.X * d.X + d.Y * d.Y,
                t = n == 0 ? 0 : Math.Clamp(((p.X - a.X) * d.X + (p.Y - a.Y) * d.Y) / n, 0, 1);
            double px = p.X - a.X - d.X * t,
                py = p.Y - a.Y - d.Y * t;
            return Math.Sqrt(px * px + py * py);
        }

        public bool HitTest(Point p, double tolerance = 0)
        {
            if (Clip != null && !Clip.Rect.Contains(p))
                return false;
            double localX = (p.X - Box.X) / Box.W,
                localY = (p.Y - Box.Y) / Box.H;
            bool painted = Paints
                .Where((s, index) => (Kind == "stroke" && index == 0) || Box.Rect.Contains(p))
                .Any(s =>
                    s.Contains(localX, localY) && !Erasures.Skip(s.ErasureOffset).Any(m => m.Contains(localX, localY))
                );
            if (painted)
                return true;
            if (Erasures.Any(m => m.Contains(localX, localY)))
                return false;
            if (Kind == "stroke")
                return false;
            if (!IsLine)
                return Box.Rect.Contains(p);
            Point[] ends = LineEndpoints();
            if (Distance(p, ends[0], ends[1]) <= StrokeWidth / 2 + tolerance)
                return true;
            return Kind == "arrow" && ArrowTips().Any(tip => Distance(p, ends[1], tip) <= StrokeWidth / 2 + tolerance);
        }

        internal void Erase(Point a, Point b, double width)
        {
            Rect brush = new Rect(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Abs(b.X - a.X),
                Math.Abs(b.Y - a.Y)
            ).Inflate(width / 2 + 1);
            if (!VisualBounds.Intersects(brush))
                return;
            if (Erasures.Count >= 4096)
                throw new InvalidDataException("요소별 지우개 구간은 4,096개까지 사용할 수 있습니다.");
            Erasures.Add(
                new Erasure
                {
                    AX = (a.X - Box.X) / Box.W,
                    AY = (a.Y - Box.Y) / Box.H,
                    BX = (b.X - Box.X) / Box.W,
                    BY = (b.Y - Box.Y) / Box.H,
                    RX = width / 2 / Box.W,
                    RY = width / 2 / Box.H,
                }
            );
        }

        internal long EditingMemory
        {
            get
            {
                return (TextBackground == null ? 0 : 64 + Json.Memory(TextBackground.Extra))
                    + Erasures.Sum(m => 96L + Json.Memory(m.Extra))
                    + Paints.Sum(s => s.MemoryBytes);
            }
        }

        internal void ValidateEditing()
        {
            if (TextBackground != null)
                TextBackground.Validate();
            if (Erasures == null || Erasures.Count > 4096)
                throw new InvalidDataException("지우개 마스크 개수가 올바르지 않습니다.");
            foreach (Erasure m in Erasures)
                m.Validate();
            if (Paints == null || Paints.Count > 4096)
                throw new InvalidDataException("요소별 그리기는 4,096개까지 사용할 수 있습니다.");
            foreach (PaintStroke s in Paints)
            {
                if (s == null)
                    throw new InvalidDataException("그리기 경로가 없습니다.");
                s.Validate(Erasures.Count);
            }
        }

        internal bool SameEditing(Element e)
        {
            return Paints.Count == e.Paints.Count
                && Paints.Zip(e.Paints, (a, b) => a.Same(b)).All(x => x)
                && LineHorizontal == e.LineHorizontal
                && LineVertical == e.LineVertical
                && (TextBackground == null ? e.TextBackground == null : TextBackground.Same(e.TextBackground))
                && Erasures.Count == e.Erasures.Count
                && Erasures.Zip(e.Erasures, (a, b) => a.Same(b)).All(x => x);
        }
    }
}
