using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AgLibrary.Logging;
using AgLibrary.RateMap;
using AgOpenGPS.Core.DrawLib;
using AgOpenGPS.Core.Models;
using AgOpenGPS.Forms.Isobus;
using OpenTK.Graphics.OpenGL;

namespace AgOpenGPS
{
    /// <summary>
    /// Variable rate from prescription maps: joins <see cref="RateMapService"/> to the field, the position and
    /// AOG-TaskController (through AgIO), and draws the map of the doser chosen under the worked area.
    /// The dose is that of the ground the implement works: for a spreader, where the middle of its pattern lands.
    /// Threads: the window's; a map's picture is painted on the pool.
    /// </summary>
    public sealed class CRateMap : IDisposable
    {
        //low to high; colours that stay apart, by day and by night and under the worked area
        internal static readonly Color[] Colours =
        {
            Color.FromArgb(0xd7, 0x30, 0x27), Color.FromArgb(0xfc, 0x8d, 0x59), Color.FromArgb(0xfe, 0xe0, 0x8b), Color.FromArgb(0xd9, 0xef, 0x8b),
            Color.FromArgb(0x67, 0xa9, 0xcf), Color.FromArgb(0x21, 0x66, 0xac), Color.FromArgb(0x5e, 0x3c, 0x99),
        };

        public sealed class Step { public double Min, Max; public Color Colour; }

        private readonly FormGPS mf;
        private LocalPlane plane;
        private Func<double, double, (double E, double N)> toField;
        private FormRateMap form;
        private int ticks;

        //the picture of the map shown
        private int shownVersion = -1;
        private Bitmap painted;
        private RectangleF paintedOn;
        private Texture2D texture;
        private Bitmap textureOf;

        public CRateMap(FormGPS _f)
        {
            mf = _f;
            Service = new RateMapService(message => mf.SendPgnToLoop(message), () => mf.isobusTool.Service != null && mf.isobusTool.Service.Link != "off");
        }

        public RateMapService Service { get; }

        /// <summary>A prescription map lies under the worked area.</summary>
        public bool IsPictured => painted != null;

        /// <summary>The doser whose map is drawn: the one chosen on the page.</summary>
        public string Shown { get; set; } = "";

        /// <summary>A doser chosen on the page; where several work the same ground, the rate applied shows for the same one.</summary>
        public void Choose(RateMapService.DoserState doser)
        {
            Shown = doser.Key;
            mf.appliedMap.Choose(doser);
        }

        public void Heard(byte[] data) => Service.Heard(data);

        /// <summary>Every 125 ms.</summary>
        public void Tick()
        {
            bool isOpen = mf.isJobStarted && !string.IsNullOrEmpty(mf.currentFieldDirectory);
            if (isOpen && plane != mf.AppModel.LocalPlane)
            {
                LocalPlane p = plane = mf.AppModel.LocalPlane;
                toField = (lat, lon) => { GeoCoord c = p.ConvertWgs84ToGeoCoord(new Wgs84(lat, lon)); return (c.Easting, c.Northing); };
            }
            if (isOpen) Service.SetField(Path.Combine(RegistrySettings.fieldsDirectory, mf.currentFieldDirectory), toField);
            else Service.SetField(null, null);

            //the watchdog counts since the last position
            vec2 at = mf.isobusTool.WorkingPoint;
            Service.SetPosition(mf.isGPSPositionInitialized && mf.sentenceCounter < 10, at.easting, at.northing);
            Service.Tick();

            if (++ticks % 4 != 0) return;
            List<RateMapService.DoserState> dosers = Service.State();
            mf.ShowRateButton(dosers.Count > 0 || form != null && !form.IsDisposed, dosers.Any(d => d.On));
            RateMapService.DoserState shown = dosers.FirstOrDefault(d => d.Key == Shown) ?? dosers.FirstOrDefault(d => d.On) ?? dosers.FirstOrDefault(d => d.Map != null);
            Picture(shown);
        }

        public void ShowForm()
        {
            if (form != null && !form.IsDisposed) { form.Close(); return; }
            form = new FormRateMap(this);
            form.Show(mf);
        }

        #region The map under the worked area

        /// <summary>Up to seven values: a colour each. More: seven equal steps.</summary>
        public static List<Step> StepsOf(PlacedRateMap map, int column)
        {
            double[] values = map.Data.Zones.Select(z => z.Values[column]).Where(v => v != null).Select(v => v.Value).Distinct().OrderBy(v => v).ToArray();
            if (values.Length == 0) return new List<Step>();
            if (values.Length <= Colours.Length)
                return values.Select((v, i) => new Step { Min = v, Max = v, Colour = Colours[values.Length == 1 ? 3 : (int)Math.Round(i * (Colours.Length - 1.0) / (values.Length - 1))] }).ToList();
            double low = values[0], step = (values[values.Length - 1] - low) / Colours.Length;
            return Colours.Select((c, i) => new Step { Min = low + i * step, Max = low + (i + 1) * step, Colour = c }).ToList();
        }

        private void Picture(RateMapService.DoserState d)
        {
            int version = d?.Map == null ? -1 : d.Version;
            if (version == shownVersion) return;
            shownVersion = version;
            painted = null;
            if (version < 0) return;
            PlacedRateMap map = d.Map;
            int column = d.Column;
            Task.Run(() =>
            {
                try
                {
                    Bitmap b = Paint(map, column, out RectangleF on);
                    mf.BeginInvoke((Action)(() => { if (shownVersion == version) { painted = b; paintedOn = on; } }));
                }
                catch (Exception e) when (e is InvalidOperationException || e is ArgumentException || e is OutOfMemoryException) { Log.EventWriter("Rate map: " + e.Message); }
            });
        }

        //once into a picture that is laid on the ground: the number of zones costs nothing afterwards
        private static Bitmap Paint(PlacedRateMap map, int column, out RectangleF on)
        {
            double e0 = double.MaxValue, n0 = double.MaxValue, e1 = double.MinValue, n1 = double.MinValue;
            int count = map.Data.Zones.Count;
            for (int z = 0; z < count; z++)
            {
                foreach (double[] r in map.Rings(z))
                {
                    for (int i = 0; i + 1 < r.Length; i += 2)
                    {
                        e0 = Math.Min(e0, r[i]); e1 = Math.Max(e1, r[i]); n0 = Math.Min(n0, r[i + 1]); n1 = Math.Max(n1, r[i + 1]);
                    }
                }
            }
            double w = Math.Max(1, e1 - e0), h = Math.Max(1, n1 - n0), k = Math.Min(8, 2048 / Math.Max(w, h));
            on = new RectangleF((float)e0, (float)n0, (float)w, (float)h);
            var b = new Bitmap(Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
            double kx = b.Width / w, ky = b.Height / h;
            List<Step> steps = StepsOf(map, column);
            using (Graphics g = Graphics.FromImage(b))
            using (var line = new Pen(Color.FromArgb(150, 0, 0, 0), 1))
            {
                for (int z = 0; z < count; z++)
                {
                    using (var path = new GraphicsPath(FillMode.Alternate))
                    {
                        foreach (double[] r in map.Rings(z))
                        {
                            if (r.Length < 6) continue;
                            path.AddPolygon(Enumerable.Range(0, r.Length / 2).Select(i => new PointF((float)((r[2 * i] - e0) * kx), (float)((n1 - r[2 * i + 1]) * ky))).ToArray());
                        }
                        if (map.Data.Zones[z].Values[column] is double v)
                        {
                            using (var fill = new SolidBrush(Color.FromArgb(150, (steps.FirstOrDefault(s => v <= s.Max + 1e-9) ?? steps[steps.Count - 1]).Colour))) g.FillPath(fill, path);
                        }
                        g.DrawPath(line, path);
                    }
                }
            }
            return b;
        }

        /// <summary>From the map's own painting, on the ground.</summary>
        public void Draw()
        {
            if (painted != textureOf)
            {
                texture?.Dispose();
                texture = null;
                textureOf?.Dispose();
                textureOf = painted;
                if (painted != null) texture = new Texture2D(painted);
            }
            if (texture == null || !mf.isJobStarted) return;
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.Color4(1.0f, 1.0f, 1.0f, 1.0f);
            texture.Draw(new XyCoord(paintedOn.Left, paintedOn.Top + paintedOn.Height), new XyCoord(paintedOn.Right, paintedOn.Top));
            GL.Disable(EnableCap.Blend);
        }

        #endregion

        /// <summary>The dosers get their own rate back.</summary>
        public void Dispose() => Service.Dispose();
    }
}
