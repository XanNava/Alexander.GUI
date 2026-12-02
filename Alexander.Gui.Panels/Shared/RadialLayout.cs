using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alexander.UI
{
    /// <summary>
    /// Radial ("fan") layout math for placing UI elements evenly around a center point.
    /// Ported from the Desmos LineFan / DotFan / color-lookup setup.
    ///
    /// Angle convention (same as the Desmos graph):
    ///   0° points straight up, angles increase clockwise (90° = right, 180° = down, 270° = left).
    ///
    /// Coordinate systems:
    ///   yDown = false  -> Y grows upward (Desmos, Unity world/RectTransform anchoredPosition).
    ///   yDown = true   -> Y grows downward (WPF, WinForms, Avalonia, most screen-space UI).
    /// </summary>
    public static class RadialLayout
    {
        private const float DegToRad = MathF.PI / 180f;

        // ---------------------------------------------------------------------
        // Angles
        // Desmos: A_ngles = a_ngleoffset + 360 / l_inecount * [0 ... l_inecount - 1]
        // ---------------------------------------------------------------------

        /// <summary>
        /// Returns <paramref name="count"/> angles (degrees) spaced evenly around 360°,
        /// rotated by <paramref name="angleOffsetDegrees"/>.
        /// </summary>
        public static float[] GetAngles(int count, float angleOffsetDegrees = 0f)
        {
            if (count < 1) return Array.Empty<float>();

            var angles = new float[count];
            float step = 360f / count;
            for (int i = 0; i < count; i++)
                angles[i] = angleOffsetDegrees + step * i;
            return angles;
        }

        // ---------------------------------------------------------------------
        // Single point
        // Desmos: (l_ength * sin(angle), l_ength * cos(angle))
        // ---------------------------------------------------------------------

        /// <summary>
        /// Point at <paramref name="radius"/> from <paramref name="center"/>, at an angle
        /// measured clockwise from vertical.
        /// </summary>
        public static Vector2 PointAtAngle(Vector2 center, float radius, float angleDegrees, bool yDown = false)
        {
            float rad = angleDegrees * DegToRad;
            float dx = radius * MathF.Sin(rad);
            float dy = radius * MathF.Cos(rad);
            return new Vector2(center.X + dx, yDown ? center.Y - dy : center.Y + dy);
        }

        // ---------------------------------------------------------------------
        // DotFan: one position per item, at the end of each fan line
        // ---------------------------------------------------------------------

        /// <summary>
        /// Center positions for <paramref name="count"/> elements arranged evenly in a circle.
        /// </summary>
        public static Vector2[] GetPositions(Vector2 center, float radius, int count,
                                             float angleOffsetDegrees = 0f, bool yDown = false)
        {
            float[] angles = GetAngles(count, angleOffsetDegrees);
            var positions = new Vector2[angles.Length];
            for (int i = 0; i < angles.Length; i++)
                positions[i] = PointAtAngle(center, radius, angles[i], yDown);
            return positions;
        }

        // ---------------------------------------------------------------------
        // LineFan: start (center) and end point for each spoke
        // Desmos: (l_ength * t * sin(A), l_ength * t * cos(A)),  0 <= t <= 1
        // ---------------------------------------------------------------------

        /// <summary>
        /// Start/end points for <paramref name="count"/> spokes radiating from <paramref name="center"/>.
        /// </summary>
        public static (Vector2 Start, Vector2 End)[] GetLines(Vector2 center, float length, int count,
                                                             float angleOffsetDegrees = 0f, bool yDown = false)
        {
            Vector2[] ends = GetPositions(center, length, count, angleOffsetDegrees, yDown);
            var lines = new (Vector2 Start, Vector2 End)[ends.Length];
            for (int i = 0; i < ends.Length; i++)
                lines[i] = (center, ends[i]);
            return lines;
        }

        /// <summary>
        /// A point part-way along a spoke. <paramref name="t"/> = 0 is the center, 1 is the end.
        /// </summary>
        public static Vector2 PointAlongLine(Vector2 center, float length, float angleDegrees, float t, bool yDown = false)
            => PointAtAngle(center, length * t, angleDegrees, yDown);

        // ---------------------------------------------------------------------
        // Colors
        // ---------------------------------------------------------------------

        /// <summary>
        /// Wrapping color lookup (DotFan).
        /// Desmos: F_ancolors = C_olors[mod([0 ... count-1] + s_hift, length(C_olors)) + 1]
        /// Item i gets palette[(i + shift) mod palette.Count]; the palette repeats forever.
        /// </summary>
        public static T[] GetWrappedColors<T>(IReadOnlyList<T> palette, int count, int shift = 0)
        {
            if (palette == null || palette.Count == 0)
                throw new ArgumentException("Palette must contain at least one color.", nameof(palette));
            if (count < 1) return Array.Empty<T>();

            var colors = new T[count];
            for (int i = 0; i < count; i++)
                colors[i] = palette[PositiveMod(i + shift, palette.Count)];
            return colors;
        }

        /// <summary>
        /// Position-or-default color lookup (Dot Generator).
        /// Desmos: { 1 <= x + s_hift <= length(C_olors) : C_olors[x + s_hift], D_efault }
        /// <paramref name="position"/> is 1-based, like Desmos lists. Out-of-range positions get
        /// <paramref name="fallback"/>.
        /// </summary>
        public static T GetColorOrDefault<T>(IReadOnlyList<T> palette, int position, int shift, T fallback)
        {
            int p = position + shift;
            return palette != null && p >= 1 && p <= palette.Count ? palette[p - 1] : fallback;
        }

        /// <summary>
        /// Builds a palette that repeats <paramref name="pattern"/> to <paramref name="length"/> entries.
        /// Desmos: [red, green, blue][mod([0 ... 20], 3) + 1]
        /// </summary>
        public static T[] RepeatPattern<T>(IReadOnlyList<T> pattern, int length)
        {
            if (pattern == null || pattern.Count == 0)
                throw new ArgumentException("Pattern must contain at least one entry.", nameof(pattern));
            if (length < 1) return Array.Empty<T>();

            var result = new T[length];
            for (int i = 0; i < length; i++)
                result[i] = pattern[i % pattern.Count];
            return result;
        }

        // ---------------------------------------------------------------------
        // UI helpers
        // ---------------------------------------------------------------------

        /// <summary>
        /// Converts a center position to a top-left position for an element of the given size,
        /// for frameworks that place elements by their top-left corner (Canvas.Left/Top, etc.).
        /// </summary>
        public static Vector2 CenterToTopLeft(Vector2 center, Vector2 elementSize)
            => center - elementSize / 2f;

        /// <summary>
        /// Rotation (degrees, clockwise) that makes an element "point outward" along its spoke.
        /// Use the negative of this for frameworks where positive rotation is counter-clockwise (Unity).
        /// </summary>
        public static float OutwardRotation(float angleDegrees) => PositiveMod(angleDegrees, 360f);

        // Desmos mod() is always non-negative; C#'s % is not, so these keep the same behaviour.
        private static int PositiveMod(int a, int m)
        {
            int r = a % m;
            return r < 0 ? r + m : r;
        }

        private static float PositiveMod(float a, float m)
        {
            float r = a % m;
            return r < 0 ? r + m : r;
        }
    }
}

/*
Example (WPF / Avalonia style, Y down):

    var center = new Vector2(300, 300);
    var buttons = new[] { btnA, btnB, btnC, btnD, btnE, btnF };
    var size = new Vector2(48, 48);

    Vector2[] spots = RadialLayout.GetPositions(center, radius: 120, count: buttons.Length,
                                                angleOffsetDegrees: 0, yDown: true);
    var palette = new[] { Colors.Red, Colors.Lime, Colors.Blue };
    var colors  = RadialLayout.GetWrappedColors(palette, buttons.Length, shift: 1);

    for (int i = 0; i < buttons.Length; i++)
    {
        Vector2 topLeft = RadialLayout.CenterToTopLeft(spots[i], size);
        Canvas.SetLeft(buttons[i], topLeft.X);
        Canvas.SetTop(buttons[i], topLeft.Y);
        buttons[i].Background = new SolidColorBrush(colors[i]);
    }

Example (Unity, Y up):

    Vector2[] spots = RadialLayout.GetPositions(System.Numerics.Vector2.Zero, 150f, items.Length, offset);
    for (int i = 0; i < items.Length; i++)
        items[i].anchoredPosition = new UnityEngine.Vector2(spots[i].X, spots[i].Y);
*/
