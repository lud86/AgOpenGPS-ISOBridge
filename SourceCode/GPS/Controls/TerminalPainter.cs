using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.Controls
{
    /// <summary>
    /// Paints the virtual terminal's draw lists: no ISOBUS knowledge, the items in order. After SharpIsoTerm's reference
    /// painter (painter/vtpaint.js, MIT).
    /// </summary>
    public sealed class TerminalPainter : IDisposable
    {
        private readonly Dictionary<uint, Bitmap> images = new Dictionary<uint, Bitmap>();
        private readonly FontFamily family;

        public TerminalPainter()
        {
            family = FontFamily.Families.FirstOrDefault(f => f.Name == "Consolas") ?? FontFamily.GenericMonospace;
        }

        //the edge pixels again around each picture: smoothing looks beyond the edge, which would fade into the background
        private const int Rim = 2;

        public void AddImage(uint id, int width, int height, byte[] rgba)
        {
            if (width < 1 || height < 1 || rgba.Length < width * height * 4) return;
            int across = width + 2 * Rim, down = height + 2 * Rim;
            var bgra = new byte[across * down * 4];
            for (int y = 0, i = 0; y < down; y++)
            {
                int row = Math.Max(0, Math.Min(height - 1, y - Rim)) * width;
                for (int x = 0; x < across; x++, i += 4)
                {
                    int from = (row + Math.Max(0, Math.Min(width - 1, x - Rim))) * 4;
                    bgra[i] = rgba[from + 2]; bgra[i + 1] = rgba[from + 1]; bgra[i + 2] = rgba[from]; bgra[i + 3] = rgba[from + 3];
                }
            }
            var bitmap = new Bitmap(across, down, PixelFormat.Format32bppArgb);
            BitmapData bits = bitmap.LockBits(new Rectangle(0, 0, across, down), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            for (int y = 0; y < down; y++) Marshal.Copy(bgra, y * across * 4, bits.Scan0 + y * bits.Stride, across * 4);
            bitmap.UnlockBits(bits);
            if (images.TryGetValue(id, out Bitmap had)) had.Dispose();
            images[id] = bitmap;
        }

        /// <summary>The items of a w x h area, scaled into a place on the screen.</summary>
        public void Paint(Graphics g, RectangleF place, float w, float h, string background, JToken items)
        {
            if (w <= 0 || h <= 0) return;
            GraphicsState state = g.Save();
            using (var b = new SolidBrush(ColorOf(background, Color.Black))) g.FillRectangle(b, place);
            g.IntersectClip(place);
            g.TranslateTransform(place.X, place.Y);
            g.ScaleTransform(place.Width / w, place.Height / h);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            var clips = new Stack<GraphicsState>();
            if (items != null)
            {
                foreach (JToken it in items) Item(g, it, clips);
            }
            g.Restore(state);
        }

        /// <summary>The topmost touchable item at a point of the mask, or null.</summary>
        public static JToken Hit(JToken items, float x, float y) => items?.LastOrDefault(it => (string)it["t"] == "hit"
            && x >= F(it, "x") && x < F(it, "x") + F(it, "w") && y >= F(it, "y") && y < F(it, "y") + F(it, "h"));

        private static float F(JToken it, string name) => (float?)it[name] ?? 0;
        private static int I(JToken it, string name) => (int?)it[name] ?? 0;
        private static RectangleF Box(JToken it) => new RectangleF(F(it, "x"), F(it, "y"), F(it, "w"), F(it, "h"));

        public static Color ColorOf(string s, Color otherwise)
        {
            return s != null && s.Length == 7 && int.TryParse(s.Substring(1), System.Globalization.NumberStyles.HexNumber, null, out int rgb)
                ? Color.FromArgb(255, rgb >> 16 & 255, rgb >> 8 & 255, rgb & 255) : otherwise;
        }

        private static Pen PenOf(JToken it)
        {
            float width = F(it, "lw");
            var line = (string)it["line"];
            if (line == null || width <= 0) return null;
            var pen = new Pen(ColorOf(line, Color.Black), width);
            if (it["dash"] != null) Dash(pen, (int)it["dash"], width);
            return pen;
        }

        // The 16 pixel line art pattern, most significant bit first. A pen's pattern starts with a drawn run: turned round
        // to the first of them, and moved back by that much.
        private static void Dash(Pen pen, int pattern, float width)
        {
            bool Bit(int i) => (pattern >> (15 - i & 15) & 1) != 0;
            int start = Enumerable.Range(0, 16).FirstOrDefault(i => Bit(i) && !Bit(i + 15));
            if ((pattern & 0xFFFF) == 0xFFFF) return;
            if ((pattern & 0xFFFF) == 0) { pen.Color = Color.Transparent; return; }
            var runs = new List<float>();
            for (int i = 0, run = 1; i < 16; i++, run++)
            {
                if (i < 15 && Bit(start + i) == Bit(start + i + 1)) continue;
                runs.Add(run / width);
                run = 0;
            }
            pen.DashPattern = runs.ToArray();
            pen.DashOffset = start == 0 ? 0 : (16 - start) / width;
        }

        private Brush FillOf(JToken it)
        {
            if (it["pat"] != null) return images.TryGetValue((uint)it["pat"], out Bitmap pattern) ? new TextureBrush(pattern, WrapMode.Tile, new RectangleF(Rim, Rim, pattern.Width - 2 * Rim, pattern.Height - 2 * Rim)) : null;
            var fill = (string)it["fill"];
            return fill == null ? null : new SolidBrush(ColorOf(fill, Color.Black));
        }

        private void Item(Graphics g, JToken it, Stack<GraphicsState> clips)
        {
            RectangleF r = Box(it);
            switch ((string)it["t"])
            {
                case "clip":
                    clips.Push(g.Save());
                    g.IntersectClip(r);
                    break;

                case "unclip":
                    if (clips.Count > 0) g.Restore(clips.Pop());
                    break;

                case "rect":
                    using (Brush fill = FillOf(it)) if (fill != null) g.FillRectangle(fill, r);
                    using (Pen pen = PenOf(it))
                    {
                        if (pen == null) break;
                        //the line lies inside the rectangle
                        float half = pen.Width / 2, x0 = r.X + half, y0 = r.Y + half, x1 = r.Right - half, y1 = r.Bottom - half;
                        int sides = (int?)it["sides"] ?? 15;
                        if (sides == 15 && x1 > x0 && y1 > y0) { g.DrawRectangle(pen, x0, y0, x1 - x0, y1 - y0); break; }
                        if ((sides & 1) != 0) g.DrawLine(pen, r.X, y0, r.Right, y0);
                        if ((sides & 2) != 0) g.DrawLine(pen, x1, r.Y, x1, r.Bottom);
                        if ((sides & 4) != 0) g.DrawLine(pen, r.X, y1, r.Right, y1);
                        if ((sides & 8) != 0) g.DrawLine(pen, x0, r.Y, x0, r.Bottom);
                    }
                    break;

                case "line":
                    using (Pen pen = PenOf(it)) if (pen != null) g.DrawLine(pen, F(it, "x1"), F(it, "y1"), F(it, "x2"), F(it, "y2"));
                    break;

                case "ellipse":
                    Ellipse(g, it, r);
                    break;

                case "poly":
                    PointF[] points = Points(it["pts"]);
                    if (points.Length < 2) break;
                    bool closed = (bool?)it["closed"] ?? false;
                    if (closed && points.Length > 2) using (Brush fill = FillOf(it)) if (fill != null) g.FillPolygon(fill, points, FillMode.Alternate);
                    using (Pen pen = PenOf(it))
                    {
                        if (pen == null) break;
                        if (closed && points.Length > 2) g.DrawPolygon(pen, points); else g.DrawLines(pen, points);
                    }
                    break;

                case "text":
                    Text(g, it, r);
                    break;

                case "image":
                    if (!images.TryGetValue((uint)it["img"], out Bitmap image)) break;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, r, new RectangleF(Rim, Rim, image.Width - 2 * Rim, image.Height - 2 * Rim), GraphicsUnit.Pixel);
                    break;

                case "hit":
                    if (!((bool?)it["on"] ?? true)) using (var veil = new SolidBrush(Color.FromArgb(128, 128, 128, 128))) g.FillRectangle(veil, r);
                    if ((bool?)it["sel"] ?? false)
                    {
                        //the focus: solid while the field is open
                        using (var pen = new Pen(Color.DarkOrange, 2))
                        {
                            if (!((bool?)it["open"] ?? false)) pen.DashPattern = new[] { 2f, 1.5f };
                            g.DrawRectangle(pen, r.X + 1, r.Y + 1, Math.Max(1, r.Width - 2), Math.Max(1, r.Height - 2));
                        }
                    }
                    break;

                case "box": //something the engine doesn't draw
                    using (var pen = new Pen(Color.Magenta, 1) { DashPattern = new[] { 4f, 3f } }) g.DrawRectangle(pen, r.X + 0.5f, r.Y + 0.5f, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
                    break;
            }
        }

        private static PointF[] Points(JToken list)
        {
            float[] v = list?.Select(p => (float)p).ToArray() ?? new float[0];
            return Enumerable.Range(0, v.Length / 2).Select(i => new PointF(v[2 * i], v[2 * i + 1])).ToArray();
        }

        private void Ellipse(Graphics g, JToken it, RectangleF r)
        {
            float half = F(it, "lw") / 2;
            r.Inflate(-half, -half);
            if (r.Width <= 0 || r.Height <= 0) return;
            int kind = I(it, "kind"); //0 whole, 1 an open arc, 2 a segment, 3 a section
            float a0 = F(it, "a0"), a1 = F(it, "a1");
            using (var path = new GraphicsPath())
            {
                if (kind == 0 || a0 == a1) path.AddEllipse(r);
                else
                {
                    //anticlockwise from 3 o'clock; GDI+ goes clockwise
                    float sweep = ((a1 - a0) % 360 + 360) % 360;
                    if (kind == 3) path.AddPie(r.X, r.Y, r.Width, r.Height, -a0, -sweep); else path.AddArc(r, -a0, -sweep);
                    if (kind == 2) path.CloseFigure();
                }
                if (kind != 1) using (Brush fill = FillOf(it)) if (fill != null) g.FillPath(fill, path);
                using (Pen pen = PenOf(it)) if (pen != null) g.DrawPath(pen, path);
            }
        }

        //text in a box of fixed cells: a monospace face stretched to the cell
        private void Text(Graphics g, JToken it, RectangleF r)
        {
            int style = I(it, "style"), hj = I(it, "hj"), vj = I(it, "vj");
            Color? back = it["bg"] == null ? (Color?)null : ColorOf((string)it["bg"], Color.Black);
            Color color = ColorOf((string)it["c"], Color.Black);
            if ((style & 16) != 0 && back != null) { Color was = color; color = back.Value; back = was; } //inverted
            if (back != null) using (var b = new SolidBrush(back.Value)) g.FillRectangle(b, r);
            float fw = Math.Max(1, F(it, "fw")), fh = Math.Max(1, F(it, "fh"));
            List<string> lines = Lines((string)it["s"] ?? "", (bool?)it["wrap"] ?? false, Math.Max(1, (int)(r.Width / fw)));
            lines = lines.Take(Math.Max(1, (int)(r.Height / fh))).ToList();
            float total = lines.Count * fh;
            float y = vj == 1 ? r.Y + (r.Height - total) / 2 : vj == 2 ? r.Bottom - total : r.Y;

            GraphicsState outer = g.Save();
            g.IntersectClip(r);
            FontStyle face = ((style & 1) != 0 ? FontStyle.Bold : 0) | ((style & 8) != 0 ? FontStyle.Italic : 0);
            using (var font = new Font(family, fh, face, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(color, Math.Max(1, fh / 12)))
            using (var format = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces })
            {
                float ascent = fh * family.GetCellAscent(face) / family.GetEmHeight(face);
                float advance = g.MeasureString("MMMMMMMMMM", font, PointF.Empty, format).Width / 10;
                if (advance <= 0) advance = fh * 0.55f;
                foreach (string line in lines)
                {
                    float width = line.Length * fw;
                    float x = hj == 1 ? r.X + (r.Width - width) / 2 : hj == 2 ? r.Right - width : r.X;
                    GraphicsState inner = g.Save();
                    g.TranslateTransform(x, y + fh * 0.8f - ascent);
                    g.ScaleTransform(fw / advance, 1);
                    g.DrawString(line, font, brush, 0, 0, format);
                    g.Restore(inner);
                    if ((style & 4) != 0) g.DrawLine(pen, x, y + fh - 1, x + width, y + fh - 1);
                    if ((style & 2) != 0) g.DrawLine(pen, x, y + fh / 2, x + width, y + fh / 2);
                    y += fh;
                }
            }
            g.Restore(outer);
        }

        private static List<string> Lines(string text, bool wrap, int perLine)
        {
            var lines = new List<string>();
            foreach (string part in text.Replace("\r\n", "\n").Split('\n', '\r'))
            {
                string rest = part;
                while (wrap && rest.Length > perLine)
                {
                    int cut = rest.LastIndexOf(' ', perLine);
                    if (cut <= 0) cut = perLine;
                    lines.Add(rest.Substring(0, cut));
                    rest = rest.Substring(cut);
                    if (rest.StartsWith(" ")) rest = rest.Substring(1);
                }
                lines.Add(rest);
            }
            return lines;
        }

        public void Dispose()
        {
            foreach (Bitmap b in images.Values) b.Dispose();
            images.Clear();
            family.Dispose();
        }
    }
}
