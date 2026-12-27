using System;
using System.Drawing;
using System.Windows.Forms;
using AgOpenGPS.Controls;

namespace AgOpenGPS
{
    //the part of the window that isn't the map: the ISOBUS terminal on the right, and the buttons that open it and the rates
    public partial class FormGPS
    {
        private const int TopBarHeight = 50;
        private int terminalWidth;
        private Button btnTerminal, btnRateMap;

        /// <summary>The window's width without the terminal: what the map and its buttons share.</summary>
        public int MapWidth => Width - terminalWidth;

        private void AddIsobusPanels()
        {
            btnTerminal = MakeTopButton("VT", panelControlBox.Left - 72);
            btnTerminal.Click += (s, e) => terminal.Show(!terminal.IsShown);
            btnRateMap = MakeTopButton("Dose", panelControlBox.Left - 142);
            btnRateMap.Click += (s, e) => rateMap.ShowForm();
            btnRateMap.Visible = false;
            Controls.Add(terminal.Panel);
            SizeChanged += (s, e) => LayoutTerminal();
            FormClosed += (s, e) => { rateMap.Dispose(); terminal.Dispose(); };
        }

        private Button MakeTopButton(string text, int left)
        {
            var b = new Button
            {
                Text = text, Location = new Point(left, 6), Size = new Size(64, 38), Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro, ForeColor = Color.Black, Font = new Font("Tahoma", 13F, FontStyle.Bold), TabStop = false,
            };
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

        /// <summary>There is an implement that takes a rate.</summary>
        public void ShowRateButton(bool isThere, bool isOn)
        {
            if (btnRateMap == null) return;
            btnRateMap.Visible = isThere;
            btnRateMap.BackColor = isOn ? Color.LightGreen : Color.Gainsboro;
        }
    }
}
