using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.Isobus;

namespace AgOpenGPS.Forms
{
    /// <summary>What the ISOBUS implement says of itself, and its AgOpenGPS tool. Opened by a long press (right click) on the
    /// ISOBUS button.</summary>
    public class FormIsobusTool : Form
    {
        private readonly FormGPS mf;
        private readonly Label lblName, lblState, lblWarning;
        private readonly Button btnUse, btnUpdate;

        public FormIsobusTool(FormGPS formGPS)
        {
            mf = formGPS;
            Text = "Outil ISOBUS";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(520, 400);
            Font = new Font("Tahoma", 13F);

            lblName = new Label { Location = new Point(16, 12), Size = new Size(488, 32), Font = new Font("Tahoma", 16F, FontStyle.Bold) };
            lblState = new Label { Location = new Point(16, 50), Size = new Size(488, 180) };
            lblWarning = new Label { Location = new Point(16, 232), Size = new Size(488, 90), ForeColor = Color.OrangeRed };
            btnUse = MakeButton("Utiliser cet outil", 16);
            btnUpdate = MakeButton("Mettre à jour", 184);
            Button btnClose = MakeButton("Fermer", 352);
            btnUse.Click += (s, e) => { mf.isobusTool.Service.Use(); ShowState(); };
            btnUpdate.Click += (s, e) => { mf.isobusTool.Service.Update(); ShowState(); };
            btnClose.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { lblName, lblState, lblWarning, btnUse, btnUpdate, btnClose });

            var timer = new Timer { Interval = 500, Enabled = true };
            timer.Tick += (s, e) => ShowState();
            FormClosed += (s, e) => timer.Dispose();
            ShowState();
        }

        private static Button MakeButton(string text, int left)
        {
            return new Button { Text = text, Location = new Point(left, 330), Size = new Size(152, 58), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
        }

        private void ShowState()
        {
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
            lblState.Text = text;

            string warning = "";
            if (service.Changed) warning += "La largeur de l'outil a changé : appuie sur « Mettre à jour ».\r\n";
            if (service.InUse && !mf.tool.isToolTrailing && Math.Abs(mf.tool.hitchLength) > CIsobusTool.LongestAxleToHitch)
                warning += "Essieu - attelage trop long : mets la distance de l'essieu arrière aux rotules. La nappe s'ajoute derrière.\r\n";
            LiveGeometry.Times? delays = service.Delays;
            if (delays != null && service.InUse
                && (Math.Abs(delays.Value.On - mf.tool.lookAheadOnSetting) > 0.05 || Math.Abs(delays.Value.Off - mf.tool.lookAheadOffSetting) > 0.05))
            {
                warning += $"Délais donnés par l'outil : ouverture {delays.Value.On:0.0} s, fermeture {delays.Value.Off:0.0} s. "
                    + $"Réglés ici : {mf.tool.lookAheadOnSetting:0.0} s et {mf.tool.lookAheadOffSetting:0.0} s.";
            }
            lblWarning.Text = warning;
        }
    }
}
