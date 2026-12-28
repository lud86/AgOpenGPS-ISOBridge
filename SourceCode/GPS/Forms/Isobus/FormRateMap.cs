using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using AgLibrary.RateMap;

namespace AgOpenGPS.Forms.Isobus
{
    /// <summary>Variable rate: for each doser of the implement its map, its settings, and its start and stop. The map stays
    /// in view beside it.</summary>
    public sealed class FormRateMap : Form
    {
        private static readonly Dictionary<string, string> Where = new Dictionary<string, string>
        {
            ["map"] = "valeur de la carte", ["last"] = "sans valeur ici : dernière dose", ["manual"] = "sans valeur ici : dose manuelle", ["zero"] = "sans valeur ici : zéro",
            ["default"] = "pas encore entré dans la carte : dose par défaut de l'outil", ["gps"] = "Pas de position GPS : aucune dose envoyée",
        };
        private static readonly string[] States =
        {
            "L'outil utilise sa propre dose", "En attente de l'outil...", "L'outil suit la carte", "L'outil a refusé la dose", "Liaison perdue : dose par défaut de l'outil",
            "Dose par défaut de l'outil", "L'outil garde sa propre dose", "L'outil n'a pas rendu la main sur la dose",
        };
        private static readonly Dictionary<string, string> Notices = new Dictionary<string, string>
        {
            ["gone"] = "Arrêté : l'outil n'est plus connecté.", ["other"] = "RateController est ouvert : ferme-le, un seul programme peut envoyer la dose.",
            ["nomap"] = "Importe d'abord une carte.", ["notool"] = "Ce doseur n'est pas connecté.", ["channels"] = "Cinq doseurs au maximum en même temps.",
            ["values"] = "Cette colonne ne contient pas de dose utilisable.", ["save"] = "La carte n'a pas pu être enregistrée dans le dossier du champ.",
            ["unreadable"] = "La carte enregistrée avec ce champ est illisible : importe-la à nouveau.",
            ["format"] = "Fichier non reconnu : .shp + .dbf + .prj, .zip ou GeoJSON.", ["dbf"] = "Le fichier .dbf manque à côté du .shp.",
            ["several"] = "Plusieurs cartes dans ces fichiers : choisis-en une seule.", ["polygons"] = "Cette carte ne contient pas de zones (polygones).",
            ["columns"] = "Aucune colonne de chiffres dans cette carte.", ["empty"] = "Cette carte est vide.",
            ["projection"] = "Système de coordonnées non reconnu. Exporte la carte en WGS84.", ["coordinates"] = "Les coordonnées ne correspondent pas au système indiqué.",
            ["damaged"] = "Fichier abîmé ou incomplet.", ["toolarge"] = "Cette carte est trop grande.", ["far"] = "Cette carte est à plus de 5 km du champ ouvert.",
            ["nofield"] = "Ouvre d'abord un champ.", ["on"] = "Arrête d'abord ce doseur.",
        };

        private readonly CRateMap map;
        private readonly FlowLayoutPanel tabs;
        private readonly Panel page, legend;
        private readonly Label lblMap, lblDose, lblState, lblNotice;
        private readonly Button btnImport, btnRemove, btnPercent, btnManual, btnStart, btnAgain;
        private readonly ComboBox cboxColumn, cboxUnit, cboxNoValue;
        private RateMapService.DoserState d;
        private string tabsShown = "", said = "";
        private bool isFilling, isReading;
        private int legendOf = -1;

        public FormRateMap(CRateMap map)
        {
            this.map = map;
            Text = "Modulation";
            Font = new Font("Tahoma", 12F);
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(470, 610);

            tabs = new FlowLayoutPanel { Location = new Point(6, 6), Size = new Size(458, 54), WrapContents = false, AutoScroll = true };
            page = new Panel { Location = new Point(0, 62), Size = new Size(470, 548) };
            lblMap = new Label { Location = new Point(10, 2), Size = new Size(450, 26), AutoEllipsis = true };
            btnImport = MakeButton("Importer une carte...", 10, 30, 300, 44);
            btnRemove = MakeButton("Retirer", 320, 30, 140, 44);
            legend = new Panel { Location = new Point(10, 80), Size = new Size(450, 40) };
            legend.Paint += PaintLegend;
            cboxColumn = MakeCombo("Colonne de la dose", 126);
            cboxUnit = MakeCombo("Unité de la carte", 166);
            btnPercent = MakeButton("", 220, 206, 240, 42);
            page.Controls.Add(MakeLabel("Pourcentage appliqué", 212));
            cboxNoValue = MakeCombo("Zones sans valeur", 254);
            cboxNoValue.Items.AddRange(new object[] { "Dernière dose", "Dose manuelle", "Zéro" });
            btnManual = MakeButton("", 220, 294, 240, 42);
            page.Controls.Add(MakeLabel("Dose manuelle", 300));
            lblDose = new Label { Location = new Point(10, 342), Size = new Size(450, 40), Font = new Font("Tahoma", 19F, FontStyle.Bold) };
            lblState = new Label { Location = new Point(10, 382), Size = new Size(450, 44) };
            lblNotice = new Label { Location = new Point(10, 426), Size = new Size(450, 44), ForeColor = Color.OrangeRed };
            btnStart = MakeButton("", 10, 478, 300, 60);
            btnStart.Font = new Font("Tahoma", 14F, FontStyle.Bold);
            btnAgain = MakeButton("Redemander", 320, 478, 140, 60);
            page.Controls.AddRange(new Control[] { lblMap, legend, lblDose, lblState, lblNotice });
            Controls.Add(tabs);
            Controls.Add(page);

            btnImport.Click += (s, e) => Import();
            btnRemove.Click += (s, e) => { if (Ask("Retirer la carte de ce doseur dans ce champ ?")) Do("remove"); };
            btnPercent.Click += (s, e) => Number(0, 200, d.Percent, "percent");
            btnManual.Click += (s, e) => Number(0, 100000, d.Manual, "manual");
            cboxColumn.SelectedIndexChanged += (s, e) => { if (!isFilling) Do("column", cboxColumn.SelectedIndex.ToString()); };
            cboxUnit.SelectedIndexChanged += (s, e) => { if (!isFilling) Do("unit", (string)cboxUnit.SelectedItem); };
            cboxNoValue.SelectedIndexChanged += (s, e) => { if (!isFilling) Do("noValue", ((NoValueDose)cboxNoValue.SelectedIndex).ToString()); };
            btnStart.Click += (s, e) => StartStop();
            btnAgain.Click += (s, e) => Do("ask");

            var timer = new Timer { Interval = 250, Enabled = true };
            timer.Tick += (s, e) => ShowState();
            FormClosed += (s, e) => timer.Dispose();
            Load += (s, e) => Location = new Point(Owner.Left + 90, Owner.Top + 60);
            ShowState();
        }

        private static Label MakeLabel(string text, int top) => new Label { Text = text, Location = new Point(10, top), Size = new Size(206, 28), TextAlign = ContentAlignment.MiddleLeft };

        private Button MakeButton(string text, int left, int top, int width, int height)
        {
            var b = new Button { Text = text, Location = new Point(left, top), Size = new Size(width, height), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
            page.Controls.Add(b);
            return b;
        }

        private ComboBox MakeCombo(string text, int top)
        {
            var c = new ComboBox { Location = new Point(220, top), Size = new Size(240, 34), DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Tahoma", 14F) };
            page.Controls.Add(MakeLabel(text, top + 4));
            page.Controls.Add(c);
            return c;
        }

        private static string Say(double? v) => v == null ? "-" : Math.Round(v.Value, Math.Abs(v.Value) >= 100 ? 1 : 2).ToString();

        private void ShowState()
        {
            List<RateMapService.DoserState> dosers = map.Service.State();
            d = dosers.FirstOrDefault(x => x.Key == map.Shown) ?? dosers.FirstOrDefault(x => x.On)
                ?? dosers.FirstOrDefault(x => x.Short == DoserNames.Both || x.Short == DoserNames.Whole) ?? dosers.FirstOrDefault();
            if (d != null) map.Shown = d.Key;
            ShowTabs(dosers);
            page.Enabled = d != null && !isReading;
            foreach (Control c in page.Controls) if (c != lblNotice && c != lblMap) c.Visible = d != null;
            if (d == null)
            {
                lblMap.Text = "Aucun doseur ISOBUS réglable";
                lblNotice.Text = map.Service.OtherSender ? Notices["other"] : "";
                return;
            }

            lblMap.Text = isReading ? "Lecture de la carte..." : d.Map != null ? $"{d.MapName} ({d.Zones} zones)" : map.Service.HasField ? "Aucune carte pour ce doseur dans ce champ" : "Ouvre un champ pour importer sa carte";
            btnImport.Enabled = !d.On && map.Service.HasField;
            btnRemove.Enabled = !d.On && d.Map != null;
            cboxColumn.Enabled = cboxUnit.Enabled = !d.On && d.Map != null;
            btnPercent.Enabled = cboxNoValue.Enabled = btnManual.Enabled = d.Map != null;
            isFilling = true;
            Fill(cboxColumn, d.Columns, d.Column);
            Fill(cboxUnit, d.Units, Array.IndexOf(d.Units, d.Unit));
            if (cboxNoValue.SelectedIndex != (int)d.NoValue) cboxNoValue.SelectedIndex = (int)d.NoValue;
            isFilling = false;
            btnPercent.Text = Say(d.Percent) + " %";
            btnManual.Text = Say(d.Manual) + " " + d.Unit;
            if (legendOf != d.Version) { legendOf = d.Version; legend.Invalidate(); }

            lblDose.Text = d.Map == null ? "" : "Dose ici : " + (d.Dose == null ? "-" : Say(d.Dose) + " " + d.Unit);
            string state = d.Map != null && Where.TryGetValue(d.Where, out string where) ? where : "";
            if (d.On)
            {
                state += "\r\n" + (!d.Ours ? (d.Applying ? "Arrête l'outil un instant : il ne peut pas prendre ce doseur en plein travail." : "En attente du Task Controller...")
                    : d.State < States.Length ? States[d.State] : "");
                if (d.Actual != null) state += $" (appliqué : {Say(d.Actual)} {d.Unit})";
            }
            lblState.Text = state;
            string notice = d.Notice != "" ? d.Notice : said;
            lblNotice.Text = notice == "" ? "" : Notices.TryGetValue(notice, out string text) ? text : notice;
            btnStart.Text = d.On ? "Arrêter ce doseur" : "Démarrer ce doseur";
            btnStart.BackColor = d.On ? Color.Salmon : d.Map != null ? Color.LightGreen : Color.Gainsboro;
            btnStart.Enabled = d.On || d.Map != null;
            btnAgain.Enabled = d.On && (d.State == 3 || d.State == 7);
        }

        private static void Fill(ComboBox box, IReadOnlyList<string> items, int chosen)
        {
            if (box.DroppedDown) return;
            if (!box.Items.Cast<string>().SequenceEqual(items))
            {
                box.Items.Clear();
                box.Items.AddRange(items.ToArray<object>());
            }
            if (chosen >= box.Items.Count) chosen = -1;
            if (box.SelectedIndex != chosen) box.SelectedIndex = chosen;
        }

        private void ShowTabs(List<RateMapService.DoserState> dosers)
        {
            string now = string.Join("|", dosers.Select(x => x.Key + x.Name + x.On)) + map.Shown;
            if (now == tabsShown) return;
            tabsShown = now;
            foreach (Control c in tabs.Controls.Cast<Control>().ToList()) c.Dispose();
            foreach (RateMapService.DoserState x in dosers)
            {
                string key = x.Key;
                var b = new Button
                {
                    Text = (x.On ? "● " : "") + (x.Short != "" ? x.Short : x.Tool), Size = new Size(Math.Max(110, 450 / Math.Max(1, Math.Min(4, dosers.Count)) - 6), 46), FlatStyle = FlatStyle.Flat,
                    BackColor = key == map.Shown ? Color.DarkOrange : x.On ? Color.LightGreen : Color.Gainsboro, Margin = new Padding(2), AutoEllipsis = true,
                };
                b.Click += (s, e) => { map.Choose(x); said = ""; ShowState(); };
                tabs.Controls.Add(b);
            }
        }

        private void PaintLegend(object sender, PaintEventArgs e)
        {
            if (d?.Map == null) return;
            List<CRateMap.Step> steps = CRateMap.StepsOf(d.Map, d.Column);
            if (steps.Count == 0) return;
            float w = (float)legend.Width / steps.Count;
            using (var font = new Font("Tahoma", 9F))
            using (var format = new StringFormat { Alignment = StringAlignment.Center })
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    using (var b = new SolidBrush(steps[i].Colour)) e.Graphics.FillRectangle(b, i * w, 0, w - 2, 20);
                    string text = steps[i].Min == steps[i].Max ? Say(steps[i].Min) : Math.Round(steps[i].Min) + "-" + Math.Round(steps[i].Max);
                    e.Graphics.DrawString(text, font, Brushes.Black, new RectangleF(i * w, 22, w, 18), format);
                }
            }
        }

        private void Do(string command, string value = "")
        {
            if (d == null) return;
            said = "";
            map.Service.Command("ratemap." + command, d.Key + (value == "" ? "" : "\t" + value));
            ShowState();
        }

        private bool Ask(string question) => MessageBox.Show(this, question, "Modulation", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        private void Number(double min, double max, double now, string command)
        {
            using (var form = new FormNumeric(min, max, now))
            {
                if (form.ShowDialog(this) == DialogResult.OK) Do(command, form.ReturnValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        private void StartStop()
        {
            if (d == null) return;
            if (d.On) { Do("off"); return; }
            string noValue = d.NoValue == NoValueDose.Zero ? "zéro" : d.NoValue == NoValueDose.Manual ? Say(d.Manual) + " " + d.Unit : "dernière dose de la carte";
            string name = d.Name != "" ? d.Name : d.Tool;
            if (d.Min == null || Ask($"{name} : de {Say(d.Min * d.Percent / 100)} à {Say(d.Max * d.Percent / 100)} {d.Unit} ({Say(d.Percent)} % de la carte).\r\n"
                + $"Zones sans valeur : {noValue}.\r\n\r\nVérifie bien l'unité. Démarrer la modulation ?")) Do("on");
        }

        private async void Import()
        {
            if (d == null) return;
            string[] picked;
            using (var dialog = new OpenFileDialog { Filter = "Cartes (shapefile, zip, GeoJSON)|*.shp;*.zip;*.geojson;*.json;*.dbf;*.prj", Multiselect = true, Title = "Carte de modulation" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                picked = dialog.FileNames;
            }
            //a shapefile is several files of one name: the .shp alone is enough to pick
            List<string> files = picked.Concat(picked.Where(f => Path.GetExtension(f).ToLowerInvariant() == ".shp")
                .SelectMany(f => new[] { ".dbf", ".prj" }.Select(x => Path.ChangeExtension(f, x))).Where(File.Exists))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string key = d.Key, result;
            isReading = true;
            said = "";
            ShowState();
            try
            {
                result = await Task.Run(() => map.Service.Import(key, files.Select(f => (Path.GetFileName(f), File.ReadAllBytes(f))).ToList()));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { result = e.Message; }
            isReading = false;
            said = result;
            if (!IsDisposed) ShowState();
        }
    }
}
