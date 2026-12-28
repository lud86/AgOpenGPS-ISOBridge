using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgLibrary.RateMap;

namespace AgOpenGPS.Forms.Isobus
{
    /// <summary>What was applied on this field with the ISOBUS implement: area, quantity, mean rate.</summary>
    public sealed class FormApplied : Form
    {
        private readonly FormGPS mf;
        private readonly Label lblTool, lblTotals, lblSaid;
        private readonly FlowLayoutPanel choice;
        private string choiceShown = "";

        public FormApplied(FormGPS _f)
        {
            mf = _f;
            Text = "Carte d'application";
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(500, 330);
            Font = new Font("Tahoma", 13F);
            BackColor = Color.WhiteSmoke;
            lblTool = new Label { Location = new Point(14, 10), Size = new Size(472, 28), Font = new Font("Tahoma", 15F, FontStyle.Bold), AutoEllipsis = true };
            lblTotals = new Label { Location = new Point(14, 44), Size = new Size(472, 130) };
            lblSaid = new Label { Location = new Point(14, 176), Size = new Size(472, 74), ForeColor = Color.DarkGreen };
            Button btnExport = MakeButton("Exporter", 14), btnNew = MakeButton("Nouvelle application", 176), btnClose = MakeButton("Fermer", 338);
            btnExport.Click += (s, e) => lblSaid.Text = mf.appliedMap.Export(out string path)
                ? (mf.appliedMap.Map.Totals().Select(t => t.Product).Distinct().Count() > 1 ? "Un fichier par doseur : " + Path.GetFileName(path) + " - ....shp, dans" : "Fichier : " + Path.GetFileName(path) + ".shp, dans").TrimEnd() + " le dossier du champ, « " + AppliedMap.Folder + " »" : "Rien à exporter, ou écriture impossible.";
            btnNew.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "Ranger cette carte sous sa date et en commencer une autre ?\r\nLa surface travaillée d'AgOpenGPS ne change pas.", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                mf.appliedMap.PutAway();
                ShowTotals();
                lblSaid.Text = "Rangée dans le dossier du champ, « " + AppliedMap.Folder + " ».";
            };
            btnClose.Click += (s, e) => Close();
            choice = new FlowLayoutPanel { Location = new Point(12, 44), Size = new Size(476, 0), Visible = false };
            Controls.AddRange(new Control[] { choice, lblTool, lblTotals, lblSaid, btnExport, btnNew, btnClose });
            var timer = new Timer { Interval = 2000 };
            timer.Tick += (s, e) => ShowTotals();
            Disposed += (s, e) => timer.Dispose();
            timer.Start();
            ShowTotals();
        }

        private static Button MakeButton(string text, int left) =>
            new Button { Text = text, Location = new Point(left, 256), Size = new Size(150, 60), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };

        //several products over each other: which one is on the map. The rest of the page makes room.
        private void ShowChoice()
        {
            var products = mf.appliedMap.Products;
            string now = string.Join("|", products) + "|" + mf.appliedMap.Product;
            if (now == choiceShown) return;
            choiceShown = now;
            foreach (Control c in choice.Controls.Cast<Control>().ToList()) c.Dispose();
            int height = 0;
            if (products.Count > 1)
            {
                choice.Controls.Add(new Label { Text = "Affiché sur la carte :", Size = new Size(460, 26), Margin = new Padding(2) });
                foreach (string p in products)
                {
                    var b = new Button { Text = p, Size = new Size(230, 52), Margin = new Padding(3), FlatStyle = FlatStyle.Flat, AutoEllipsis = true, BackColor = p == mf.appliedMap.Product ? Color.DarkOrange : Color.Gainsboro };
                    b.Click += (s, e) => { mf.appliedMap.Choose(p); ShowTotals(); };
                    choice.Controls.Add(b);
                }
                height = 32 + (products.Count + 1) / 2 * 58;
            }
            int by = height - choice.Height;
            choice.Height = height;
            choice.Visible = height > 0;
            foreach (Control c in Controls) if (c != choice && c != lblTool) c.Top += by;
            ClientSize = new Size(ClientSize.Width, ClientSize.Height + by);
        }

        private void ShowTotals()
        {
            ShowChoice();
            AppliedMap map = mf.appliedMap.Map;
            lblTool.Text = mf.appliedMap.Tool ?? "";
            if (map == null || !map.Strips.Any(x => x.Product == mf.appliedMap.Product)) { lblTotals.Text = "Rien d'enregistré pour l'instant."; return; }
            CultureInfo c = CultureInfo.CurrentCulture;
            lblTotals.Text = string.Join("\r\n\r\n", map.Totals().Where(t => t.Product == mf.appliedMap.Product).Select(t =>
                $"Surface : {t.Area.ToString("N2", c)} ha\r\nQuantité : {(t.Ddi == 7 && t.Quantity >= 10000 ? (t.Quantity / 1000).ToString("N2", c) + " t" : t.Quantity.ToString("N0", c) + (t.Ddi == 2 ? " L" : t.Ddi == 7 ? " kg" : " grains"))}\r\nDose moyenne : {t.Mean.ToString("N1", c)} {LiveRates.Unit(t.Ddi)}"))
                + "\r\nDébut : " + map.Strips.First(x => x.Product == mf.appliedMap.Product).Time.ToLocalTime().ToString("g", c);
        }
    }
}
