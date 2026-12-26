using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PickCanvas
{
    // Mac StudioIcon의 직접 만든 20pt 도형을 같은 좌표·둥근 선으로 그린다.
    public static class UiIcons
    {
        static readonly Dictionary<string, Geometry> paths = new Dictionary<string, Geometry>
        {
            { "chevron-left", Geometry.Parse("M13,4 L7,10 13,16") },
            { "chevron-right", Geometry.Parse("M7,4 L13,10 7,16") },
            { "plus", Geometry.Parse("M4,10 L16,10 M10,4 L10,16") },
            { "minus", Geometry.Parse("M4,10 L16,10") },
            { "trash", Geometry.Parse("M4,5 L16,5 M7,5 L7,3 13,3 13,5 M5,5 L6,17 14,17 15,5 M8,8 L8,14 M12,8 L12,14") },
            { "check", Geometry.Parse("M4,10.5 L8.5,15 16,6") },
            {
                "image",
                Combine(
                    Geometry.Parse("M3,4 L17,4 17,16 3,16 Z M4,14 L8,9.5 11.5,13 13.5,11 16.5,14"),
                    new EllipseGeometry(new Rect(12, 6.5, 1.5, 1.5))
                )
            },
            { "undo", Geometry.Parse("M6,4 L2.5,7.5 6,11 M3,7.5 L11,7.5 C18,7.5 18,16.5 11,16.5") },
            { "redo", Geometry.Parse("M14,4 L17.5,7.5 14,11 M17,7.5 L9,7.5 C2,7.5 2,16.5 9,16.5") },
            { "move", Geometry.Parse("M4,2.5 L4,16 7.6,12.2 11,17.5 13.3,16 9.8,10.8 15.6,9.5 Z") },
            {
                "select",
                Geometry.Parse(
                    "M3,7 L3,3 7,3 M10,3 L12,3 M15,3 L17,3 17,7 M17,10 L17,12 M17,15 L17,17 13,17 M10,17 L8,17 M5,17 L3,17 3,13 M3,10 L3,9"
                )
            },
            {
                "eyedropper",
                Geometry.Parse("M3,17 L4,13 12,5 16,9 8,17 Z M10,3 L18,11 M13,5 L16,2 C18,0 21,3 19,5 L16,8")
            },
            { "brush", Geometry.Parse("M4,12 L13,3 17,7 8,16 3,17 Z M11,5 L15,9") },
            { "highlighter", Geometry.Parse("M4,11 L12,3 17,8 9,16 Z M5,12 L2,17 7,17 M2,19 L12,19") },
            { "eraser", Geometry.Parse("M3,11 L11,3 17,9 9,17 7,17 Z M7,7 L13,13 M11,17 L18,17") },
            { "text", Geometry.Parse("M3,6 L3,4 17,4 17,6 M10,4 L10,17 M7,17 L13,17") },
            { "line", Geometry.Parse("M3,17 L17,3") },
            { "rectangle", new RectangleGeometry(new Rect(3, 3, 14, 14), 1.5, 1.5) },
            { "ellipse", new EllipseGeometry(new Rect(2, 4, 16, 12)) },
            { "arrow", Geometry.Parse("M4,16 L16,4 M9,4 L16,4 16,11") },
            {
                "capture",
                Combine(
                    Geometry.Parse(
                        "M7,3 L4,3 C3,3 3,3 3,4 L3,7 M13,3 L16,3 C17,3 17,3 17,4 L17,7 M3,13 L3,16 C3,17 3,17 4,17 L7,17 M13,17 L16,17 C17,17 17,17 17,16 L17,13"
                    ),
                    new EllipseGeometry(new Rect(8, 8, 4, 4))
                )
            },
            {
                "new",
                Geometry.Parse(
                    "M9,3 L4,3 C3,3 3,3 3,4 L3,16 C3,17 3,17 4,17 L16,17 C17,17 17,17 17,16 L17,11 M14,2 L14,8 M11,5 L17,5"
                )
            },
            {
                "insert",
                Combine(
                    Geometry.Parse("M9,3 L3,3 3,17 17,17 17,11 M4,14 L8,9 12,13 15,10 M14,2 L14,8 M11,5 L17,5"),
                    new EllipseGeometry(new Rect(5, 5, 1, 1))
                )
            },
            { "open", Geometry.Parse("M3,6 L3,4 8,4 10,6 17,6 17,8 M3,8 L18,8 15.5,16 2,16 Z") },
            { "paste", Geometry.Parse("M7,4 L4,4 4,17 16,17 16,4 13,4 M7,2 L13,2 13,6 7,6 Z M7,14 L9,10 13,14") },
            { "save-image", Geometry.Parse("M3,13 L3,17 17,17 17,13 M10,3 L10,13 M6,9 L10,13 14,9") },
            {
                "save-project",
                Geometry.Parse(
                    "M7,3 L16,3 C17,3 17,3 17,4 L17,13 M3,7 L12,7 C13,7 13,7 13,8 L13,17 3,17 Z M6,10 L10,10 M6,13 L10,13"
                )
            },
            { "settings", Geometry.Parse("M3,5 L17,5 M3,10 L17,10 M3,15 L17,15 M7,3 L7,7 M13,8 L13,12 M8,13 L8,17") },
            { "close", Geometry.Parse("M6,6 L14,14 M14,6 L6,14") },
            {
                "draw",
                Geometry.Parse("M10,10 L15,3 C16.5,1 19,3 17,5 L13,12 Z M10,11 C5,10 6,15 2.5,17 C8,18 11,15 11,13")
            },
            {
                "zoom-in",
                Combine(
                    new EllipseGeometry(new Rect(3, 3, 12, 12)),
                    Geometry.Parse("M13.5,13.5 L18,18 M6,9 L12,9 M9,6 L9,12")
                )
            },
            {
                "zoom-out",
                Combine(new EllipseGeometry(new Rect(3, 3, 12, 12)), Geometry.Parse("M13.5,13.5 L18,18 M6,9 L12,9"))
            },
            { "appearance", Combine(new EllipseGeometry(new Rect(2, 2, 16, 16)), Geometry.Parse("M10,2 L10,18")) },
            {
                "theme",
                Combine(
                    new EllipseGeometry(new Rect(3, 7, 6, 6)),
                    Geometry.Parse(
                        "M6,3 L6,4 M6,16 L6,17 M1,10 L0,10 M10,5 L11,4 M10,15 L11,16 M14,3 C11,8 13,13 18,13 C16,18 10,18 9,15 M14,3 C17,4 19,7 18,10"
                    )
                )
            },
            { "more", Geometry.Parse("M5,8 L10,13 15,8") },
            {
                "panel",
                Combine(new RectangleGeometry(new Rect(2, 3, 16, 14), 1.5, 1.5), Geometry.Parse("M12,3 L12,17"))
            },
            { "fit", Geometry.Parse("M7,3 L3,3 3,7 M13,3 L17,3 17,7 M3,13 L3,17 7,17 M17,13 L17,17 13,17") },
            {
                "document",
                Combine(
                    new RectangleGeometry(new Rect(4, 2, 12, 16), 1.5, 1.5),
                    Geometry.Parse("M7,7 L13,7 M7,11 L13,11")
                )
            },
        };

        static Geometry Combine(params Geometry[] parts)
        {
            GeometryGroup group = new GeometryGroup();
            foreach (Geometry part in parts)
                group.Children.Add(part);
            return group;
        }

        public static Control Create(string name, IBrush color, double size)
        {
            return new IconView(paths[name], color, name == "plus" || name == "minus" ? 2.5 : 1.5)
            {
                Width = size,
                Height = size,
                IsHitTestVisible = false,
            };
        }

        sealed class IconView : Control
        {
            readonly Geometry geometry;
            readonly Pen pen;

            internal IconView(Geometry geometry, IBrush color, double thickness)
            {
                this.geometry = geometry;
                pen = new Pen(color, thickness, null, PenLineCap.Round, PenLineJoin.Round);
            }

            public override void Render(DrawingContext dc)
            {
                base.Render(dc);
                double scale = Math.Min(Bounds.Width, Bounds.Height) / 20;
                using (
                    dc.PushTransform(
                        Matrix.CreateTranslation((Bounds.Width - 20 * scale) / 2, (Bounds.Height - 20 * scale) / 2)
                    )
                )
                using (dc.PushTransform(Matrix.CreateScale(scale, scale)))
                    dc.DrawGeometry(null, pen, geometry);
            }
        }
    }
}
