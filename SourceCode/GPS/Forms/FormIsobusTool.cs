using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgOpenGPS.Controls;

namespace AgOpenGPS.Forms
{
    /// <summary>What the ISOBUS implement says of itself, and its AgOpenGPS tool. Opened by a long press (right click) on the
    /// ISOBUS button.</summary>
    public class FormIsobusTool : Form
    {
        private readonly FormGPS mf;
        private readonly Label lblName, lblState, lblWarning;
        private readonly Button btnUse, btnUpdate;
        private readonly CheckBox cboxLines;
        private readonly NudlessNumericUpDown nudOn, nudOff;
        private bool isFilling;

        public FormIsobusTool(FormGPS formGPS)
        {
            mf = formGPS;
            Text = "Outil ISOBUS";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(520, 536);
            Font = new Font("Tahoma", 13F);

            lblName = new Label { Location = new Point(16, 12), Size = new Size(488, 32), Font = new Font("Tahoma", 16F, FontStyle.Bold) };
            lblState = new Label { Location = new Point(16, 50), Size = new Size(488, 180) };
            lblWarning = new Label { Location = new Point(16, 366), Size = new Size(488, 94), ForeColor = Color.OrangeRed };
            btnUse = MakeButton("Utiliser cet outil", 16);
            btnUpdate = MakeButton("Mettre à jour", 184);
            Button btnClose = MakeButton("Fermer", 352);
            btnUse.Click += (s, e) => { mf.isobusTool.Service.Use(); ShowState(); };
            btnUpdate.Click += (s, e) => { mf.isobusTool.Service.Update(); ShowState(); };
            btnClose.Click += (s, e) => Close();

            //read from the spreader; copied by hand from its page when it doesn't say them
            cboxLines = new CheckBox { Text = "Lignes saisies à la main (m derrière les rotules)", Location = new Point(16, 236), Size = new Size(488, 34) };
            var lblOn = new Label { Text = "Verte : ouverture", ForeColor = Color.Green, Location = new Point(16, 282), Size = new Size(200, 30) };
            var lblOff = new Label { Text = "Rouge : fermeture", ForeColor = Color.Red, Location = new Point(264, 282), Size = new Size(200, 30) };
            nudOn = MakeEntry(16);
            nudOff = MakeEntry(264);
            cboxLines.CheckedChanged += (s, e) => SaveLines();
            nudOn.Click += (s, e) => { if (nudOn.ShowKeypad(this)) SaveLines(); };
            nudOff.Click += (s, e) => { if (nudOff.ShowKeypad(this)) SaveLines(); };
            Controls.AddRange(new Control[] { lblName, lblState, lblWarning, btnUse, btnUpdate, btnClose, cboxLines, lblOn, lblOff, nudOn, nudOff });

            var timer = new Timer { Interval = 500, Enabled = true };
            timer.Tick += (s, e) => ShowState();
            FormClosed += (s, e) => timer.Dispose();
            ShowState();
        }

        private static Button MakeButton(string text, int left)
        {
            return new Button { Text = text, Location = new Point(left, 466), Size = new Size(152, 58), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
        }

        private static NudlessNumericUpDown MakeEntry(int left)
        {
            return new NudlessNumericUpDown
            {
                Location = new Point(left, 314), Size = new Size(140, 40), Font = new Font("Tahoma", 20F, FontStyle.Bold), DecimalPlaces = 1,
                Minimum = -20, Maximum = 60, InterceptArrowKeys = false, ReadOnly = true, BackColor = Color.AliceBlue, TextAlign = HorizontalAlignment.Center
            };
        }

        private void SaveLines()
        {
            if (isFilling) return;
            mf.isobusTool.SaveLines(cboxLines.Checked, (double)nudOn.Value, (double)nudOff.Value);
            ShowState();
        }

        private void ShowLines()
        {
            isFilling = true;
            Properties.ToolSettings saved = Properties.ToolSettings.Default;
            cboxLines.Checked = saved.setTool_isIsobusLinesOn;
            LiveGeometry.Lines? read = mf.isobusTool.Service.Lines;
            nudOn.Value = (decimal)(!cboxLines.Checked && read != null ? read.Value.On : saved.setTool_isobusOnLine);
            nudOff.Value = (decimal)(!cboxLines.Checked && read != null ? read.Value.Off : saved.setTool_isobusOffLine);
            isFilling = false;
        }

        private void ShowState()
        {
            ShowLines();
            cboxLines.Enabled = mf.isobusTool.Service.InUse && mf.isobusTool.Service.Behind != null;
            nudOn.Enabled = nudOff.Enabled = cboxLines.Enabled && cboxLines.Checked;
            IsobusToolService service = mf.isobusTool.Service;
            string link = service.Link;
            bool found = link == "found";
            btnUse.Enabled = found && !service.InUse;
            btnUpdate.Enabled = found && service.Changed;
            lblName.Text = service.Name == "" ? "Aucun outil" : service.Name;
            if (!found)
            {
                lblState.Text =
                    link == "off" ? "AOG-TaskController n'est pas lancé." :
                    link == "none" ? "Aucun outil avec tronçons n'est connecté." :
                    link == "reading" ? "Lecture de l'outil..." :
                    link == "several" ? "Plusieurs outils sont connectés : réglage à la main." :
                    link == "unusable" ? "Les tronçons de cet outil ne forment pas une seule rangée de 16 au plus : réglage à la main." :
                    "Description de l'outil introuvable sur cette tablette.";
                lblWarning.Text = "";
                return;
            }

            ImplementLayout layout = service.Layout;
            string text = $"Outil AgOpenGPS : {(service.Profile == "" ? "pas encore créé" : service.Profile)}{(service.InUse ? " (utilisé)" : "")}\r\n"
                + $"{layout.Widths.Count} tronçons, {layout.Width:0.00} m{(service.InUse ? $", passages tous les {mf.tool.width - mf.tool.overlap:0.00} m" : "")}\r\n";
            if (service.Behind != null && service.Behind.Any(b => Math.Abs(b) > 0.05))
            {
                text += $"Nappe : de {service.Behind.Min():0.0} à {service.Behind.Max():0.0} m derrière l'attelage\r\n";
                if (service.Moved != 0) text += $"Correction par tes réglages : {service.Moved:+0.00;-0.00} m\r\n";
            }
            else text += "Nappe : l'outil n'a pas donné ses distances\r\n";
            if (service.Edges != null)
                text += $"Bordure : {-service.Edges[0]:0.0} m à gauche, {service.Edges[service.Edges.Length - 1]:0.0} m à droite\r\n";
            text += $"Essieu - attelage : {Math.Abs(mf.tool.hitchLength):0.00} m (Outil > Attelage)";
            if (mf.isobusTool.SpreaderTime != null)
            {
                text += $"\r\nAnticipation donnée par l'épandeur : {mf.isobusTool.SpreaderTime:0.0} s";
                if (service.Lines != null)
                    text += $"\r\nOuverture à {service.Lines.Value.On:0.00} m, fermeture à {service.Lines.Value.Off:0.00} m derrière l'attelage"
                        + (mf.isobusTool.IsLinesUsed ? "" : service.AreLinesTimed ? "\r\n(calculées d'après les délais de l'épandeur)" : "\r\n(d'après ses points d'activation et d'arrêt)");
            }
            LiveGeometry.Times? times = mf.isobusTool.ToolTimes;
            LiveGeometry.Times? said = mf.isobusTool.SaidTimes;
            if (times != null && said != null)
            {
                text += $"\r\nDélais donnés par l'outil : ouverture {said.Value.On:0.0##} s, fermeture {said.Value.Off:0.0##} s";
                if (times.Value.On != said.Value.On || times.Value.Off != said.Value.Off)
                    text += $"\r\nUtilisés avec tes corrections : ouverture {times.Value.On:0.0##} s, fermeture {times.Value.Off:0.0##} s (jamais plus que l'ouverture)";
            }
            lblState.Text = text;

            string warning = "";
            if (cboxLines.Checked && !mf.isobusTool.IsLinesUsed) warning += "L'engrais a changé : recopie les lignes verte et rouge. En attendant, elles ne servent pas.\r\n";
            else if (service.InUse && service.Behind != null && !mf.isobusTool.HasLines)
                warning += "Points d'activation et d'arrêt pas encore reçus : ouvre la page de l'engrais dans l'épandeur.\r\n";
            if (service.Changed) warning += "La description de l'outil a changé : appuie sur « Mettre à jour ».\r\n";
            if (service.InUse && !mf.tool.isToolTrailing && Math.Abs(mf.tool.hitchLength) > CIsobusTool.LongestAxleToHitch)
                warning += "Essieu - attelage trop long : mets la distance de l'essieu arrière aux rotules. La nappe s'ajoute derrière.\r\n";
            LiveGeometry.Times? delays = service.Delays;
            if (delays != null && service.InUse && !mf.isobusTool.HasLines && times == null
                && (Math.Abs(delays.Value.On - mf.tool.lookAheadOnSetting) > 0.05 || Math.Abs(delays.Value.Off - mf.tool.lookAheadOffSetting) > 0.05))
            {
                warning += $"Délais donnés par l'outil : ouverture {delays.Value.On:0.0} s, fermeture {delays.Value.Off:0.0} s. "
                    + $"Réglés ici : {mf.tool.lookAheadOnSetting:0.0} s et {mf.tool.lookAheadOffSetting:0.0} s.";
            }
            lblWarning.Text = warning;
        }
    }
}
