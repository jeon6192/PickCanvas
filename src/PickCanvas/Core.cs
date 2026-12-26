using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace PickCanvas
{
    public static class ImageLimits
    {
        public const int MaxDimension = 12000;
        public const long MaxRasterBytes = 128L * 1024 * 1024;
        public const long MaxPageBytes = MaxRasterBytes;
        public const long MaxProjectFileBytes = 300L * 1024 * 1024;
        public const long MaxWorkspaceBytes = 512L * 1024 * 1024;
        public const long MaxHistoryBytes = 256L * 1024 * 1024;
        public const int MaxHistorySteps = 40;

        public static int ByteCount(int width, int height)
        {
            long n = (long)width * height * 4;
            if (width < 1 || height < 1 || width > MaxDimension || height > MaxDimension || n > MaxRasterBytes)
                throw new InvalidDataException("이미지 크기는 각 변 12,000픽셀, 픽셀 데이터 128 MiB 이내여야 합니다.");
            return (int)n;
        }

        internal static void Reserve(long bytes)
        {
            if (bytes < 0)
                throw new InvalidDataException("논리 메모리 계산 결과가 올바르지 않습니다.");
            if (bytes > MaxWorkspaceBytes)
                throw new InvalidDataException("작업에 필요한 논리 메모리가 512 MiB를 초과합니다.")
                {
                    Data = { { "PickCanvas.WorkspaceLimit", true } },
                };
        }

        internal static bool IsWorkspaceLimit(InvalidDataException error) =>
            error.Data["PickCanvas.WorkspaceLimit"] is true;

        public static void CheckFileLength(long length)
        {
            if (length < 0 || length > MaxProjectFileBytes)
                throw new InvalidDataException("파일 크기가 300 MiB 제한을 초과합니다.");
        }
    }

    // 모델의 추가 필드는 읽기/저장/Undo에서 보존한다. 알 수 없는 요소 종류는 명시적으로 거절한다.
    public abstract class Extensible
    {
        public Dictionary<string, object> Extra = new Dictionary<string, object>();

        internal void CopyExtra(Extensible target)
        {
            target.Extra = Json.CloneMap(Extra);
        }
    }

    public sealed class Box : Extensible
    {
        public int X,
            Y,
            W,
            H;

        public Box(int x, int y, int w, int h)
        {
            X = x;
            Y = y;
            W = w;
            H = h;
        }

        public Box Clone()
        {
            Box b = new Box(X, Y, W, H);
            CopyExtra(b);
            return b;
        }

        public Rect Rect
        {
            get { return new Rect(X, Y, W, H); }
        }

        public void Validate()
        {
            if (
                X < -1000000
                || X > 1000000
                || Y < -1000000
                || Y > 1000000
                || W < 1
                || W > 1000000
                || H < 1
                || H > 1000000
            )
                throw new InvalidDataException("요소 또는 선택 영역 좌표가 올바르지 않습니다.");
        }

        public Box Intersect(Box other)
        {
            int x = Math.Max(X, other.X),
                y = Math.Max(Y, other.Y);
            long r = Math.Min((long)X + W, (long)other.X + other.W),
                b = Math.Min((long)Y + H, (long)other.Y + other.H);
            return r <= x || b <= y ? null : new Box(x, y, (int)(r - x), (int)(b - y));
        }

        internal bool Same(Box b)
        {
            return b != null && X == b.X && Y == b.Y && W == b.W && H == b.H && Json.Equal(Extra, b.Extra);
        }
    }

    public sealed class Ink : Extensible
    {
        public double R,
            G,
            B,
            A = 1;

        public Ink()
            : this(0.12, 0.36, 0.9) { }

        public Ink(double r, double g, double b)
        {
            R = r;
            G = g;
            B = b;
        }

        public Ink Clone()
        {
            Ink i = new Ink(R, G, B) { A = A };
            CopyExtra(i);
            return i;
        }

        public Color Color
        {
            get
            {
                return Color.FromArgb(
                    (byte)Math.Round(A * 255),
                    (byte)Math.Round(R * 255),
                    (byte)Math.Round(G * 255),
                    (byte)Math.Round(B * 255)
                );
            }
        }

        internal void Validate()
        {
            if (!Json.Range(R, 0, 1) || !Json.Range(G, 0, 1) || !Json.Range(B, 0, 1) || !Json.Range(A, 0, 1))
                throw new InvalidDataException("색상 값이 올바르지 않습니다.");
        }

        internal bool Same(Ink i)
        {
            return i != null && R == i.R && G == i.G && B == i.B && A == i.A && Json.Equal(Extra, i.Extra);
        }
    }

    public sealed class Raster : Extensible
    {
        public int W { get; private set; }
        public int H { get; private set; }

        // Mac Codable 데이터와 동일한 위→아래 premultiplied RGBA 바이트다.
        public byte[] Data { get; private set; }

        public Raster(int w, int h)
            : this(w, h, null) { }

        public Raster(int w, int h, byte[] data)
        {
            int n = ImageLimits.ByteCount(w, h);
            if (data != null && data.Length != n)
                throw new InvalidDataException("이미지 크기와 픽셀 데이터 길이가 일치하지 않습니다.");
            W = w;
            H = h;
            Data = data == null ? new byte[n] : (byte[])data.Clone();
            if (data == null)
                for (int i = 0; i < n; i++)
                    Data[i] = 255;
        }

        private Raster(int w, int h, byte[] data, bool own)
        {
            if (data.Length != ImageLimits.ByteCount(w, h))
                throw new InvalidDataException("픽셀 길이가 다릅니다.");
            W = w;
            H = h;
            Data = data;
        }

        internal static Raster Own(int w, int h, byte[] data)
        {
            return new Raster(w, h, data, true);
        }

        public void Validate()
        {
            if (Data == null || Data.Length != ImageLimits.ByteCount(W, H))
                throw new InvalidDataException("픽셀 데이터가 손상되었습니다.");
        }

        public Raster Clone()
        {
            Raster r = new Raster(W, H, Data);
            CopyExtra(r);
            return r;
        }

        public Raster Crop(Box box)
        {
            box.Validate();
            ImageLimits.Reserve(Document.WorkspaceBytes + ImageLimits.ByteCount(box.W, box.H));
            Raster result = new Raster(box.W, box.H);
            Box overlap = box.Intersect(new Box(0, 0, W, H));
            if (overlap != null)
                for (int y = overlap.Y; y < overlap.Y + overlap.H; y++)
                    Buffer.BlockCopy(
                        Data,
                        (y * W + overlap.X) * 4,
                        result.Data,
                        ((y - box.Y) * box.W + overlap.X - box.X) * 4,
                        overlap.W * 4
                    );
            CopyExtra(result);
            return result;
        }

        public void Fill(Box box)
        {
            box.Validate();
            Box b = box.Intersect(new Box(0, 0, W, H));
            if (b == null)
                return;
            for (int y = b.Y; y < b.Y + b.H; y++)
            for (int i = (y * W + b.X) * 4; i < (y * W + b.X + b.W) * 4; i++)
                Data[i] = 255;
        }

        public void Stamp(Raster source, int x, int y)
        {
            source.Validate();
            Box b = new Box(x, y, source.W, source.H).Intersect(new Box(0, 0, W, H));
            if (b == null)
                return;
            byte[] pixels = Object.ReferenceEquals(source, this) ? (byte[])source.Data.Clone() : source.Data;
            for (int yy = b.Y; yy < b.Y + b.H; yy++)
                Buffer.BlockCopy(pixels, ((yy - y) * source.W + b.X - x) * 4, Data, (yy * W + b.X) * 4, b.W * 4);
        }

        // 저장된 픽셀을 촬영 방향대로 바로 세운다. 결과의 (x, y)가 원본의 어느 픽셀인지로 계산한다.
        internal Raster Upright(SKEncodedOrigin origin)
        {
            if (origin == SKEncodedOrigin.Default)
                return this;
            bool turned = origin >= SKEncodedOrigin.LeftTop;
            int w = turned ? H : W,
                h = turned ? W : H;
            ImageLimits.Reserve(Document.WorkspaceBytes + Data.LongLength * 2);
            byte[] result = new byte[Data.Length];
            Span<int> from = MemoryMarshal.Cast<byte, int>(Data.AsSpan()),
                to = MemoryMarshal.Cast<byte, int>(result.AsSpan());
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                (int sx, int sy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (W - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (W - 1 - x, H - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, H - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (y, H - 1 - x),
                    SKEncodedOrigin.RightBottom => (W - 1 - y, H - 1 - x),
                    SKEncodedOrigin.LeftBottom => (W - 1 - y, x),
                    _ => throw new InvalidDataException("이미지 방향 정보가 올바르지 않습니다."),
                };
                to[y * w + x] = from[sy * W + sx];
            }
            return Own(w, h, result);
        }

        public Bitmap ToBitmapSource()
        {
            Validate();
            ImageLimits.Reserve(Document.WorkspaceBytes + Data.LongLength);
            GCHandle pinned = GCHandle.Alloc(Data, GCHandleType.Pinned);
            try
            {
                return new Bitmap(
                    PixelFormat.Rgba8888,
                    AlphaFormat.Premul,
                    pinned.AddrOfPinnedObject(),
                    new PixelSize(W, H),
                    new Vector(96, 96),
                    W * 4
                );
            }
            finally
            {
                pinned.Free();
            }
        }

        public static Raster FromBitmapSource(Bitmap image)
        {
            if (image == null)
                throw new ArgumentNullException("image");
            int w = image.PixelSize.Width,
                h = image.PixelSize.Height,
                n = ImageLimits.ByteCount(w, h);
            ImageLimits.Reserve(Document.WorkspaceBytes + n * 2L);
            using (
                WriteableBitmap converted = new WriteableBitmap(
                    new PixelSize(w, h),
                    new Vector(96, 96),
                    PixelFormat.Rgba8888,
                    AlphaFormat.Premul
                )
            )
            using (ILockedFramebuffer buffer = converted.Lock())
            {
                image.CopyPixels(buffer);
                byte[] bytes = new byte[n];
                for (int y = 0; y < h; y++)
                    Marshal.Copy(IntPtr.Add(buffer.Address, y * buffer.RowBytes), bytes, y * w * 4, w * 4);
                return Own(w, h, bytes);
            }
        }

        internal static Raster Draw(int w, int h, Action<DrawingContext> draw)
        {
            ImageLimits.Reserve(Document.WorkspaceBytes + (long)ImageLimits.ByteCount(w, h) * 5);
            using (Bitmap bitmap = DrawBitmap(w, h, draw))
                return FromBitmapSource(bitmap);
        }

        internal static Bitmap DrawBitmap(int w, int h, Action<DrawingContext> draw)
        {
            ImageLimits.Reserve(Document.WorkspaceBytes + (long)ImageLimits.ByteCount(w, h) * 4);
            RenderTargetBitmap bitmap = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            try
            {
                using (DrawingContext dc = bitmap.CreateDrawingContext())
                using (
                    dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None })
                )
                    draw(dc);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        public void Line(Point a, Point b, Ink ink, double width, bool erase)
        {
            if (!Json.Range(width, 1, 256))
                throw new InvalidDataException("선 두께가 올바르지 않습니다.");
            CheckPoint(a);
            CheckPoint(b);
            ink.Validate();
            double radius = width / 2;
            Box bounds = StrokeBounds(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Max(a.X, b.X),
                Math.Max(a.Y, b.Y),
                radius
            );
            if (bounds == null)
                return;
            double dx = b.X - a.X,
                dy = b.Y - a.Y,
                lengthSquared = dx * dx + dy * dy;
            Ink color = erase ? new Ink(1, 1, 1) : ink;
            for (int y = bounds.Y; y < bounds.Y + bounds.H; y++)
            for (int x = bounds.X; x < bounds.X + bounds.W; x++)
            {
                double t =
                    lengthSquared < 1e-12
                        ? 0
                        : Math.Max(0, Math.Min(1, ((x + 0.5 - a.X) * dx + (y + 0.5 - a.Y) * dy) / lengthSquared));
                double px = x + 0.5 - a.X - dx * t,
                    py = y + 0.5 - a.Y - dy * t,
                    alpha = Math.Max(0, Math.Min(1, radius + 0.5 - Math.Sqrt(px * px + py * py)));
                if (alpha > 0)
                    Blend((y * W + x) * 4, color, alpha);
            }
        }

        public void Highlight(IList<Point> points, Ink ink, double width)
        {
            if (points == null || points.Count == 0)
                return;
            ink.Validate();
            if (!Json.Range(width, 1, 256))
                throw new InvalidDataException("두께가 올바르지 않습니다.");
            double minX = points[0].X,
                minY = points[0].Y,
                maxX = minX,
                maxY = minY;
            foreach (Point point in points)
            {
                CheckPoint(point);
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minY = Math.Min(minY, point.Y);
                maxY = Math.Max(maxY, point.Y);
            }
            double radius = width / 2;
            Box bounds = StrokeBounds(minX, minY, maxX, maxY, radius * Math.Sqrt(2));
            if (bounds == null)
                return;
            int count = bounds.W * bounds.H;
            ImageLimits.Reserve(Document.WorkspaceBytes + count);
            byte[] coverage = new byte[count];
            if (points.Count == 1)
                Coverage(coverage, bounds, points[0], points[0], radius, true, true, false);
            else
            {
                for (int i = 1; i < points.Count; i++)
                    Coverage(coverage, bounds, points[i - 1], points[i], radius, i == 1, i == points.Count - 1, false);
                for (int i = 1; i < points.Count - 1; i++)
                    Coverage(coverage, bounds, points[i], points[i], radius, false, false, true);
            }
            // 한 stroke의 교차/중복 구간은 coverage 합집합을 한 번만 합성한다.
            for (int y = 0; y < bounds.H; y++)
            for (int x = 0; x < bounds.W; x++)
            {
                byte value = coverage[y * bounds.W + x];
                if (value != 0)
                    Blend(((bounds.Y + y) * W + bounds.X + x) * 4, ink, value / 255.0 * 0.3);
            }
        }

        static void CheckPoint(Point point)
        {
            if (!Json.Range(point.X, -1000000, 1000000) || !Json.Range(point.Y, -1000000, 1000000))
                throw new InvalidDataException("선 좌표가 올바르지 않습니다.");
        }

        Box StrokeBounds(double minX, double minY, double maxX, double maxY, double radius)
        {
            int left = (int)Math.Max(0, Math.Min(W, Math.Floor(minX - radius - 1))),
                top = (int)Math.Max(0, Math.Min(H, Math.Floor(minY - radius - 1)));
            int right = (int)Math.Max(0, Math.Min(W, Math.Ceiling(maxX + radius + 1))),
                bottom = (int)Math.Max(0, Math.Min(H, Math.Ceiling(maxY + radius + 1)));
            return right <= left || bottom <= top ? null : new Box(left, top, right - left, bottom - top);
        }

        void Blend(int offset, Ink ink, double alpha)
        {
            alpha *= ink.A;
            double inverse = 1 - alpha;
            Data[offset] = (byte)Math.Min(255, Math.Round(ink.R * 255 * alpha + Data[offset] * inverse));
            Data[offset + 1] = (byte)Math.Min(255, Math.Round(ink.G * 255 * alpha + Data[offset + 1] * inverse));
            Data[offset + 2] = (byte)Math.Min(255, Math.Round(ink.B * 255 * alpha + Data[offset + 2] * inverse));
            Data[offset + 3] = (byte)Math.Min(255, Math.Round(255 * alpha + Data[offset + 3] * inverse));
        }

        void Coverage(byte[] coverage, Box mask, Point a, Point b, double radius, bool start, bool end, bool circle)
        {
            Box local = StrokeBounds(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Max(a.X, b.X),
                Math.Max(a.Y, b.Y),
                radius * Math.Sqrt(2)
            );
            if (local == null)
                return;
            local = local.Intersect(mask);
            if (local == null)
                return;
            double dx = b.X - a.X,
                dy = b.Y - a.Y,
                length = Math.Sqrt(dx * dx + dy * dy);
            double ux = length < 1e-12 ? 1 : dx / length,
                uy = length < 1e-12 ? 0 : dy / length;
            double left = start ? -radius : 0,
                right = length + (end ? radius : 0),
                center = (left + right) / 2,
                half = (right - left) / 2;
            if (length < 1e-12 && !circle)
            {
                center = 0;
                half = radius;
            }
            for (int y = local.Y; y < local.Y + local.H; y++)
            for (int x = local.X; x < local.X + local.W; x++)
            {
                double px = x + 0.5 - a.X,
                    py = y + 0.5 - a.Y,
                    distance;
                if (circle)
                    distance = Math.Sqrt(px * px + py * py) - radius;
                else
                {
                    double qx = Math.Abs(px * ux + py * uy - center) - half,
                        qy = Math.Abs(-px * uy + py * ux) - radius,
                        ox = Math.Max(0, qx),
                        oy = Math.Max(0, qy);
                    distance = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0);
                }
                byte alpha = (byte)Math.Round(Math.Max(0, Math.Min(1, 0.5 - distance)) * 255);
                int offset = (y - mask.Y) * mask.W + x - mask.X;
                if (alpha > coverage[offset])
                    coverage[offset] = alpha;
            }
        }

        internal bool Same(Raster r)
        {
            return r != null && W == r.W && H == r.H && Data.SequenceEqual(r.Data) && Json.Equal(Extra, r.Extra);
        }
    }

    public sealed partial class Element : Extensible
    {
        public Guid Id = Guid.NewGuid();
        public string Kind = "rectangle";
        public Box Box = new Box(0, 0, 1, 1);
        public Ink Ink = new Ink();
        public string Text = "";
        public Raster Raster;
        public Box Clip;
        public bool Reverse;
        public bool? Backwards,
            TextBold,
            TextItalic,
            TextUnderline,
            TextStrike;
        public double? LineWidth,
            FontSize;
        public string FontFamily;
        public double StrokeWidth
        {
            get { return LineWidth ?? 3; }
        }
        public double TextSize
        {
            get { return FontSize ?? 24; }
        }

        public Element Clone()
        {
            Element e = (Element)MemberwiseClone();
            e.Box = Box.Clone();
            e.Ink = Ink.Clone();
            e.TextBackground = TextBackground == null ? null : TextBackground.Clone();
            e.Erasures = Erasures.Select(m => m.Clone()).ToList();
            e.Paints = Paints.Select(stroke => stroke.Clone()).ToList();
            e.Raster = Raster == null ? null : Raster.Clone();
            e.Clip = Clip == null ? null : Clip.Clone();
            CopyExtra(e);
            return e;
        }

        internal Element MemberClone()
        {
            return (Element)MemberwiseClone();
        }

        internal void Draw(DrawingContext dc)
        {
            if (Erasures.Count == 0)
                DrawClipped(dc);
            else
                using (dc.PushGeometryClip(VisibleGeometry()))
                    DrawClipped(dc);
            if (Clip == null)
                DrawPaints(dc);
            else
                using (dc.PushClip(Clip.Rect))
                    DrawPaints(dc);
        }

        void DrawClipped(DrawingContext dc)
        {
            if (Clip == null)
                DrawUnclipped(dc);
            else
                using (dc.PushClip(Clip.Rect))
                    DrawUnclipped(dc);
        }

        void DrawUnclipped(DrawingContext dc)
        {
            Rect r = Box.Rect;
            IBrush brush = new SolidColorBrush(Ink.Color);
            Pen pen = new Pen(brush, StrokeWidth);
            if (Kind == "image")
            {
                using (Bitmap bitmap = Raster.ToBitmapSource())
                    dc.DrawImage(bitmap, r);
            }
            else if (Kind == "text")
            {
                if (TextBackground != null)
                    dc.DrawRectangle(new SolidColorBrush(TextBackground.Color), null, r);
                // 원래 글꼴 이름은 모델에 남겨 두고 표시할 때만 대체 글꼴을 쓴다.
                Typeface typeface = new Typeface(
                    FontCatalog.Resolve(FontFamily),
                    TextItalic == true ? FontStyle.Italic : FontStyle.Normal,
                    TextBold == true ? FontWeight.Bold : FontWeight.Normal,
                    FontStretch.Normal
                );
                FormattedText text = new FormattedText(
                    Text,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    TextSize,
                    brush
                );
                text.MaxTextWidth = Math.Max(1, r.Width);
                text.MaxTextHeight = Math.Max(1, r.Height);
                TextDecorationCollection decorations = new TextDecorationCollection();
                if (TextUnderline == true)
                    foreach (TextDecoration decoration in TextDecorations.Underline)
                        decorations.Add(decoration);
                if (TextStrike == true)
                    foreach (TextDecoration decoration in TextDecorations.Strikethrough)
                        decorations.Add(decoration);
                text.SetTextDecorations(decorations);
                using (dc.PushClip(r))
                    dc.DrawText(text, r.TopLeft);
            }
            else if (Kind == "rectangle" || Kind == "ellipse")
            {
                double inset = Math.Min(StrokeWidth / 2, Math.Min(r.Width, r.Height) / 2);
                r = r.Inflate(-inset);
                if (Kind == "ellipse")
                    dc.DrawEllipse(
                        null,
                        pen,
                        new Point(r.X + r.Width / 2, r.Y + r.Height / 2),
                        r.Width / 2,
                        r.Height / 2
                    );
                else
                    dc.DrawRectangle(null, pen, r);
            }
            else if (Kind == "line" || Kind == "arrow")
            {
                Point[] ends = LineEndpoints();
                Point a = ends[0],
                    b = ends[1];
                pen.LineCap = PenLineCap.Round;
                dc.DrawLine(pen, a, b);
                if (Kind == "arrow")
                {
                    double angle = Math.Atan2(b.Y - a.Y, b.X - a.X),
                        length = Math.Max(16, StrokeWidth * 3);
                    foreach (double d in new double[] { -0.5, 0.5 })
                        dc.DrawLine(
                            pen,
                            b,
                            new Point(b.X - length * Math.Cos(angle + d), b.Y - length * Math.Sin(angle + d))
                        );
                }
            }
        }

        internal bool Same(Element e)
        {
            return Id == e.Id
                && Kind == e.Kind
                && Box.Same(e.Box)
                && Ink.Same(e.Ink)
                && Text == e.Text
                && Json.OptionalSame(Raster, e.Raster)
                && Json.OptionalSame(Clip, e.Clip)
                && Reverse == e.Reverse
                && Backwards == e.Backwards
                && LineWidth == e.LineWidth
                && FontSize == e.FontSize
                && FontFamily == e.FontFamily
                && TextBold == e.TextBold
                && TextItalic == e.TextItalic
                && TextUnderline == e.TextUnderline
                && TextStrike == e.TextStrike
                && SameEditing(e)
                && Json.Equal(Extra, e.Extra);
        }
    }

    public sealed partial class Page : Extensible
    {
        public Raster Base;
        public List<Element> Elements = new List<Element>();
        public Guid? Selected;
        public Box Selection;
        public int W
        {
            get { return Base.W; }
        }
        public int H
        {
            get { return Base.H; }
        }
        public long RasterBytes
        {
            get { return Base.Data.LongLength + Elements.Sum(e => e.Raster == null ? 0L : e.Raster.Data.LongLength); }
        }
        public long MemoryBytes
        {
            get
            {
                return RasterBytes
                    + Json.Memory(Extra)
                    + Json.Memory(Base.Extra)
                    + (Selection == null ? 0 : Json.Memory(Selection.Extra))
                    + Elements.Sum(e =>
                        256L
                        + e.EditingMemory
                        + (e.Text == null ? 0 : e.Text.Length * 2L)
                        + (e.FontFamily == null ? 0 : e.FontFamily.Length * 2L)
                        + Json.Memory(e.Extra)
                        + (e.Box == null ? 0 : Json.Memory(e.Box.Extra))
                        + (e.Ink == null ? 0 : Json.Memory(e.Ink.Extra))
                        + (e.Clip == null ? 0 : Json.Memory(e.Clip.Extra))
                        + (e.Raster == null ? 0 : Json.Memory(e.Raster.Extra))
                    );
            }
        }

        public Page(Raster image)
        {
            if (image == null)
                throw new ArgumentNullException("image");
            Base = image;
        }

        public Page Clone()
        {
            Page p = new Page(Base.Clone());
            p.Elements = Elements.Select(e => e.Clone()).ToList();
            p.Selected = Selected;
            p.Selection = Selection == null ? null : Selection.Clone();
            CopyExtra(p);
            return p;
        }

        public void Validate()
        {
            if (Base == null || Elements == null)
                throw new InvalidDataException("문서 데이터가 없습니다.");
            Base.Validate();
            if (Elements.Count > 10000)
                throw new InvalidDataException("요소는 최대 10,000개까지 사용할 수 있습니다.");
            HashSet<Guid> ids = new HashSet<Guid>();
            long textBytes = 0,
                bytes = Base.Data.LongLength;
            foreach (Element e in Elements)
            {
                if (
                    e == null
                    || !ids.Add(e.Id)
                    || !new string[] { "image", "text", "rectangle", "ellipse", "line", "arrow", "stroke" }.Contains(
                        e.Kind
                    )
                    || e.Box == null
                    || e.Ink == null
                    || e.Text == null
                )
                    throw new InvalidDataException("요소 종류 또는 식별자가 올바르지 않습니다.");
                e.Box.Validate();
                if (e.Clip != null)
                    e.Clip.Validate();
                e.Ink.Validate();
                e.ValidateEditing();
                if (!Json.Range(e.StrokeWidth, 1, 256) || !Json.Range(e.TextSize, 8, 256))
                    throw new InvalidDataException("선 두께 또는 글자 크기가 올바르지 않습니다.");
                if (e.Kind == "image" && e.Raster == null)
                    throw new InvalidDataException("이미지 요소의 픽셀이 없습니다.");
                if (e.Raster != null)
                {
                    e.Raster.Validate();
                    bytes += e.Raster.Data.LongLength;
                }
                textBytes += Encoding.UTF8.GetByteCount(e.Text);
                if (textBytes > 8 * 1024 * 1024)
                    throw new InvalidDataException("텍스트 합계가 8 MiB를 초과합니다.");
                if (
                    e.FontFamily != null
                    && (
                        e.FontFamily.Length == 0
                        || Encoding.UTF8.GetByteCount(e.FontFamily) > 512
                        || e.FontFamily.IndexOfAny(new char[] { '\0', '\n' }) >= 0
                    )
                )
                    throw new InvalidDataException("글꼴 이름이 올바르지 않습니다.");
            }
            if (Elements.Sum(e => e.Paints.Sum(stroke => (long)stroke.Points.Count)) > 131072)
                throw new InvalidDataException("문서 그리기 경로는 131,072점까지 사용할 수 있습니다.");
            if (Elements.Any(e => e.Kind == "stroke" && e.Paints.Count == 0))
                throw new InvalidDataException("독립 그리기 경로가 없습니다.");
            if (bytes > ImageLimits.MaxPageBytes)
                throw new InvalidDataException("문서의 픽셀 합계가 128 MiB를 초과합니다.");
            if (Elements.Sum(e => (long)e.Erasures.Count) > 32768)
                throw new InvalidDataException("문서의 지우개 구간 합계는 32,768개까지 사용할 수 있습니다.");
            if (Selected.HasValue && !ids.Contains(Selected.Value))
                throw new InvalidDataException("선택한 요소가 존재하지 않습니다.");
            if (Selection != null)
            {
                Selection.Validate();
                ImageLimits.ByteCount(Selection.W, Selection.H);
            }
        }

        public void Resize(Box box)
        {
            box.Validate();
            int count = ImageLimits.ByteCount(box.W, box.H);
            List<Element> elements = new List<Element>();
            long bytes = count;
            foreach (Element item in Elements)
            {
                Box source = item.Clip ?? item.Box;
                if (item.Clip == null && (item.IsLine || item.Kind == "stroke"))
                {
                    Rect visual = item.VisualBounds;
                    source = new Box(
                        (int)Math.Floor(visual.X),
                        (int)Math.Floor(visual.Y),
                        Math.Max(1, (int)Math.Ceiling(visual.Right) - (int)Math.Floor(visual.X)),
                        Math.Max(1, (int)Math.Ceiling(visual.Bottom) - (int)Math.Floor(visual.Y))
                    );
                }
                Box retained = source.Intersect(box);
                if (retained == null)
                    continue;
                if (item.Clip != null)
                    item.Clip.CopyExtra(retained);
                // 픽셀은 복사하지 않고 후보를 검증한 후 한 번 교체한다.
                Element e = (Element)item.MemberClone();
                e.Box = item.Box.Clone();
                e.Box.X -= box.X;
                e.Box.Y -= box.Y;
                retained.X -= box.X;
                retained.Y -= box.Y;
                e.Clip = retained;
                elements.Add(e);
                if (e.Raster != null)
                    bytes += e.Raster.Data.LongLength;
            }
            if (bytes > ImageLimits.MaxPageBytes)
                throw new InvalidDataException("크기 변경 후 문서 이미지 합계가 128 MiB를 초과합니다.");
            ImageLimits.Reserve(Document.WorkspaceBytes + bytes);
            Page candidate = new Page(Base.Crop(box));
            candidate.Elements = elements;
            CopyExtra(candidate);
            candidate.Validate();
            Base = candidate.Base;
            Elements = elements;
            Selected = null;
            Selection = null;
        }

        public void MovePixels(Box box, int x, int y)
        {
            box.Validate();
            Raster pixels = Base.Crop(box);
            Base.Fill(box);
            Base.Stamp(pixels, x, y);
            Selection = new Box(x, y, box.W, box.H);
            Selected = null;
        }

        public void Erase(Point a, Point b, double width, EraserScope scope)
        {
            if (
                !Json.Range(width, 1, 256)
                || !Enum.IsDefined(typeof(EraserScope), scope)
                || !Json.Range(a.X, -1000000, 1000000)
                || !Json.Range(a.Y, -1000000, 1000000)
                || !Json.Range(b.X, -1000000, 1000000)
                || !Json.Range(b.Y, -1000000, 1000000)
            )
                throw new InvalidDataException("지우개 범위 또는 좌표·두께가 올바르지 않습니다.");
            if (scope != EraserScope.Base)
                foreach (Element e in Elements.Where(e => scope == EraserScope.All || e.Id == Selected))
                    e.Erase(a, b, width);
            if (scope != EraserScope.SelectedElement)
                Base.Line(a, b, new Ink(1, 1, 1), width, true);
        }

        public Raster Render()
        {
            Validate();
            ImageLimits.Reserve(Document.WorkspaceBytes + MemoryBytes * (Elements.Count == 0 ? 1 : 5));
            if (Elements.Count == 0)
                return Base.Clone();
            return Raster.Draw(
                W,
                H,
                delegate(DrawingContext dc)
                {
                    using (Bitmap bitmap = Base.ToBitmapSource())
                        dc.DrawImage(bitmap, new Rect(0, 0, W, H));
                    foreach (Element e in Elements)
                        e.Draw(dc);
                }
            );
        }

        internal Bitmap RenderBitmap(bool opaque)
        {
            Validate();
            ImageLimits.Reserve(Document.WorkspaceBytes + MemoryBytes * 4);
            if (Elements.Count == 0 && !opaque)
                return Base.ToBitmapSource();
            return Raster.DrawBitmap(
                W,
                H,
                delegate(DrawingContext dc)
                {
                    if (opaque)
                        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, W, H));
                    using (Bitmap bitmap = Base.ToBitmapSource())
                        dc.DrawImage(bitmap, new Rect(0, 0, W, H));
                    foreach (Element e in Elements)
                        e.Draw(dc);
                }
            );
        }

        public Bitmap ToBitmapSource()
        {
            return RenderBitmap(false);
        }

        public bool SameContent(Page p)
        {
            if (p == null || !Base.Same(p.Base) || Elements.Count != p.Elements.Count || !Json.Equal(Extra, p.Extra))
                return false;
            for (int i = 0; i < Elements.Count; i++)
                if (!Elements[i].Same(p.Elements[i]))
                    return false;
            return true;
        }

        public bool Same(Page p)
        {
            return SameContent(p) && Selected == p.Selected && Json.OptionalSame(Selection, p.Selection);
        }

        public bool UsesExtendedEditing
        {
            get
            {
                return Elements.Any(e =>
                    e.Paints.Count != 0
                    || e.Erasures.Count != 0
                    || e.TextBackground != null
                    || e.Ink.A != 1
                    || e.LineHorizontal == true
                    || e.LineVertical == true
                );
            }
        }

        public List<string> CompatibilityWarnings()
        {
            List<string> result = new List<string>();
            if (
                Extra.Count > 0
                || Base.Extra.Count > 0
                || (Selection != null && Selection.Extra.Count > 0)
                || Elements.Any(e =>
                    e.Paints.Any(stroke =>
                        stroke.Extra.Count > 0
                        || stroke.Ink.Extra.Count > 0
                        || stroke.Points.Any(point => point.Extra.Count > 0)
                    )
                    || e.Extra.Count > 0
                    || e.Box.Extra.Count > 0
                    || e.Ink.Extra.Count > 0
                    || (e.Clip != null && e.Clip.Extra.Count > 0)
                    || (e.Raster != null && e.Raster.Extra.Count > 0)
                )
            )
                result.Add(
                    "알 수 없는 추가 필드를 보존했습니다. 이 버전에서는 해당 필드를 편집하거나 렌더링하지 않습니다."
                );
            foreach (string family in Elements.Where(e => e.FontFamily != null).Select(e => e.FontFamily).Distinct())
                if (!FontCatalog.IsAvailable(family))
                    result.Add("설치되지 않은 글꼴 '" + family + "'의 이름을 보존하고 대체 글꼴로 표시합니다.");
            if (Elements.Any(e => e.Paints.Count != 0))
                result.Add(
                    "독립 획과 선택 요소 그리기는 새 확장 형식입니다. 구버전에서는 파일을 열지 못하거나 획이 무시·손실될 수 있습니다. 원래 편집 파일을 보관하십시오."
                );
            if (UsesExtendedEditing)
                result.Add(
                    "요소 지우개·투명도·텍스트 배경·정확한 선 끝점은 공통 UI의 확장 형식입니다. 구버전 Mac/Windows에서는 무시되거나 손실되어 지운 내용이 다시 보일 수 있습니다. 실제 Mac 왕복은 미확인입니다."
                );
            return result;
        }
    }

    public sealed class Document : IDisposable
    {
        static readonly List<WeakReference> documents = new List<WeakReference>();
        public Guid Id { get; private set; }
        public string Title;
        public Page Page;
        Page saved;
        readonly List<Page> past = new List<Page>(),
            future = new List<Page>();
        static long externalRetainedBytes;
        static long transientReservedBytes;
        public static long ExternalRetainedBytes
        {
            get { return externalRetainedBytes; }
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException("value");
                EnsureWorkspace(value - externalRetainedBytes);
                externalRetainedBytes = value;
            }
        }
        public bool RequiresInitialSave;
        public bool EditingLocked;

        public Document(string title, Raster image)
            : this(title, new Page(image)) { }

        public Document(string title, Page page)
        {
            page.Validate();
            EnsureWorkspace(page.MemoryBytes * 2);
            Id = Guid.NewGuid();
            Title = title;
            Page = page.Clone();
            saved = page.Clone();
            documents.Add(new WeakReference(this));
        }

        public bool Dirty
        {
            get { return RequiresInitialSave || !Page.SameContent(saved); }
        }
        public bool CanUndo
        {
            get { return past.Count > 0; }
        }
        public bool CanRedo
        {
            get { return future.Count > 0; }
        }
        public int UndoCount
        {
            get { return past.Count; }
        }
        public int RedoCount
        {
            get { return future.Count; }
        }
        public long HistoryBytes
        {
            get { return past.Concat(future).Sum(p => p.MemoryBytes); }
        }
        public long RetainedBytes
        {
            get { return Page.MemoryBytes + saved.MemoryBytes + HistoryBytes; }
        }
        public static long WorkspaceBytes
        {
            get { return externalRetainedBytes + transientReservedBytes + Live().Sum(d => d.RetainedBytes); }
        }
        public static long WorkspaceHistoryBytes
        {
            get { return Live().Sum(d => d.HistoryBytes); }
        }

        internal static void AcquireTransient(long bytes)
        {
            EnsureWorkspace(bytes);
            Interlocked.Add(ref transientReservedBytes, bytes);
        }

        internal static void ReleaseTransient(long bytes) => Interlocked.Add(ref transientReservedBytes, -bytes);

        public static void ReserveWorkspace(long additionalBytes)
        {
            if (additionalBytes < 0)
                throw new ArgumentOutOfRangeException("additionalBytes");
            EnsureWorkspace(additionalBytes);
        }

        public static void TrimWorkspace()
        {
            EnsureWorkspace(0);
        }

        // 닫힌 문서는 UI가 보존한 최근 탭 메모리와 별도로 계산한다. 페이지 데이터는 버리지 않는다.
        public void Release()
        {
            documents.RemoveAll(w => Object.ReferenceEquals(w.Target, this));
        }

        public void Dispose()
        {
            Release();
        }

        public void TrimHistory()
        {
            Trim();
        }

        public bool DropOldestHistory()
        {
            if (past.Count > 0)
            {
                past.RemoveAt(0);
                return true;
            }
            if (future.Count > 0)
            {
                future.RemoveAt(0);
                return true;
            }
            return false;
        }

        static List<Document> Live()
        {
            List<Document> live = new List<Document>();
            for (int i = documents.Count - 1; i >= 0; i--)
            {
                Document d = documents[i].Target as Document;
                if (d == null)
                    documents.RemoveAt(i);
                else
                    live.Add(d);
            }
            return live;
        }

        static void EnsureWorkspace(long additional)
        {
            List<Document> all = Live();
            ImageLimits.Reserve(
                externalRetainedBytes
                    + transientReservedBytes
                    + all.Sum(d => d.RetainedBytes - d.HistoryBytes)
                    + additional
            );
            while (
                (
                    externalRetainedBytes + transientReservedBytes + all.Sum(d => d.RetainedBytes) + additional
                        > ImageLimits.MaxWorkspaceBytes
                    || all.Sum(d => d.HistoryBytes) > ImageLimits.MaxHistoryBytes
                ) && all.Any(d => d.CanUndo || d.CanRedo)
            )
            {
                Document d = all.First(a => a.CanUndo || a.CanRedo);
                if (d.past.Count > 0)
                    d.past.RemoveAt(0);
                else
                    d.future.RemoveAt(0);
            }
            ImageLimits.Reserve(
                externalRetainedBytes + transientReservedBytes + all.Sum(d => d.RetainedBytes) + additional
            );
        }

        void Trim()
        {
            while (
                past.Count + future.Count > ImageLimits.MaxHistorySteps || HistoryBytes > ImageLimits.MaxHistoryBytes
            )
            {
                if (past.Count > 0)
                    past.RemoveAt(0);
                else if (future.Count > 0)
                    future.RemoveAt(0);
                else
                    break;
            }
            EnsureWorkspace(0);
        }

        public void Change(Action<Page> change)
        {
            Change(change, false);
        }

        // 직전 Change와 한 Undo 단계로 합칠 때만 쓴다. 이전 단계는 그대로 두고 현재 페이지만 바꾼다.
        internal void ChangeInPlace(Action<Page> change)
        {
            Change(change, true);
        }

        void Change(Action<Page> change, bool merge)
        {
            if (EditingLocked)
                return;
            if (change == null)
                throw new ArgumentNullException("change");
            long reserved = Page.MemoryBytes;
            EnsureWorkspace(reserved);
            Page candidate;
            Interlocked.Add(ref transientReservedBytes, reserved);
            try
            {
                candidate = Page.Clone();
                change(candidate);
                candidate.Validate();
            }
            finally
            {
                Interlocked.Add(ref transientReservedBytes, -reserved);
            }
            if (Page.Same(candidate))
                return;
            EnsureWorkspace(candidate.MemoryBytes);
            if (!merge)
                past.Add(Page);
            Page = candidate;
            future.Clear();
            Trim();
        }

        // 실패 시 페이지뿐 아니라 기존 Undo/Redo도 보존한다. 예산 검사는 이력 정리 없이 먼저 한다.
        public void InsertImage(Raster image)
        {
            if (EditingLocked)
                return;
            if (image == null)
                throw new ArgumentNullException("image");
            image.Validate();
            int w = Math.Max(Page.W, image.W),
                h = Math.Max(Page.H, image.H);
            long canvasBytes = ImageLimits.ByteCount(w, h);
            if (
                Page.Elements.Count >= 10000
                || Page.RasterBytes - Page.Base.Data.LongLength + canvasBytes + image.Data.LongLength
                    > ImageLimits.MaxPageBytes
            )
                throw new InvalidDataException("삽입 후 문서의 요소 또는 픽셀 합계가 제한을 초과합니다.");
            long candidateBytes =
                Page.MemoryBytes
                - Page.Base.Data.LongLength
                + canvasBytes
                + image.Data.LongLength
                + Json.Memory(image.Extra)
                + 256;
            ImageLimits.Reserve(
                WorkspaceBytes + candidateBytes + Page.MemoryBytes + image.Data.LongLength + Json.Memory(image.Extra)
            );
            Page candidate = Page.Clone();
            if (w != Page.W || h != Page.H)
                candidate.Base = Page.Base.Crop(new Box(0, 0, w, h));
            Element element = new Element
            {
                Kind = "image",
                Box = new Box(0, 0, image.W, image.H),
                Raster = image.Clone(),
            };
            candidate.Elements.Add(element);
            candidate.Selected = element.Id;
            candidate.Selection = null;
            candidate.Validate();
            ImageLimits.Reserve(WorkspaceBytes + candidate.MemoryBytes);
            past.Add(Page);
            Page = candidate;
            future.Clear();
            Trim();
        }

        internal static Box CopyBounds(Element source)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            Rect bounds = source.VisualBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                throw new InvalidDataException("복사할 요소의 표시 영역이 없습니다.");
            int left = checked((int)Math.Floor(bounds.Left)),
                top = checked((int)Math.Floor(bounds.Top));
            int width = checked((int)Math.Ceiling(bounds.Right) - left),
                height = checked((int)Math.Ceiling(bounds.Bottom) - top);
            ImageLimits.ByteCount(width, height);
            return new Box(left, top, width, height);
        }

        internal Guid InsertElement(Element source, Point center)
        {
            if (EditingLocked)
                return Guid.Empty;
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (!Json.Range(center.X, -1000000, 1000000) || !Json.Range(center.Y, -1000000, 1000000))
                throw new InvalidDataException("붙여넣을 위치가 올바르지 않습니다.");
            Page proof = new Page(Raster.Own(1, 1, new byte[4]));
            proof.Elements.Add(source);
            proof.Validate();
            Box bounds = CopyBounds(source);
            int w = Math.Max(Page.W, bounds.W),
                h = Math.Max(Page.H, bounds.H);
            long baseBytes = ImageLimits.ByteCount(w, h),
                sourceBytes = proof.MemoryBytes - 4;
            if (
                Page.Elements.Count >= 10000
                || Page.RasterBytes - Page.Base.Data.LongLength + baseBytes + (source.Raster?.Data.LongLength ?? 0)
                    > ImageLimits.MaxPageBytes
            )
                throw new InvalidDataException("삽입 후 문서의 요소 또는 픽셀 합계가 제한을 초과합니다.");
            long candidateBytes = Page.MemoryBytes - Page.Base.Data.LongLength + baseBytes + sourceBytes;
            ImageLimits.Reserve(WorkspaceBytes + Page.MemoryBytes + candidateBytes);
            int left = (int)Math.Clamp(Math.Round(center.X - bounds.W / 2.0), 0, w - bounds.W),
                top = (int)Math.Clamp(Math.Round(center.Y - bounds.H / 2.0), 0, h - bounds.H);
            int dx = left - bounds.X,
                dy = top - bounds.Y;
            Page candidate = Page.Clone();
            if (w != Page.W || h != Page.H)
                candidate.Base = Page.Base.Crop(new Box(0, 0, w, h));
            Element element = source.Clone();
            element.Id = Guid.NewGuid();
            element.Box.X += dx;
            element.Box.Y += dy;
            if (element.Clip != null)
            {
                element.Clip.X += dx;
                element.Clip.Y += dy;
            }
            candidate.Elements.Add(element);
            candidate.Selected = element.Id;
            candidate.Selection = null;
            candidate.Validate();
            ImageLimits.Reserve(WorkspaceBytes + candidate.MemoryBytes);
            past.Add(Page);
            Page = candidate;
            future.Clear();
            Trim();
            return element.Id;
        }

        public void Record(Page before)
        {
            if (before == null)
                throw new ArgumentNullException("before");
            before.Validate();
            bool accepted = false;
            try
            {
                if (EditingLocked)
                    return;
                Page.Validate();
                if (before.Same(Page))
                {
                    accepted = true;
                    return;
                }
                EnsureWorkspace(before.MemoryBytes);
                past.Add(before.Clone());
                future.Clear();
                accepted = true;
                Trim();
            }
            finally
            {
                if (!accepted)
                    Page = before;
            }
        }

        public void Undo()
        {
            if (EditingLocked || !CanUndo)
                return;
            future.Add(Page);
            Page = past[past.Count - 1];
            past.RemoveAt(past.Count - 1);
            Trim();
        }

        public void Redo()
        {
            if (EditingLocked || !CanRedo)
                return;
            past.Add(Page);
            Page = future[future.Count - 1];
            future.RemoveAt(future.Count - 1);
            Trim();
        }

        public void MarkSaved()
        {
            MarkSaved(Page);
        }

        public void MarkSaved(Page snapshot)
        {
            snapshot.Validate();
            EnsureWorkspace(snapshot.MemoryBytes);
            saved = snapshot.Clone();
            RequiresInitialSave = false;
        }

        // 저장 완료 후 UI가 독점 보유하던 불변 snapshot의 소유권을 넘긴다. 호출자는 이후 수정하지 않는다.
        internal void AdoptSavedSnapshot(Page snapshot)
        {
            snapshot.Validate();
            EnsureWorkspace(Math.Max(0, snapshot.MemoryBytes - saved.MemoryBytes));
            saved = snapshot;
            RequiresInitialSave = false;
        }

        // 동기 저장은 편집 스레드에서 호출한다. 비동기 저장은 호출자가 별도 Clone을 고정해 PageStore에 전달한다.
        public void SaveProject(string path)
        {
            Page snapshot = Page;
            PageStore.SaveProject(snapshot, path);
            MarkSaved(snapshot);
        }

        public void SaveImage(string path, string format, double quality = 0.9)
        {
            Page snapshot = Page;
            PageStore.SaveImage(snapshot, path, format, quality);
            MarkSaved(snapshot);
        }
    }

    public static class PageStore
    {
        static readonly UTF8Encoding utf8 = new UTF8Encoding(false, true);

        public static Page Load(string path)
        {
            return Load(path, CancellationToken.None);
        }

        public static Page Load(string path, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ImageLimits.CheckFileLength(stream.Length);
                ImageLimits.Reserve(Document.WorkspaceBytes + 256 * 1024);
                Page page = Json.ReadProject(stream, utf8, cancellation);
                page.Validate();
                cancellation.ThrowIfCancellationRequested();
                return page;
            }
        }

        public static void SaveProject(Page page, string path)
        {
            SaveProject(page, path, CancellationToken.None);
        }

        public static void SaveProject(Page page, string path, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            page.Validate();
            Document.ReserveWorkspace(ProjectWriteBytes(page, false));
            WriteValidatedProject(page, path, cancellation);
        }

        // 호출 스레드에서 검증/논리 예약을 마친다. 호출자는 완료까지 snapshot의 독점권과 예약을 유지한다.
        public static Task SaveProjectAsync(
            Page snapshot,
            string path,
            CancellationToken cancellation = default(CancellationToken)
        ) => StartProjectSave(snapshot, path, cancellation, false);

        internal static Task SaveHeldProjectAsync(
            Page snapshot,
            string path,
            CancellationToken cancellation = default
        ) => StartProjectSave(snapshot, path, cancellation, true);

        // 픽셀은 스트리밍하지만 known-field map·중첩 목록을 준비한다. 밀집 요소/획/마스크 할당 회귀로 여유를 검사한다.
        static long ProjectWriteBytes(Page page, bool held) =>
            checked((held ? 0 : page.MemoryBytes) + (page.MemoryBytes - page.RasterBytes) * 8 + 128 * 1024);

        static Task StartProjectSave(Page snapshot, string path, CancellationToken cancellation, bool held)
        {
            cancellation.ThrowIfCancellationRequested();
            snapshot.Validate();
            string full = Path.GetFullPath(path);
            long working = ProjectWriteBytes(snapshot, held);
            Document.AcquireTransient(working);
            try
            {
                return Task.Run(() =>
                {
                    try
                    {
                        WriteValidatedProject(snapshot, full, cancellation);
                    }
                    finally
                    {
                        Document.ReleaseTransient(working);
                    }
                });
            }
            catch
            {
                Document.ReleaseTransient(working);
                throw;
            }
        }

        static void WriteValidatedProject(Page page, string path, CancellationToken cancellation)
        {
            AtomicWrite(
                path,
                delegate(Stream stream)
                {
                    using (StreamWriter writer = new StreamWriter(new CappedWriteStream(stream), utf8, 16 * 1024, true))
                        Json.WriteStreaming(page, writer, cancellation);
                },
                cancellation
            );
        }

        public static Raster LoadImage(string path)
        {
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ImageLimits.CheckFileLength(stream.Length);
                if (
                    OperatingSystem.IsMacOS()
                    && (
                        Path.GetExtension(path).Equals(".heic", StringComparison.OrdinalIgnoreCase)
                        || Path.GetExtension(path).Equals(".heif", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    ImageLimits.Reserve(Document.WorkspaceBytes + stream.Length * 2 + 256 * 1024);
                    byte[] input = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(input);
                    long pixels = MacImageCodec.DecodedBytes(input);
                    ImageLimits.Reserve(Document.WorkspaceBytes + input.LongLength * 2 + pixels * 9 + 256 * 1024);
                    byte[] png = MacImageCodec.Convert(input, false);
                    using MemoryStream decoded = new MemoryStream(png, false);
                    using Bitmap bitmap = new Bitmap(decoded);
                    return Raster.FromBitmapSource(bitmap);
                }
                if (ImageCodec.IsTiff(stream))
                    return ImageCodec.ReadTiff(stream);
                // 전체 픽셀을 디코드하기 전에 헤더의 크기와 작업 한도를 확인한다. 촬영 방향 정보도 헤더에만 있다.
                SKEncodedOrigin origin;
                using (SKManagedStream input = new SKManagedStream(stream, false))
                using (SKCodec codec = SKCodec.Create(input))
                {
                    if (codec == null)
                        throw new InvalidDataException("지원하지 않거나 손상된 이미지입니다.");
                    int n = ImageLimits.ByteCount(codec.Info.Width, codec.Info.Height);
                    ImageLimits.Reserve(Document.WorkspaceBytes + n * 4L);
                    origin = codec.EncodedOrigin;
                }
                stream.Position = 0;
                Raster image;
                using (Bitmap bitmap = new Bitmap(stream))
                    image = Raster.FromBitmapSource(bitmap);
                return image.Upright(origin);
            }
        }

        public static readonly string[] SupportedFormats = OperatingSystem.IsMacOS()
            ? new[] { "PNG", "JPEG", "WEBP", "TIFF", "BMP", "GIF", "HEIC" }
            : new[] { "PNG", "JPEG", "WEBP", "TIFF", "BMP", "GIF" };

        public static void SaveImage(Page page, string path, string format, double quality = .9) =>
            SaveImageAsync(page, path, format, quality).GetAwaiter().GetResult();

        // 합성과 메모리 입장은 호출 스레드에서 끝내고, 인코딩·디스크 I/O만 작업 스레드로 넘긴다.
        public static Task SaveImageAsync(
            Page page,
            string path,
            string format,
            double quality = .9,
            CancellationToken cancellation = default
        )
        {
            cancellation.ThrowIfCancellationRequested();
            if (format == null)
                throw new ArgumentNullException(nameof(format));
            if (!Json.Range(quality, 0, 1))
                throw new InvalidDataException("저장 품질은 0~1 범위여야 합니다.");
            string f = format.TrimStart('.').ToUpperInvariant();
            bool native = f == "HEIC" || f == "HEIF",
                webp = f == "WEBP",
                raw = webp || f == "BMP" || f == "GIF" || f == "TIFF" || f == "TIF";
            if (native && !OperatingSystem.IsMacOS())
                throw new PlatformNotSupportedException("HEIC 저장은 macOS에서 지원합니다.");
            if (!native && !raw && f != "PNG" && f != "JPG" && f != "JPEG")
                throw new NotSupportedException("지원하지 않는 이미지 저장 형식입니다: " + format);
            page.Validate();
            long working = page.MemoryBytes * (native ? 9 : 4);
            Document.ReserveWorkspace(working);
            Bitmap bitmap = page.RenderBitmap(native || f == "BMP" || f == "JPG" || f == "JPEG");
            Raster image = null;
            try
            {
                if (raw || native)
                    image = Raster.FromBitmapSource(bitmap);
                Document.AcquireTransient(working);
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
            return Task.Run(() =>
            {
                try
                {
                    if (native)
                    {
                        byte[] encoded = MacImageCodec.Convert(PngCodec.Encode(image), true, quality, cancellation);
                        AtomicWrite(path, s => s.Write(encoded), cancellation);
                        return;
                    }
                    if (webp)
                    {
                        byte[] encoded = ImageCodec.EncodeWebp(image, quality);
                        AtomicWrite(path, s => s.Write(encoded), cancellation);
                        return;
                    }
                    if (raw)
                    {
                        AtomicWrite(path, s => ImageCodec.Write(image, s, f), cancellation);
                        return;
                    }
                    BitmapEncoderOptions options =
                        f == "PNG"
                            ? PngBitmapEncoderOptions.Default
                            : new JpegBitmapEncoderOptions { Quality = Math.Max(1, (int)Math.Round(quality * 100)) };
                    AtomicWrite(path, s => bitmap.Save(s, options), cancellation);
                }
                finally
                {
                    bitmap.Dispose();
                    Document.ReleaseTransient(working);
                }
            });
        }

        internal static void AtomicWrite(
            string path,
            Action<Stream> write,
            CancellationToken cancellation = default(CancellationToken)
        )
        {
            cancellation.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(path),
                directory = Path.GetDirectoryName(full),
                temporary = Path.Combine(directory, ".pickcanvas-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (
                    FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                )
                {
                    write(stream);
                    stream.Flush(true);
                }
                cancellation.ThrowIfCancellationRequested();
                if (File.Exists(full))
                    File.Replace(temporary, full, null);
                else
                    File.Move(temporary, full);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        internal sealed class CappedWriteStream : Stream
        {
            readonly Stream target;

            internal CappedWriteStream(Stream stream)
            {
                target = stream;
            }

            public override bool CanRead
            {
                get { return false; }
            }
            public override bool CanSeek
            {
                get { return false; }
            }
            public override bool CanWrite
            {
                get { return true; }
            }
            public override long Length
            {
                get { return target.Length; }
            }
            public override long Position
            {
                get { return target.Position; }
                set { throw new NotSupportedException(); }
            }

            public override void Flush()
            {
                target.Flush();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                ImageLimits.CheckFileLength(target.Position + count);
                target.Write(buffer, offset, count);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }
        }
    }

    internal static class Json
    {
        internal sealed class TextSerializer
        {
            public string Serialize(object value)
            {
                using (StringWriter writer = new StringWriter(CultureInfo.InvariantCulture))
                {
                    WriteValue(value, writer, 0, CancellationToken.None);
                    return writer.ToString();
                }
            }
        }

        internal static TextSerializer Serializer()
        {
            return new TextSerializer();
        }

        internal static bool Finite(double n)
        {
            return !Double.IsNaN(n) && !Double.IsInfinity(n);
        }

        internal static bool Range(double n, double min, double max)
        {
            return Finite(n) && n >= min && n <= max;
        }

        internal static Dictionary<string, object> Map(object o)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null)
                throw new InvalidDataException("JSON 객체가 필요합니다.");
            return d;
        }

        internal static object Required(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null)
                throw new InvalidDataException("필수 필드가 없습니다: " + key);
            return o;
        }

        internal static int Int(Dictionary<string, object> d, string key)
        {
            object o = Required(d, key);
            if (!(o is int) && !(o is long) && !(o is decimal) && !(o is double) && !(o is RawNumber))
                throw new InvalidDataException("정수가 필요합니다: " + key);
            RawNumber raw = o as RawNumber;
            if (raw != null)
            {
                string token = raw.Text;
                bool negative = token[0] == '-';
                if (negative)
                    token = token.Substring(1);
                int exponentAt = token.IndexOfAny(new char[] { 'e', 'E' }),
                    exponent = 0;
                string mantissa = exponentAt < 0 ? token : token.Substring(0, exponentAt),
                    digits = mantissa.Replace(".", "").TrimStart('0');
                if (digits.Length == 0)
                    return 0;
                if (
                    exponentAt >= 0
                    && !Int32.TryParse(
                        token.Substring(exponentAt + 1),
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out exponent
                    )
                )
                    throw new InvalidDataException("정수 지수가 범위를 초과합니다: " + key);
                int point = mantissa.IndexOf('.');
                long scale = (long)exponent - (point < 0 ? 0 : mantissa.Length - point - 1);
                while (scale < 0 && digits.EndsWith("0", StringComparison.Ordinal))
                {
                    digits = digits.Substring(0, digits.Length - 1);
                    scale++;
                }
                int exact;
                if (
                    scale < 0
                    || digits.Length + scale > 10
                    || !Int32.TryParse(
                        (negative ? "-" : "") + digits + new string('0', (int)scale),
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out exact
                    )
                )
                    throw new InvalidDataException("정수 범위 또는 소수 부분이 올바르지 않습니다: " + key);
                return exact;
            }
            double n = Number(d, key);
            if (!Finite(n) || n != Math.Truncate(n) || n < Int32.MinValue || n > Int32.MaxValue)
                throw new InvalidDataException("정수 범위가 올바르지 않습니다: " + key);
            return (int)n;
        }

        internal static double Number(Dictionary<string, object> d, string key)
        {
            object o = Required(d, key);
            RawNumber raw = o as RawNumber;
            double n;
            if (raw != null)
            {
                if (!Double.TryParse(raw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                    throw new InvalidDataException("숫자 범위가 올바르지 않습니다.");
            }
            else
            {
                if (!(o is int) && !(o is long) && !(o is decimal) && !(o is double))
                    throw new InvalidDataException("숫자가 필요합니다: " + key);
                n = Convert.ToDouble(o, CultureInfo.InvariantCulture);
            }
            if (!Finite(n))
                throw new InvalidDataException("유한한 숫자가 필요합니다: " + key);
            return n;
        }

        internal static string String(Dictionary<string, object> d, string key)
        {
            string s = Required(d, key) as string;
            if (s == null)
                throw new InvalidDataException("문자열이 필요합니다: " + key);
            return s;
        }

        internal static bool Bool(Dictionary<string, object> d, string key)
        {
            object o = Required(d, key);
            if (!(o is bool))
                throw new InvalidDataException("불리언이 필요합니다: " + key);
            return (bool)o;
        }

        internal static bool Has(Dictionary<string, object> d, string key)
        {
            return d.ContainsKey(key) && d[key] != null;
        }

        internal static Guid UUID(string s)
        {
            Guid id;
            if (!Guid.TryParseExact(s, "D", out id))
                throw new InvalidDataException("UUID 형식이 올바르지 않습니다.");
            return id;
        }

        internal static Dictionary<string, object> Extras(Dictionary<string, object> d, params string[] known)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> pair in d)
                if (!known.Contains(pair.Key))
                    result.Add(pair.Key, pair.Value);
            return result;
        }

        internal static Dictionary<string, object> CloneMap(Dictionary<string, object> d)
        {
            Dictionary<string, object> copy = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> p in d)
                copy[p.Key] = Clone(p.Value);
            return copy;
        }

        internal static long Memory(object o)
        {
            if (o == null)
                return 0;
            string s = o as string;
            if (s != null)
                return 24L + s.Length * 2L;
            RawNumber raw = o as RawNumber;
            if (raw != null)
                return 24L + raw.Text.Length * 2L;
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d != null)
                return 64L + d.Sum(p => 64L + p.Key.Length * 2L + Memory(p.Value));
            IList list = o as IList;
            if (list != null)
            {
                long n = 32;
                foreach (object v in list)
                    n += 8 + Memory(v);
                return n;
            }
            return 24;
        }

        static object Clone(object o)
        {
            if (o is Dictionary<string, object>)
                return CloneMap((Dictionary<string, object>)o);
            if (o is IList)
            {
                List<object> a = new List<object>();
                foreach (object v in (IList)o)
                    a.Add(Clone(v));
                return a;
            }
            return o;
        }

        internal static bool Equal(object a, object b)
        {
            if (Object.ReferenceEquals(a, b))
                return true;
            if (a == null || b == null)
                return false;
            if (a is RawNumber && b is RawNumber)
                return ((RawNumber)a).Text == ((RawNumber)b).Text;
            if (a is RawNumber && Numeric(b))
                return ((RawNumber)a).Text == Convert.ToString(b, CultureInfo.InvariantCulture);
            if (b is RawNumber && Numeric(a))
                return ((RawNumber)b).Text == Convert.ToString(a, CultureInfo.InvariantCulture);
            if (Numeric(a) && Numeric(b))
                return Convert.ToDecimal(a, CultureInfo.InvariantCulture)
                    == Convert.ToDecimal(b, CultureInfo.InvariantCulture);
            Dictionary<string, object> x = a as Dictionary<string, object>,
                y = b as Dictionary<string, object>;
            if (x != null || y != null)
                return x != null
                    && y != null
                    && x.Count == y.Count
                    && x.All(p => y.ContainsKey(p.Key) && Equal(p.Value, y[p.Key]));
            IList l = a as IList,
                r = b as IList;
            if (l != null || r != null)
            {
                if (l == null || r == null || l.Count != r.Count)
                    return false;
                for (int i = 0; i < l.Count; i++)
                    if (!Equal(l[i], r[i]))
                        return false;
                return true;
            }
            return a.Equals(b);
        }

        internal static bool OptionalSame(Raster a, Raster b)
        {
            return a == null ? b == null : a.Same(b);
        }

        internal static bool OptionalSame(Box a, Box b)
        {
            return a == null ? b == null : a.Same(b);
        }

        static Box ReadBox(object o)
        {
            Dictionary<string, object> d = Map(o);
            Box b = new Box(Int(d, "x"), Int(d, "y"), Int(d, "w"), Int(d, "h"));
            b.Extra = Extras(d, "x", "y", "w", "h");
            b.Validate();
            return b;
        }

        static Ink ReadInk(object o)
        {
            Dictionary<string, object> d = Map(o);
            Ink i = new Ink(Number(d, "r"), Number(d, "g"), Number(d, "b"));
            if (Has(d, "a"))
                i.A = Number(d, "a");
            i.Extra = Extras(d, "r", "g", "b", "a");
            i.Validate();
            return i;
        }

        static Raster ReadRaster(object o)
        {
            Dictionary<string, object> d = Map(o);
            int w = Int(d, "w"),
                h = Int(d, "h"),
                n = ImageLimits.ByteCount(w, h);
            byte[] direct = Required(d, "data") as byte[];
            if (direct != null)
            {
                Raster owned = Raster.Own(w, h, direct);
                owned.Extra = Extras(d, "w", "h", "data");
                return owned;
            }
            string encoded = String(d, "data");
            if (encoded.Length != ((long)n + 2) / 3 * 4)
                throw new InvalidDataException("base64 픽셀 데이터 길이가 일치하지 않습니다.");
            byte[] bytes = Convert.FromBase64String(encoded);
            Raster raster = Raster.Own(w, h, bytes);
            raster.Extra = Extras(d, "w", "h", "data");
            return raster;
        }

        internal static Page ReadPage(Dictionary<string, object> d)
        {
            Page p = new Page(ReadRaster(Required(d, "base")));
            IList elements = Required(d, "elements") as IList;
            if (elements == null || elements.Count > 10000)
                throw new InvalidDataException("요소 목록이 올바르지 않습니다.");
            long bytes = p.RasterBytes;
            foreach (object o in elements)
            {
                Dictionary<string, object> a = Map(o);
                Element e = new Element();
                e.Id = UUID(String(a, "id"));
                e.Kind = String(a, "kind");
                e.Box = ReadBox(Required(a, "box"));
                e.Ink = ReadInk(Required(a, "ink"));
                e.Text = String(a, "text");
                e.Reverse = Bool(a, "reverse");
                if (Has(a, "raster"))
                {
                    Dictionary<string, object> rd = Map(a["raster"]);
                    bytes += ImageLimits.ByteCount(Int(rd, "w"), Int(rd, "h"));
                    if (bytes > ImageLimits.MaxPageBytes)
                        throw new InvalidDataException("문서 이미지 합계가 128 MiB를 초과합니다.");
                    e.Raster = ReadRaster(rd);
                }
                if (Has(a, "clip"))
                    e.Clip = ReadBox(a["clip"]);
                if (Has(a, "backwards"))
                    e.Backwards = Bool(a, "backwards");
                if (Has(a, "lineWidth"))
                    e.LineWidth = Number(a, "lineWidth");
                if (Has(a, "fontSize"))
                    e.FontSize = Number(a, "fontSize");
                if (Has(a, "fontFamily"))
                    e.FontFamily = String(a, "fontFamily");
                if (Has(a, "textBold"))
                    e.TextBold = Bool(a, "textBold");
                if (Has(a, "textItalic"))
                    e.TextItalic = Bool(a, "textItalic");
                if (Has(a, "textUnderline"))
                    e.TextUnderline = Bool(a, "textUnderline");
                if (Has(a, "textStrike"))
                    e.TextStrike = Bool(a, "textStrike");
                if (Has(a, "textBackground"))
                    e.TextBackground = ReadInk(a["textBackground"]);
                if (Has(a, "lineHorizontal"))
                    e.LineHorizontal = Bool(a, "lineHorizontal");
                if (Has(a, "lineVertical"))
                    e.LineVertical = Bool(a, "lineVertical");
                if (Has(a, "erasures"))
                {
                    IList marks = a["erasures"] as IList;
                    if (marks == null || marks.Count > 4096)
                        throw new InvalidDataException("지우개 마스크 목록이 올바르지 않습니다.");
                    foreach (object mark in marks)
                    {
                        Dictionary<string, object> m = Map(mark);
                        Erasure er = new Erasure
                        {
                            AX = Number(m, "ax"),
                            AY = Number(m, "ay"),
                            BX = Number(m, "bx"),
                            BY = Number(m, "by"),
                            RX = Number(m, "rx"),
                            RY = Number(m, "ry"),
                            Extra = Extras(m, "ax", "ay", "bx", "by", "rx", "ry"),
                        };
                        er.Validate();
                        e.Erasures.Add(er);
                    }
                }
                if (Has(a, "paints"))
                    e.Paints = ReadPaints(a["paints"]);
                e.Extra = Extras(
                    a,
                    "paints",
                    "id",
                    "kind",
                    "box",
                    "ink",
                    "text",
                    "reverse",
                    "raster",
                    "clip",
                    "backwards",
                    "lineWidth",
                    "fontSize",
                    "fontFamily",
                    "textBold",
                    "textItalic",
                    "textUnderline",
                    "textStrike",
                    "textBackground",
                    "lineHorizontal",
                    "lineVertical",
                    "erasures"
                );
                p.Elements.Add(e);
            }
            if (Has(d, "selected"))
                p.Selected = UUID(String(d, "selected"));
            if (Has(d, "selection"))
                p.Selection = ReadBox(d["selection"]);
            p.Extra = Extras(d, "base", "elements", "selected", "selection");
            return p;
        }

        static List<PaintStroke> ReadPaints(object value)
        {
            IList list = value as IList;
            if (list == null || list.Count > 4096)
                throw new InvalidDataException("그리기 목록이 올바르지 않습니다.");
            List<PaintStroke> strokes = new List<PaintStroke>();
            foreach (object item in list)
            {
                Dictionary<string, object> a = Map(item);
                IList points = Required(a, "points") as IList;
                if (points == null || points.Count < 1 || points.Count > 16384)
                    throw new InvalidDataException("그리기 경로가 올바르지 않습니다.");
                PaintStroke s = new PaintStroke
                {
                    Ink = ReadInk(Required(a, "ink")),
                    RX = Number(a, "rx"),
                    RY = Number(a, "ry"),
                    Highlight = Bool(a, "highlight"),
                    ErasureOffset = Int(a, "erasureOffset"),
                    Extra = Extras(a, "points", "ink", "rx", "ry", "highlight", "erasureOffset"),
                };
                foreach (object point in points)
                {
                    Dictionary<string, object> p = Map(point);
                    s.Points.Add(
                        new PaintPoint
                        {
                            X = Number(p, "x"),
                            Y = Number(p, "y"),
                            Extra = Extras(p, "x", "y"),
                        }
                    );
                }
                strokes.Add(s);
            }
            return strokes;
        }

        static Dictionary<string, object> WritePaint(PaintStroke s)
        {
            Dictionary<string, object> a = CloneMap(s.Extra);
            a["ink"] = WriteInk(s.Ink);
            a["rx"] = s.RX;
            a["ry"] = s.RY;
            a["highlight"] = s.Highlight;
            a["erasureOffset"] = s.ErasureOffset;
            a["points"] = s
                .Points.Select(p =>
                {
                    Dictionary<string, object> d = CloneMap(p.Extra);
                    d["x"] = p.X;
                    d["y"] = p.Y;
                    return (object)d;
                })
                .ToList();
            return a;
        }

        static Dictionary<string, object> WriteBox(Box b)
        {
            Dictionary<string, object> d = CloneMap(b.Extra);
            d["x"] = b.X;
            d["y"] = b.Y;
            d["w"] = b.W;
            d["h"] = b.H;
            return d;
        }

        static Dictionary<string, object> WriteInk(Ink i)
        {
            Dictionary<string, object> d = CloneMap(i.Extra);
            d["r"] = i.R;
            d["g"] = i.G;
            d["b"] = i.B;
            if (i.A != 1)
                d["a"] = i.A;
            return d;
        }

        sealed class Binary
        {
            internal byte[] Data;

            internal Binary(byte[] data)
            {
                Data = data;
            }
        }

        static Dictionary<string, object> WriteRaster(Raster r, bool streaming)
        {
            Dictionary<string, object> d = new Dictionary<string, object>(r.Extra);
            d["w"] = r.W;
            d["h"] = r.H;
            d["data"] = streaming ? (object)new Binary(r.Data) : Convert.ToBase64String(r.Data);
            return d;
        }

        internal static Dictionary<string, object> WritePage(Page p)
        {
            return WritePage(p, false);
        }

        static Dictionary<string, object> WritePage(Page p, bool streaming)
        {
            Dictionary<string, object> d = new Dictionary<string, object>(p.Extra);
            d["base"] = WriteRaster(p.Base, streaming);
            List<object> elements = new List<object>();
            foreach (Element e in p.Elements)
            {
                Dictionary<string, object> a = new Dictionary<string, object>(e.Extra);
                a["id"] = e.Id.ToString("D").ToUpperInvariant();
                a["kind"] = e.Kind;
                a["box"] = WriteBox(e.Box);
                a["ink"] = WriteInk(e.Ink);
                a["text"] = e.Text;
                a["reverse"] = e.Reverse;
                if (e.Raster != null)
                    a["raster"] = WriteRaster(e.Raster, streaming);
                if (e.Clip != null)
                    a["clip"] = WriteBox(e.Clip);
                if (e.Backwards.HasValue)
                    a["backwards"] = e.Backwards.Value;
                if (e.LineWidth.HasValue)
                    a["lineWidth"] = e.LineWidth.Value;
                if (e.FontSize.HasValue)
                    a["fontSize"] = e.FontSize.Value;
                if (e.FontFamily != null)
                    a["fontFamily"] = e.FontFamily;
                if (e.TextBold.HasValue)
                    a["textBold"] = e.TextBold.Value;
                if (e.TextItalic.HasValue)
                    a["textItalic"] = e.TextItalic.Value;
                if (e.TextUnderline.HasValue)
                    a["textUnderline"] = e.TextUnderline.Value;
                if (e.TextStrike.HasValue)
                    a["textStrike"] = e.TextStrike.Value;
                if (e.TextBackground != null)
                    a["textBackground"] = WriteInk(e.TextBackground);
                if (e.LineHorizontal.HasValue)
                    a["lineHorizontal"] = e.LineHorizontal.Value;
                if (e.LineVertical.HasValue)
                    a["lineVertical"] = e.LineVertical.Value;
                if (e.Erasures.Count != 0)
                    a["erasures"] = e
                        .Erasures.Select(m =>
                        {
                            Dictionary<string, object> mark = CloneMap(m.Extra);
                            mark["ax"] = m.AX;
                            mark["ay"] = m.AY;
                            mark["bx"] = m.BX;
                            mark["by"] = m.BY;
                            mark["rx"] = m.RX;
                            mark["ry"] = m.RY;
                            return (object)mark;
                        })
                        .ToList();
                if (e.Paints.Count != 0)
                    a["paints"] = e.Paints.Select(stroke => (object)WritePaint(stroke)).ToList();
                elements.Add(a);
            }
            d["elements"] = elements;
            if (p.Selected.HasValue)
                d["selected"] = p.Selected.Value.ToString("D").ToUpperInvariant();
            if (p.Selection != null)
                d["selection"] = WriteBox(p.Selection);
            return d;
        }

        internal static void WriteStreaming(Page page, TextWriter writer, CancellationToken cancellation)
        {
            WriteValue(WritePage(page, true), writer, 0, cancellation);
        }

        static void WriteString(string text, TextWriter writer, CancellationToken cancellation)
        {
            writer.Write('"');
            int index = 0;
            foreach (char c in text)
            {
                if ((index++ & 4095) == 0)
                    cancellation.ThrowIfCancellationRequested();
                switch (c)
                {
                    case '"':
                        writer.Write("\\\"");
                        break;
                    case '\\':
                        writer.Write("\\\\");
                        break;
                    case '\b':
                        writer.Write("\\b");
                        break;
                    case '\f':
                        writer.Write("\\f");
                        break;
                    case '\n':
                        writer.Write("\\n");
                        break;
                    case '\r':
                        writer.Write("\\r");
                        break;
                    case '\t':
                        writer.Write("\\t");
                        break;
                    default:
                        if (c < 32)
                        {
                            writer.Write("\\u");
                            writer.Write(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                            writer.Write(c);
                        break;
                }
            }
            writer.Write('"');
        }

        static void WriteValue(object value, TextWriter writer, int depth, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > 64)
                throw new InvalidDataException("JSON 추가 필드 중첩이 너무 깊습니다.");
            if (value == null)
            {
                writer.Write("null");
                return;
            }
            RawNumber raw = value as RawNumber;
            if (raw != null)
            {
                writer.Write(raw.Text);
                return;
            }
            Binary binary = value as Binary;
            if (binary != null)
            {
                writer.Write('"');
                char[] chars = new char[16 * 1024];
                int step = 12 * 1024;
                for (int offset = 0; offset < binary.Data.Length; offset += step)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int count = Math.Min(step, binary.Data.Length - offset);
                    int n = Convert.ToBase64CharArray(binary.Data, offset, count, chars, 0);
                    writer.Write(chars, 0, n);
                }
                writer.Write('"');
                return;
            }
            string text = value as string;
            if (text != null)
            {
                WriteString(text, writer, cancellation);
                return;
            }
            Dictionary<string, object> map = value as Dictionary<string, object>;
            if (map != null)
            {
                writer.Write('{');
                bool first = true;
                foreach (KeyValuePair<string, object> pair in map)
                {
                    if (!first)
                        writer.Write(',');
                    first = false;
                    WriteString(pair.Key, writer, cancellation);
                    writer.Write(':');
                    WriteValue(pair.Value, writer, depth + 1, cancellation);
                }
                writer.Write('}');
                return;
            }
            IList list = value as IList;
            if (list != null)
            {
                writer.Write('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i != 0)
                        writer.Write(',');
                    WriteValue(list[i], writer, depth + 1, cancellation);
                }
                writer.Write(']');
                return;
            }
            if (value is bool)
            {
                writer.Write((bool)value ? "true" : "false");
                return;
            }
            if (value is double)
            {
                double n = (double)value;
                if (!Finite(n))
                    throw new InvalidDataException("JSON 숫자는 유한해야 합니다.");
                writer.Write(n.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (value is float)
            {
                float n = (float)value;
                if (Single.IsNaN(n) || Single.IsInfinity(n))
                    throw new InvalidDataException("JSON 숫자는 유한해야 합니다.");
                writer.Write(n.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (
                value is int
                || value is long
                || value is decimal
                || value is short
                || value is byte
                || value is uint
                || value is ulong
            )
            {
                writer.Write(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }
            throw new InvalidDataException("추가 JSON 필드에 지원하지 않는 값이 있습니다.");
        }

        static bool Numeric(object o)
        {
            return o is int
                || o is long
                || o is decimal
                || (o is double && Math.Abs((double)o) <= (double)Decimal.MaxValue);
        }

        sealed class RawNumber
        {
            internal readonly string Text;

            internal RawNumber(string text)
            {
                Text = text;
            }
        }

        internal static object Parse(string text)
        {
            using (StringReader reader = new StringReader(text))
                return new StreamParser(reader, false, null, CancellationToken.None).Read();
        }

        internal static Page ReadProject(Stream stream, Encoding encoding, CancellationToken cancellation)
        {
            Dictionary<int, int> lengths;
            using (StreamReader reader = new StreamReader(stream, encoding, true, 64 * 1024, true))
            {
                StreamParser scan = new StreamParser(reader, true, null, cancellation);
                scan.Read();
                lengths = scan.Lengths;
            }
            stream.Position = 0;
            using (StreamReader reader = new StreamReader(stream, encoding, true, 64 * 1024, true))
                return ReadPage(Map(new StreamParser(reader, false, lengths, cancellation).Read()));
        }

        sealed class BinaryLength
        {
            internal int Length;

            internal BinaryLength(int length)
            {
                Length = length;
            }
        }

        // 첫 통과는 raster 크기만 확정한다. 두 번째 통과는 정해진 byte[]에 바로 디코드한다.
        // JSON 필드 순서와 무관하며 unknown의 "data" 문자열에는 이 최적화를 적용하지 않는다.
        sealed class StreamParser
        {
            readonly TextReader reader;
            readonly bool scan;
            readonly long workspace;
            readonly CancellationToken cancellation;
            long position,
                allocated,
                decoded;
            int nodes,
                rasterOrdinal;
            internal readonly Dictionary<int, int> Lengths;

            internal StreamParser(
                TextReader input,
                bool scanning,
                Dictionary<int, int> lengths,
                CancellationToken token
            )
            {
                reader = input;
                scan = scanning;
                Lengths = lengths ?? new Dictionary<int, int>();
                workspace = Document.WorkspaceBytes;
                cancellation = token;
                cancellation.ThrowIfCancellationRequested();
            }

            int Peek()
            {
                return reader.Peek();
            }

            int Next()
            {
                if ((position & 4095) == 0)
                    cancellation.ThrowIfCancellationRequested();
                int c = reader.Read();
                if (c >= 0)
                    position++;
                return c;
            }

            bool Take(char c)
            {
                if (Peek() == c)
                {
                    Next();
                    return true;
                }
                return false;
            }

            void Space()
            {
                int c;
                while ((c = Peek()) == ' ' || c == '\n' || c == '\r' || c == '\t')
                    Next();
            }

            InvalidDataException Bad()
            {
                return new InvalidDataException(
                    "JSON 형식이 올바르지 않습니다: " + position.ToString(CultureInfo.InvariantCulture)
                );
            }

            void Reserve(long temporary)
            {
                ImageLimits.Reserve(workspace + allocated + temporary + 256 * 1024);
            }

            void Memory(long n)
            {
                allocated += n;
                Reserve(0);
            }

            internal object Read()
            {
                object value = Value(0, 1);
                Space();
                if (Peek() >= 0)
                    throw Bad();
                return value;
            }

            object Value(int depth, int context)
            {
                if (depth > 64 || ++nodes > 1000000)
                    throw Bad();
                Space();
                int c = Peek();
                if (c < 0)
                    throw Bad();
                if (c == '"')
                    return Text(!scan);
                if (Take('{'))
                {
                    int ordinal = context == 2 ? rasterOrdinal++ : -1;
                    Memory(96);
                    Dictionary<string, object> map = new Dictionary<string, object>();
                    Space();
                    if (!Take('}'))
                        do
                        {
                            Space();
                            string key = Text(true);
                            Space();
                            if (!Take(':') || map.ContainsKey(key))
                                throw Bad();
                            object value;
                            if (context == 2 && key == "data")
                            {
                                Space();
                                value = Binary(ordinal);
                            }
                            else
                            {
                                int child =
                                    context == 1 && key == "base" ? 2
                                    : context == 1 && key == "elements" ? 3
                                    : context == 4 && key == "raster" ? 2
                                    : 0;
                                value = Value(depth + 1, child);
                            }
                            map.Add(key, value);
                            Memory(80);
                            Space();
                            if (Take('}'))
                                break;
                            if (!Take(','))
                                throw Bad();
                        } while (true);
                    if (context == 2)
                    {
                        int expected = ImageLimits.ByteCount(Int(map, "w"), Int(map, "h"));
                        object data = Required(map, "data");
                        int actual = scan ? ((BinaryLength)data).Length : ((byte[])data).Length;
                        if (expected != actual)
                            throw new InvalidDataException("이미지 크기와 base64 픽셀 길이가 일치하지 않습니다.");
                        if (scan)
                            Lengths.Add(ordinal, expected);
                    }
                    return map;
                }
                if (Take('['))
                {
                    Memory(64);
                    List<object> list = new List<object>();
                    Space();
                    if (Take(']'))
                        return list;
                    do
                    {
                        if (context == 3 && list.Count >= 10000)
                            throw new InvalidDataException("요소 개수가 10,000개를 초과합니다.");
                        list.Add(Value(depth + 1, context == 3 ? 4 : 0));
                        Memory(16);
                        Space();
                        if (Take(']'))
                            return list;
                        if (!Take(','))
                            throw Bad();
                    } while (true);
                }
                if (c == 't')
                {
                    Word("true");
                    return true;
                }
                if (c == 'f')
                {
                    Word("false");
                    return false;
                }
                if (c == 'n')
                {
                    Word("null");
                    return null;
                }
                StringBuilder number = new StringBuilder();
                if (Take('-'))
                    number.Append('-');
                if (Take('0'))
                    number.Append('0');
                else
                {
                    if (!Digit(Peek()) || Peek() == '0')
                        throw Bad();
                    Digits(number);
                }
                if (Take('.'))
                {
                    number.Append('.');
                    if (!Digit(Peek()))
                        throw Bad();
                    Digits(number);
                }
                if (Peek() == 'e' || Peek() == 'E')
                {
                    number.Append((char)Next());
                    if (Peek() == '+' || Peek() == '-')
                        number.Append((char)Next());
                    if (!Digit(Peek()))
                        throw Bad();
                    Digits(number);
                }
                string token = number.ToString();
                Memory(32 + token.Length * 2L);
                int i;
                long l;
                if (Int32.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out i))
                    return i;
                if (Int64.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l))
                    return l;
                return new RawNumber(token);
            }

            void Word(string word)
            {
                foreach (char c in word)
                    if (Next() != c)
                        throw Bad();
            }

            static bool Digit(int c)
            {
                return c >= '0' && c <= '9';
            }

            void Digits(StringBuilder text)
            {
                do
                {
                    text.Append((char)Next());
                    if ((text.Length & 4095) == 0)
                        Reserve(text.Length * 4L);
                } while (Digit(Peek()));
            }

            int Character()
            {
                int c = Next();
                if (c == '"')
                    return -1;
                if (c < 32)
                    throw Bad();
                if (c != '\\')
                    return c;
                c = Next();
                switch (c)
                {
                    case '"':
                    case '\\':
                    case '/':
                        return c;
                    case 'b':
                        return '\b';
                    case 'f':
                        return '\f';
                    case 'n':
                        return '\n';
                    case 'r':
                        return '\r';
                    case 't':
                        return '\t';
                    case 'u':
                        int value = 0;
                        for (int j = 0; j < 4; j++)
                        {
                            int h = Next(),
                                digit = h >= '0' && h <= '9' ? h - '0'
                                : h >= 'a' && h <= 'f' ? h - 'a' + 10
                                : h >= 'A' && h <= 'F' ? h - 'A' + 10
                                : -1;
                            if (digit < 0)
                                throw Bad();
                            value = value * 16 + digit;
                        }
                        return value;
                    default:
                        throw Bad();
                }
            }

            string Text(bool keep)
            {
                if (!Take('"'))
                    throw Bad();
                StringBuilder text = keep ? new StringBuilder() : null;
                bool high = false;
                int c;
                while ((c = Character()) >= 0)
                {
                    if (high)
                    {
                        if (!Char.IsLowSurrogate((char)c))
                            throw Bad();
                        high = false;
                    }
                    else if (Char.IsHighSurrogate((char)c))
                        high = true;
                    else if (Char.IsLowSurrogate((char)c))
                        throw Bad();
                    if (keep)
                    {
                        text.Append((char)c);
                        if ((text.Length & 4095) == 0)
                            Reserve(text.Length * 4L);
                    }
                }
                if (high)
                    throw Bad();
                if (!keep)
                    return "";
                string result = text.ToString();
                Memory(24 + result.Length * 2L);
                return result;
            }

            static int Base64(int c)
            {
                if (c >= 'A' && c <= 'Z')
                    return c - 'A';
                if (c >= 'a' && c <= 'z')
                    return c - 'a' + 26;
                if (c >= '0' && c <= '9')
                    return c - '0' + 52;
                return c == '+' ? 62
                    : c == '/' ? 63
                    : c == '=' ? -2
                    : -3;
            }

            object Binary(int ordinal)
            {
                if (!Take('"'))
                    throw Bad();
                int expected = 0;
                byte[] bytes = null;
                if (!scan)
                {
                    if (!Lengths.TryGetValue(ordinal, out expected))
                        throw Bad();
                    Memory(expected);
                    bytes = new byte[expected];
                }
                int count = 0;
                bool padded = false;
                while (true)
                {
                    int c = Character();
                    if (c < 0)
                        break;
                    if (padded)
                        throw Bad();
                    int a = Base64(c),
                        b = Base64(Character()),
                        d = Base64(Character()),
                        e = Base64(Character());
                    if (
                        a < 0
                        || b < 0
                        || d < -2
                        || e < -2
                        || (d == -2 && e != -2)
                        || (d == -2 && (b & 15) != 0)
                        || (e == -2 && d >= 0 && (d & 3) != 0)
                    )
                        throw new InvalidDataException("base64 픽셀 데이터가 손상되었습니다.");
                    int n =
                        d == -2 ? 1
                        : e == -2 ? 2
                        : 3;
                    count += n;
                    decoded += n;
                    if (
                        count > ImageLimits.MaxRasterBytes
                        || decoded > ImageLimits.MaxPageBytes
                        || (!scan && count > expected)
                    )
                        throw new InvalidDataException("픽셀 데이터 합계가 제한을 초과합니다.");
                    if (!scan)
                    {
                        int offset = count - n;
                        bytes[offset] = (byte)((a << 2) | (b >> 4));
                        if (n > 1)
                            bytes[offset + 1] = (byte)((b << 4) | (d >> 2));
                        if (n > 2)
                            bytes[offset + 2] = (byte)((d << 6) | e);
                    }
                    padded = n != 3;
                }
                if (!scan && count != expected)
                    throw new InvalidDataException("base64 픽셀 길이가 일치하지 않습니다.");
                return scan ? (object)new BinaryLength(count) : bytes;
            }
        }
    }
}
