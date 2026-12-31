using System;
using System.Drawing;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgOpenGPS.Controls;
using AgOpenGPS.Properties;

namespace AgOpenGPS.Forms
{
    /// <summary>The tank that feeds the tool's rows: what commands it, its own times, and what it does now.</summary>
    public class FormAssociatedTool : Form
    {
        private readonly FormGPS mf;
        private readonly Button btnNone, btnIsobus, btnRate, btnSend;
        private readonly NudlessNumericUpDown nudOn, nudOff;
        private readonly Label lblState, lblHelp;

        public FormAssociatedTool(FormGPS formGPS)
        {
            mf = formGPS;
            Text = "Outil associé";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(520, 520);
            Font = new Font("Tahoma", 13F);

            var lblRule = new Label
            {
                Location = new Point(16, 12), Size = new Size(488, 76),
                Text = "Cuve qui alimente les éléments de l'outil utilisé : un tronçon sur toute la largeur, ouvert avec le premier rang, fermé avec le dernier."
            };
            btnNone = MakeButton("Aucun", 16, 96, 152);
            btnIsobus = MakeButton("Cuve ISOBUS", 184, 96, 152);
            btnRate = MakeButton("RateController", 352, 96, 152);
            btnNone.Click += (s, e) => Choose(CAssociatedTool.Command.None);
            btnIsobus.Click += (s, e) => Choose(CAssociatedTool.Command.Isobus);
            btnRate.Click += (s, e) => Choose(CAssociatedTool.Command.RateController);

            var lblOn = new Label { Text = "Ouvre en avance (s)", Location = new Point(16, 168), Size = new Size(230, 28) };
            var lblOff = new Label { Text = "Ferme en avance (s)", Location = new Point(264, 168), Size = new Size(230, 28) };
            nudOn = MakeEntry("nudAssociatedOn", 16);
            nudOff = MakeEntry("nudAssociatedOff", 264);
            nudOn.Click += (s, e) => { if (nudOn.ShowKeypad(this)) SaveTimes(); };
            nudOff.Click += (s, e) => { if (nudOff.ShowKeypad(this)) SaveTimes(); };

            lblState = new Label { Location = new Point(16, 254), Size = new Size(488, 60), Font = new Font("Tahoma", 14F, FontStyle.Bold), ForeColor = Color.Black, TextAlign = ContentAlignment.MiddleCenter };
            lblHelp = new Label { Location = new Point(16, 322), Size = new Size(488, 126) };
            btnSend = MakeButton("Renvoyer la largeur", 16, 452, 236);
            btnSend.Click += (s, e) => mf.associatedTool.SendWidths();
            Button btnClose = MakeButton("Fermer", 352, 452, 152);
            btnClose.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { lblRule, btnNone, btnIsobus, btnRate, lblOn, lblOff, nudOn, nudOff, lblState, lblHelp, btnSend, btnClose });

            var timer = new Timer { Interval = 250, Enabled = true };
            timer.Tick += (s, e) => ShowState();
            FormClosed += (s, e) => timer.Dispose();
            ShowTimes();
            ShowState();
        }

        private static Button MakeButton(string text, int left, int top, int width)
        {
            return new Button { Text = text, Location = new Point(left, top), Size = new Size(width, 56), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
        }

        private static NudlessNumericUpDown MakeEntry(string name, int left)
        {
            return new NudlessNumericUpDown
            {
                Name = name, Location = new Point(left, 200), Size = new Size(140, 40), Font = new Font("Tahoma", 20F, FontStyle.Bold), DecimalPlaces = 1,
                Minimum = 0, Maximum = 10, InterceptArrowKeys = false, ReadOnly = true, BackColor = Color.AliceBlue, TextAlign = HorizontalAlignment.Center
            };
        }

        private void Choose(CAssociatedTool.Command mode)
        {
            mf.associatedTool.Choose(mode);
            ShowTimes();
            ShowState();
        }

        private void ShowTimes()
        {
            nudOn.Value = (decimal)Math.Min(10, mf.associatedTool.SecondsOn);
            nudOff.Value = (decimal)Math.Min(10, mf.associatedTool.SecondsOff);
        }

        private void SaveTimes()
        {
            ToolSettings.Default.setTool_associatedOn = (double)nudOn.Value;
            ToolSettings.Default.setTool_associatedOff = (double)nudOff.Value;
            ToolSettings.Default.Save();
        }

        /// <summary>Green: open; orange: something to look at; grey: closed.</summary>
        public static Color ColorOf(CAssociatedTool tank)
        {
            if (tank.Mode == CAssociatedTool.Command.Isobus && !tank.IsTankConnected) return Color.Orange;
            if (tank.IsOn) return Color.LightGreen;
            return tank.Why == AssociatedSection.Reason.PlanterGone || tank.Why == AssociatedSection.Reason.PlanterOff ? Color.Orange : Color.Gainsboro;
        }

        private void ShowState()
        {
            CAssociatedTool tank = mf.associatedTool;
            CAssociatedTool.Command mode = tank.Mode;
            btnNone.BackColor = mode == CAssociatedTool.Command.None ? Color.LightGreen : Color.Gainsboro;
            btnIsobus.BackColor = mode == CAssociatedTool.Command.Isobus ? Color.LightGreen : Color.Gainsboro;
            btnRate.BackColor = mode == CAssociatedTool.Command.RateController ? Color.LightGreen : Color.Gainsboro;
            nudOn.Enabled = nudOff.Enabled = tank.IsUsed;
            btnSend.Visible = mode == CAssociatedTool.Command.RateController;
            lblState.Visible = tank.IsUsed;
            lblState.BackColor = ColorOf(tank);

            string text = tank.IsOn ? "Demande : OUVERT"
                : tank.Why == AssociatedSection.Reason.PlanterGone ? "FERMÉ : le semoir n'est plus connecté"
                : tank.Why == AssociatedSection.Reason.PlanterOff ? "FERMÉ : aucun rang ouvert sur le semoir"
                : "Demande : fermé";
            if (mode == CAssociatedTool.Command.Isobus)
            {
                text += "\r\n" + (!tank.IsAnswered ? "Task Controller absent, ou version trop ancienne"
                    : !tank.IsTankConnected ? "Aucune cuve à un tronçon connectée"
                    : !tank.IsTankAutomatic ? "Cuve connectée, pas en automatique"
                    : tank.IsTankWorking ? "Cuve : ouverte" : "Cuve : fermée");
            }
            lblState.Text = text;
            lblHelp.Text = mode == CAssociatedTool.Command.Isobus
                ? "La cuve est l'appareil ISOBUS qui n'a qu'un tronçon. Le semoir reste l'outil d'AgOpenGPS ; la cuve ne change ni les rangs, ni la surface peinte."
                : mode == CAssociatedTool.Command.RateController
                ? $"RateController reçoit 1 tronçon de {mf.tool.width:0.00} m à la place des rangs : accepte le changement de largeur quand il le demande. Ses interrupteurs ne commandent plus les rangs d'AgOpenGPS."
                : "";
        }
    }
}
