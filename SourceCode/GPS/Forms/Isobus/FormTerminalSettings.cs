using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgOpenGPS.Forms.Isobus
{
    public sealed class FormTerminalSettings : Form
    {
        public FormTerminalSettings(CTerminal terminal)
        {
            Text = "Terminal ISOBUS";
            Font = new Font("Tahoma", 13F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            ClientSize = new Size(560, 500);

            int number = terminal.Number;
            var isOn = new CheckBox { Text = "Terminal en service dans AgOpenGPS", Checked = terminal.IsOn, Location = new Point(20, 18), Size = new Size(520, 40) };
            var lblNumber = new Label { Location = new Point(20, 74), Size = new Size(300, 40), TextAlign = ContentAlignment.MiddleLeft };
            void ShowNumber() => lblNumber.Text = "Numéro du terminal : " + number;
            ShowNumber();
            Button less = MakeButton("-", new Point(340, 70), 80), more = MakeButton("+", new Point(430, 70), 80);
            less.Click += (s, e) => { if (number > 1) number--; ShowNumber(); };
            more.Click += (s, e) => { if (number < 8) number++; ShowNumber(); };
            int size = Array.IndexOf(CTerminal.MaskSizes, terminal.MaskSize);
            var lblSize = new Label { Location = new Point(20, 136), Size = new Size(310, 40), TextAlign = ContentAlignment.MiddleLeft };
            void ShowSize() => lblSize.Text = $"Définition : {CTerminal.MaskSizes[size]} x {CTerminal.MaskSizes[size]}";
            ShowSize();
            Button smaller = MakeButton("-", new Point(340, 132), 80), larger = MakeButton("+", new Point(430, 132), 80);
            smaller.Click += (s, e) => { if (size > 0) size--; ShowSize(); };
            larger.Click += (s, e) => { if (size < CTerminal.MaskSizes.Length - 1) size++; ShowSize(); };
            var help = new Label
            {
                Location = new Point(20, 196), Size = new Size(520, 220), Font = new Font("Tahoma", 11.5F), ForeColor = Color.DimGray,
                Text = "Les joysticks ne s'affectent que sur le terminal n° 1. Si le tracteur a déjà un terminal n° 1 en service, mets 2 ici et choisis ce numéro dans l'outil : "
                    + "les joysticks s'affectent alors sur celui du tracteur.\r\n\r\nDéfinition : 480 est la valeur habituelle. Plus grand n'affine l'image que si l'outil a des dessins plus grands. Un changement recharge les écrans : outil à l'arrêt.\r\n\r\nLe bouton ✕ cache le terminal sans l'arrêter.",
            };
            Button ok = MakeButton("OK", new Point(230, 430), 150), cancel = MakeButton("Annuler", new Point(390, 430), 150);
            ok.Click += (s, e) =>
            {
                if (isOn.Checked != terminal.IsOn || number != terminal.Number || CTerminal.MaskSizes[size] != terminal.MaskSize)
                    terminal.SetOn(isOn.Checked, number, CTerminal.MaskSizes[size]);
                Close();
            };
            cancel.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { isOn, lblNumber, less, more, lblSize, smaller, larger, help, ok, cancel });
        }

        private static Button MakeButton(string text, Point at, int width) =>
            new Button { Text = text, Location = at, Size = new Size(width, 54), FlatStyle = FlatStyle.Flat, BackColor = Color.Gainsboro };
    }
}
