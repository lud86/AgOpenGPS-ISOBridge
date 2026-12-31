using System;
using System.Drawing;
using System.Windows.Forms;
using AgOpenGPS.Controls;
using AgOpenGPS.Forms;
using AgOpenGPS.Forms.Isobus;

namespace AgOpenGPS
{
    //the part of the window that isn't the map: the ISOBUS terminal on the right, and the buttons that open it and the rates
    public partial class FormGPS
    {
        private const int TopBarHeight = 50;
        private int terminalWidth;
        private Button btnTerminal, btnRateMap, btnImplement, btnTank;
        private AppliedLegend appliedLegend;

        /// <summary>The window's width without the terminal: what the map and its buttons share.</summary>
        public int MapWidth => Width - terminalWidth;

        private void AddIsobusPanels()
        {
            btnTerminal = MakeTopButton("VT", panelControlBox.Left - 72);
            btnTerminal.Click += (s, e) => terminal.Show(!terminal.IsShown);
            btnRateMap = MakeTopButton("Dose", panelControlBox.Left - 142);
            btnRateMap.Click += (s, e) => rateMap.ShowForm();
            btnRateMap.Visible = false;
            btnImplement = MakeTopButton("Outil", panelControlBox.Left - 212);
            btnImplement.Click += (s, e) => isobusTool.ShowForm();
            btnImplement.Visible = false;
            btnTank = MakeTopButton("Cuve", panelControlBox.Left - 282);
            btnTank.Click += (s, e) => associatedTool.ShowForm(this);
            btnTank.Visible = false;
            Controls.Add(terminal.Panel);
            appliedLegend = new AppliedLegend { Visible = false };
            appliedLegend.Click += (s, e) => { using (var f = new FormApplied(this)) f.ShowDialog(this); };
            Controls.Add(appliedLegend);
            SizeChanged += (s, e) => LayoutTerminal();
            FormClosed += (s, e) => { appliedMap.Close(); rateMap.Dispose(); terminal.Dispose(); };
        }

        private Button MakeTopButton(string text, int left)
        {
            var b = new Button
            {
                Text = text, Location = new Point(left, 6), Size = new Size(64, 38), Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro, ForeColor = Color.Black, Font = new Font("Tahoma", 13F, FontStyle.Bold), TabStop = false,
            };
            //as wide as its text, whatever the scale of the screen; black in the night colours as well
            b.Width = Math.Max(64, TextRenderer.MeasureText(text, b.Font).Width + 14);
            b.ForeColorChanged += (s, e) => { if (b.ForeColor != Color.Black) b.ForeColor = Color.Black; };
            Controls.Add(b);
            b.BringToFront();
            return b;
        }

        /// <summary>Gives the terminal its place, or takes it back, and lays the map out in the rest.</summary>
        public void LayoutTerminal()
        {
            if (WindowState == FormWindowState.Minimized || btnTerminal == null) return;
            bool isShown = terminal.IsShown;
            int height = ClientSize.Height - TopBarHeight;
            int width = isShown ? TerminalPanel.WidthFor(ClientSize.Width, height) : 0;
            btnTerminal.BackColor = isShown ? Color.LightGreen : Color.Gainsboro;
            if (isShown)
            {
                terminal.Panel.SetBounds(ClientSize.Width - width, TopBarHeight, width, height);
                terminal.Panel.BringToFront();
            }
            terminal.Panel.Visible = isShown;
            if (width == terminalWidth) return;

            //these hold on to the window's right edge
            int by = terminalWidth - width;
            terminalWidth = width;
            panelRight.Left += by;
            panelBottom.Left += by;
            flp1.Left += by;
            PanelsAndOGLSize();
            if (isGPSPositionInitialized) SetZoom();
        }

        //A plain touch, with or without a field: the ISOBUS button of the right-hand bar needs a field open and a right
        //click, which a touch screen may not give, and the implement's tool can only be changed without a field.
        private void ShowImplementButton()
        {
            if (btnImplement == null) return;
            AgLibrary.Isobus.IsobusToolService service = isobusTool.Service;
            btnImplement.Visible = service != null && service.Name != "";
            btnTank.Visible = associatedTool.IsUsed;
            btnTank.BackColor = FormAssociatedTool.ColorOf(associatedTool);
            int right = panelControlBox.Left - 8;
            foreach (Button b in new[] { btnTerminal, btnRateMap, btnImplement, btnTank })
            {
                if (!b.Visible) continue;
                if (b.Left != right - b.Width) b.Left = right - b.Width;
                right = b.Left - 6;
            }
            btnImplement.BackColor = service != null && service.Changed ? Color.Orange : Color.Gainsboro;
        }

        //at the bottom of the map, above the simulator's bar
        private void ShowAppliedLegend()
        {
            if (appliedLegend == null) return;
            //several products over each other: the choice stays at hand, whatever is on the ground
            bool isChoice = isJobStarted && appliedMap.Products.Count > 1;
            bool isColoured = appliedMap.IsShown, isShown = isColoured || isChoice;
            if (isShown)
            {
                appliedLegend.Set(isColoured ? appliedMap.Scale : default(AgLibrary.RateMap.AppliedMap.Scale), appliedMap.Ddi, isChoice ? appliedMap.Product : "");
                int height = (isColoured ? 46 : 0) + (isChoice ? 30 : 0);
                //above whatever lies at the bottom of the map; the zoom of the sections stays readable at its left
                int bottom = oglMain.Bottom;
                foreach (Control c in new Control[] { panelSim, btnSection1Man, btnZone1 }) if (c.Visible && c.Top > oglMain.Top + oglMain.Height / 2) bottom = Math.Min(bottom, c.Top);
                appliedLegend.SetBounds(oglMain.Left + 56, bottom - height - 6, Math.Min(360, oglMain.Width - 64), height);
            }
            if (appliedLegend.Visible == isShown) return;
            appliedLegend.Visible = isShown;
            if (isShown) appliedLegend.BringToFront();
        }

        /// <summary>There is an implement that takes a rate.</summary>
        public void ShowRateButton(bool isThere, bool isOn)
        {
            if (btnRateMap == null) return;
            btnRateMap.Visible = isThere;
            btnRateMap.BackColor = isOn ? Color.LightGreen : Color.Gainsboro;
        }
    }
}
