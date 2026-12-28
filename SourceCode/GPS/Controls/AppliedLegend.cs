using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgLibrary.RateMap;

namespace AgOpenGPS.Controls
{
    /// <summary>The colours of the rates applied, at the bottom of the map. A touch opens the summary.</summary>
    public sealed class AppliedLegend : Control
    {
        private const int Top0 = 30;
        private AppliedMap.Scale scale;
        private int ddi;
        private string product = "";

        public AppliedLegend()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Size = new Size(360, 46);
            BackColor = Color.FromArgb(40, 40, 40);
            TabStop = false;
        }

        /// <param name="ofProduct">"": the implement has only one.</param>
        public void Set(AppliedMap.Scale s, int ofDdi, string ofProduct)
        {
            if (ofProduct == product && s.Low == scale.Low && s.Step == scale.Step && s.Count == scale.Count && ofDdi == ddi) return;
            scale = s; ddi = ofDdi; product = ofProduct;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var font = new Font("Tahoma", 10F, FontStyle.Bold))
            using (var centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var left = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
            {
                if (product != "")
                {
                    //a touch opens the choice
                    g.DrawString("▲  " + product, font, Brushes.White, new RectangleF(8, 0, Width - 12, Top0), left);
                    g.TranslateTransform(0, Top0);
                }
                if (scale.Count == 0) return;
                const int unit = 80;
                g.DrawString(LiveRates.Unit(ddi), font, Brushes.White, new RectangleF(0, 0, unit, 46), centre);
                float w = (Width - unit - 4f) / scale.Count;
                string format = scale.Step >= 1 ? "0" : scale.Step >= 0.1 ? "0.0" : "0.00";
                for (int i = 0; i < scale.Count; i++)
                {
                    using (var b = new SolidBrush(CAppliedMap.ColourOf(scale, i))) g.FillRectangle(b, unit + i * w, 4, w - 2, 18);
                    string text = (scale.Low + i * scale.Step).ToString(format, CultureInfo.CurrentCulture);
                    g.DrawString(text, font, Brushes.White, new RectangleF(unit + i * w, 23, w, 20), centre);
                }
            }
        }
    }
}
