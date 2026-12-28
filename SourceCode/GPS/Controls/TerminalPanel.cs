using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.VirtualTerminal;
using AgOpenGPS.Forms.Isobus;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.Controls
{
    /// <summary>The terminal's part of the window: a bar with the implements and the buttons, and the screen under it.</summary>
    public sealed class TerminalPanel : Panel
    {
        private const int BarHeight = 54;
        private readonly CTerminal terminal;
        private readonly TerminalPainter painter;
        private readonly FlowLayoutPanel implements;

        public TerminalPanel(CTerminal terminal, TerminalPainter painter)
        {
            this.terminal = terminal;
            this.painter = painter;
            BackColor = Color.FromArgb(45, 45, 48);

            View = new TerminalView(painter) { Dock = DockStyle.Fill };
            View.Key += (isButton, id, state) => terminal.Engine?.Press(isButton, id, state);
            View.Touched += what => AgLibrary.Logging.Log.EventWriter("Terminal: " + what);
            View.Field += id => terminal.Engine?.Select(id);

            var bar = new Panel { Dock = DockStyle.Top, Height = BarHeight };
            implements = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Color.Transparent };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
            Button btnLong = null;
            btnLong = MakeButton("Appui\r\nlong", 62, () => { View.IsLongNext = !View.IsLongNext; btnLong.BackColor = View.IsLongNext ? Color.DarkOrange : Color.Gainsboro; });
            btnLong.Font = new Font("Tahoma", 9F, FontStyle.Bold);
            View.LongUsed += key =>
            {
                btnLong.BackColor = Color.Gainsboro;
                if (key != null && !View.LongKeys.Contains(key)) AskLater(key);
            };
            ReadLongKeys();
            View.LongKeysChanged += SaveLongKeys;
            buttons.Controls.Add(btnLong);
            buttons.Controls.Add(MakeButton("Joysticks", 88, terminal.ShowJoysticks));
            buttons.Controls.Add(MakeButton("Taille", 60, NextSize));
            buttons.Controls.Add(MakeButton("Réglages", 86, () => { using (var form = new FormTerminalSettings(terminal)) form.ShowDialog(FindForm()); }));
            buttons.Controls.Add(MakeButton("✕", 42, () => terminal.Show(false)));
            bar.Controls.Add(implements);
            bar.Controls.Add(buttons);
            notice = new Label
            {
                Dock = DockStyle.Top, Height = 62, Visible = false, BackColor = Color.Orange, ForeColor = Color.Black, Font = new Font("Tahoma", 11F),
                TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 8, 0),
            };
            notice.Click += (s, e) => ShowNotice("", false);
            noticeTime.Tick += (s, e) => ShowNotice("", false);
            Controls.Add(View);
            Controls.Add(notice);
            Controls.Add(bar);
        }

        private readonly Label notice;
        private readonly Timer noticeTime = new Timer { Interval = 20000 };

        /// <summary>A line about an implement over its screen, "" for none. A touch takes it away, or 20 s unless it stays.</summary>
        public void ShowNotice(string text, bool stays)
        {
            noticeTime.Stop();
            notice.Text = text;
            notice.Visible = text != "";
            if (text != "" && !stays) noticeTime.Start();
        }

        public TerminalView View { get; }

        private static string LongKeysFile => Path.Combine(RegistrySettings.baseDirectory, "isobus-long-keys.txt");

        private void ReadLongKeys()
        {
            try { if (File.Exists(LongKeysFile)) View.LongKeys.UnionWith(File.ReadAllLines(LongKeysFile)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { AgLibrary.Logging.Log.EventWriter("Terminal: " + e.Message); }
        }

        //after the key was held: shall a finger that stays do the same from now on?
        private void AskLater(string key)
        {
            var timer = new Timer { Interval = 2600 };
            timer.Tick += (s, e) =>
            {
                timer.Dispose();
                if (IsDisposed || !Visible) return;
                if (MessageBox.Show(FindForm(), "Retenir cette touche pour l'appui long ?\r\n\r\nEnsuite, un doigt laissé dessus suffira, dans tous les menus où elle a le même dessin.\r\n\r\nRéponds Non pour une touche qui fait bouger la machine (rampe, repliage).",
                    "Terminal ISOBUS", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                View.LongKeys.Add(key);
                SaveLongKeys();
            };
            timer.Start();
        }

        private void SaveLongKeys()
        {
            try { File.WriteAllLines(LongKeysFile, View.LongKeys); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { AgLibrary.Logging.Log.EventWriter("Terminal: " + x.Message); }
        }

        private static Button MakeButton(string text, int width, Action click)
        {
            var b = new Button
            {
                Text = text, Size = new Size(width, 46), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro, ForeColor = Color.Black,
                Font = new Font("Tahoma", 10F), Margin = new Padding(2, 4, 2, 4), TabStop = false,
            };
            b.Click += (s, e) => click();
            return b;
        }

        //how much of the window it takes at most
        private static readonly int[] Shares = { 35, 45, 60 };

        private void NextSize()
        {
            int i = Array.IndexOf(Shares, Properties.Settings.Default.setTerminal_share);
            Properties.Settings.Default.setTerminal_share = Shares[(i + 1) % Shares.Length];
            Properties.Settings.Default.Save();
            (FindForm() as FormGPS)?.LayoutTerminal();
        }

        /// <summary>As wide as its screen needs at this height, within its share of the window.</summary>
        public static int WidthFor(int window, int height)
        {
            int most = window * Properties.Settings.Default.setTerminal_share / 100;
            int needed = (height - BarHeight) * (Properties.Settings.Default.setTerminal_share > 50 ? 4 : 3) / (Properties.Settings.Default.setTerminal_share > 50 ? 3 : 4);
            return Math.Max(Math.Min(360, most), Math.Min(most, needed));
        }

        /// <summary>One button for each, with its own picture, when there are several to choose from.</summary>
        public void ShowImplements(List<JToken> list, string active)
        {
            foreach (Control c in implements.Controls.Cast<Control>().ToList()) c.Dispose();
            if (list.Count < 2) return;
            foreach (JToken w in list)
            {
                ulong name = AuxMemory.Name(w["name"]);
                bool isActive = (string)w["name"] == active;
                var b = new Button { Size = new Size(50, 46), FlatStyle = FlatStyle.Flat, Margin = new Padding(2, 4, 2, 4), BackColor = isActive ? Color.DarkOrange : Color.DimGray, TabStop = false };
                b.FlatAppearance.BorderSize = 0;
                if (w["items"] != null) b.Paint += (s, e) => painter.Paint(e.Graphics, new RectangleF(4, 4, b.Width - 8, b.Height - 8), (float)w["w"], (float)w["h"], (string)w["bg"], w["items"]);
                else
                {
                    //its screens aren't there yet: how far they are, not a bus address that says nothing to the operator
                    string state = (string)w["state"];
                    b.Font = new Font("Tahoma", 10F, FontStyle.Bold);
                    b.ForeColor = Color.White;
                    if (state != "ready") b.Width = 78;
                    b.Text = state == "transferring" ? (int)w["progress"] + " %" : state == "failed" ? "Échec" : state == "ready" ? (string)w["address"] : "Attente";
                }
                b.Click += (s, e) => terminal.Engine?.Activate(name);
                implements.Controls.Add(b);
            }
        }
    }
}
