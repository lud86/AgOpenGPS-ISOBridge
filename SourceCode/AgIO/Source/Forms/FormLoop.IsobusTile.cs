using System;
using System.Drawing;
using System.Net;
using System.Windows.Forms;

namespace AgIO
{
    public partial class FormLoop
    {
        private Button btnIsobus;

        // IP source des derniers hello recus de chaque module
        private IPAddress ipFromMachine, ipFromSteer, ipFromIMU, lastUdpSource;

        private void InitIsobusTile()
        {
            btnIsobus = new Button
            {
                Name = "btnIsobus",
                BackColor = Color.Transparent,
                BackgroundImage = Properties.Resources.Isobus,
                BackgroundImageLayout = ImageLayout.Zoom,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(238, 410),   // sous les tuiles IMU / Steer / GPS / Machine
                Size = new Size(84, 59),
                UseVisualStyleBackColor = false
            };
            btnIsobus.FlatAppearance.BorderSize = 0;

            // clic gauche = demarrer / arreter, clic droit = reglages ISOBUS
            btnIsobus.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right) ShowISOBUS();
                else isobusForm.ToggleTaskController();
            };
            Controls.Add(btnIsobus);

            isobusForm.AutoIpProvider = GetAutoModuleIp;
            isobusForm.StateChanged += UpdateIsobusTile;
            UpdateIsobusTile();
        }

        // vert = TC lance et PCB OK, jaune = TC lance mais PCB muet, orange = attente de l'IP du PCB, rouge = TC arrete de lui-meme
        private void UpdateIsobusTile()
        {
            if (btnIsobus == null) return;
            btnIsobus.BackColor =
                isobusForm.IsRunning ? (isobusForm.LinkBad ? Color.Yellow : Color.LimeGreen) :
                isobusForm.WaitingForIp ? Color.Orange :
                isobusForm.StoppedUnexpectedly ? Color.Red : Color.Transparent;
        }

        // IP du PCB = celle des modules (machine > steer > IMU), sinon resultat du scan
        public string GetAutoModuleIp()
        {
            IPAddress ip = ipFromMachine ?? ipFromSteer ?? ipFromIMU;
            if (ip != null) return ip.ToString();

            foreach (var s in new[] { scanReply.machineIP, scanReply.steerIP, scanReply.IMU_IP, scanReply.GPS_IP })
                if (!string.IsNullOrEmpty(s)) return s;

            return null;
        }
    }
}
