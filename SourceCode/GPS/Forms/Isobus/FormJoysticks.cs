using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.VirtualTerminal;
using AgOpenGPS.Controls;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.Forms.Isobus
{
    /// <summary>
    /// Which joystick button works which function of the implement (AUX-N). Touch a function, then move the button or touch
    /// it in the list. While this window is open, joysticks act on nothing.
    /// </summary>
    public sealed class FormJoysticks : Form
    {
        private static readonly Color Chosen = Color.DarkOrange;
        private readonly CTerminal terminal;
        private readonly TerminalPainter painter;
        private readonly FlowLayoutPanel functions, inputs;
        private readonly Label lblHelp;
        private readonly Button btnRemove;
        private readonly Timer blink = new Timer { Interval = 600 };
        private JToken function;    //chosen, of the last "aux" message
        private Button movedButton;
        private string shown = "";

        public FormJoysticks(CTerminal terminal, TerminalPainter painter)
        {
            this.terminal = terminal;
            this.painter = painter;
            Text = "Joysticks (AUX-N)";
            Font = new Font("Tahoma", 12F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(900, 620);

            lblHelp = new Label { Location = new Point(12, 8), Size = new Size(876, 56), TextAlign = ContentAlignment.MiddleLeft };
            var left = new Label { Text = "Fonctions de l'outil", Location = new Point(12, 68), Size = new Size(430, 28), Font = new Font("Tahoma", 12F, FontStyle.Bold) };
            var right = new Label { Text = "Commandes du joystick", Location = new Point(458, 68), Size = new Size(430, 28), Font = left.Font };
            functions = new FlowLayoutPanel { Location = new Point(12, 98), Size = new Size(430, 436), AutoScroll = true, BackColor = Color.WhiteSmoke };
            inputs = new FlowLayoutPanel { Location = new Point(458, 98), Size = new Size(430, 436), AutoScroll = true, BackColor = Color.WhiteSmoke };
            btnRemove = new Button { Text = "Retirer l'affectation", Location = new Point(12, 548), Size = new Size(240, 58), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
            var close = new Button { Text = "Fermer", Location = new Point(708, 548), Size = new Size(180, 58), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
            btnRemove.Click += (s, e) => Assign(0, 0);
            close.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { lblHelp, left, right, functions, inputs, btnRemove, close });

            blink.Tick += (s, e) => { blink.Stop(); if (movedButton != null) movedButton.BackColor = Color.White; movedButton = null; };
            terminal.AuxChanged += ShowAll;
            terminal.Moved += OnMoved;
            terminal.Engine?.Learn(true);
            FormClosed += (s, e) =>
            {
                terminal.AuxChanged -= ShowAll;
                terminal.Moved -= OnMoved;
                terminal.Engine?.Learn(false);
                blink.Dispose();
            };
            ShowAll();
        }

        private static bool IsSame(JToken f, JToken a) => f != null && (string)f["ws"] == (string)a["ws"] && (int)f["o"] == (int)a["o"];

        private void ShowAll()
        {
            JObject aux = terminal.Aux;
            List<JToken> f = aux?["functions"].ToList() ?? new List<JToken>(), units = aux?["units"].Where(u => (bool)u["ready"]).ToList() ?? new List<JToken>(),
                done = aux?["assigned"].ToList() ?? new List<JToken>();
            function = f.FirstOrDefault(x => IsSame(function, x));
            string now = (aux == null ? "" : aux["functions"].ToString() + aux["units"] + aux["assigned"]) + function?["ws"] + function?["o"];
            if (now != shown)
            {
                shown = now;
                Fill(functions, f.Select(x =>
                {
                    JToken a = done.FirstOrDefault(d => IsSame(x, d));
                    JToken input = a == null ? null : InputOf(units, AuxMemory.Name(a["unit"]), (int)a["i"]);
                    Button b = MakeButton(x, input, a == null ? "" : (string)a["state"] == "refused" ? "refusé par l'outil" : (string)a["state"] == "sent" ? "envoyé..." : "", IsSame(function, x));
                    b.Click += (s, e) => { function = x; ShowAll(); };
                    return b;
                }));
                Fill(inputs, units.SelectMany(u => u["inputs"].Select(i =>
                {
                    ulong unit = AuxMemory.Name(u["name"]);
                    var id = (ushort)i["o"];
                    Button b = MakeButton(i, null, "", false);
                    b.Tag = Tuple.Create(unit, id);
                    //only what can work the chosen function: a button for a switch, a stick for a setting
                    b.Enabled = function == null || (int)function["kind"] == (int)i["kind"];
                    b.Click += (s, e) => Assign(unit, id);
                    return b;
                })));
            }
            btnRemove.Enabled = function != null && done.Any(d => IsSame(function, d));
            lblHelp.ForeColor = Color.Black;
            lblHelp.Text = terminal.Number != 1 ? "Ce terminal est le n° " + terminal.Number + " : les joysticks s'affectent sur le terminal n° 1."
                : units.Count == 0 ? "Aucun joystick AUX-N sur le bus."
                : f.Count == 0 ? "Aucun outil n'annonce de fonction pour joystick."
                : function == null ? "Touche une fonction de l'outil." : "Appuie sur le bouton du joystick, ou touche-le à droite. Rien ne bouge sur l'outil pendant ce réglage.";
        }

        private static void Fill(FlowLayoutPanel panel, IEnumerable<Button> buttons)
        {
            Point at = panel.AutoScrollPosition;
            panel.SuspendLayout();
            foreach (Control c in panel.Controls.Cast<Control>().ToList()) c.Dispose();
            panel.Controls.AddRange(buttons.ToArray<Control>());
            panel.ResumeLayout();
            panel.AutoScrollPosition = new Point(-at.X, -at.Y);
        }

        private static JToken InputOf(List<JToken> units, ulong unit, int id) =>
            units.Where(u => AuxMemory.Name(u["name"]) == unit).SelectMany(u => u["inputs"]).FirstOrDefault(i => (int)i["o"] == id);

        //its own picture, and beside it the picture of what works it
        private Button MakeButton(JToken what, JToken with, string note, bool isChosen)
        {
            var b = new Button
            {
                Size = new Size(with == null && note == "" ? 92 : 196, 92), FlatStyle = FlatStyle.Flat, BackColor = isChosen ? Chosen : Color.White, Margin = new Padding(4),
                Text = note, TextAlign = ContentAlignment.MiddleRight, Font = new Font("Tahoma", 9F), TabStop = false,
            };
            b.Paint += (s, e) =>
            {
                Picture(e.Graphics, what, 8);
                if (with == null) return;
                using (var pen = new Pen(Color.Black, 3) { EndCap = System.Drawing.Drawing2D.LineCap.ArrowAnchor }) e.Graphics.DrawLine(pen, 108, 46, 88, 46);
                Picture(e.Graphics, with, 112);
            };
            return b;
        }

        private void Picture(Graphics g, JToken what, int left)
        {
            float w = (float)what["w"], h = (float)what["h"], scale = Math.Min(76 / w, 76 / h);
            painter.Paint(g, new RectangleF(left, 8, w * scale, h * scale), w, h, (string)what["bg"], what["items"]);
        }

        private void OnMoved(ulong unit, ushort id)
        {
            Button b = inputs.Controls.OfType<Button>().FirstOrDefault(x => x.Tag is Tuple<ulong, ushort> t && t.Item1 == unit && t.Item2 == id);
            if (b == null) return;
            if (movedButton != null) movedButton.BackColor = Color.White;
            movedButton = b;
            b.BackColor = Color.LightGreen;
            inputs.ScrollControlIntoView(b);
            blink.Stop();
            blink.Start();
            if (function != null && b.Enabled) Assign(unit, id);
        }

        private void Assign(ulong unit, ushort id)
        {
            if (function == null) return;
            JToken to = function;
            function = null; //one move, one assignment
            terminal.Assign(AuxMemory.Name(to["ws"]), (ushort)to["o"], unit, id, result =>
            {
                if (IsDisposed) return;
                ShowAll();
                if (result == 1) return;
                lblHelp.ForeColor = Color.OrangeRed;
                lblHelp.Text = result == -1 ? "Cette commande n'est pas du bon type pour cette fonction."
                    : result == -2 ? "Fonction critique : ce joystick n'est pas prévu pour."
                    : result == -3 ? "Cette commande ou cette fonction n'accepte qu'une affectation, et elle en a déjà une."
                    : result == -4 ? "L'outil n'accepte que sa propre affectation pour cette fonction."
                    : "L'outil ou le joystick n'est plus là.";
            });
        }
    }
}
