using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgOpenGPS.Controls;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.Forms.Isobus
{
    /// <summary>An input list of an implement: its options as it draws them, one under the other.</summary>
    public sealed class FormTerminalList : Form
    {
        public int Choice { get; private set; } = -1;

        public FormTerminalList(JObject edit, TerminalPainter painter)
        {
            Text = "Choisir";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            var list = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(8) };
            float w = (float)edit["w"], h = (float)edit["h"];
            int now = (int)edit["value"], i = 0;
            //large enough for a finger, whatever the implement's own size
            int height = 60, width = (int)System.Math.Max(260, System.Math.Min(520, w * (height - 12) / System.Math.Max(1, h) + 12));
            foreach (JToken option in edit["options"])
            {
                int index = i++;
                if (option.Type == JTokenType.Null) continue;
                var b = new Button { Size = new Size(width, height), FlatStyle = FlatStyle.Flat, BackColor = index == now ? Color.DarkOrange : Color.White, Margin = new Padding(3) };
                float scale = System.Math.Min((width - 12) / w, (height - 12) / h);
                b.Paint += (s, e) => painter.Paint(e.Graphics, new RectangleF((width - w * scale) / 2, (height - h * scale) / 2, w * scale, h * scale), w, h, "#ffffff", option);
                b.Click += (s, e) => { Choice = index; DialogResult = DialogResult.OK; };
                list.Controls.Add(b);
            }
            Controls.Add(list);
            ClientSize = new Size(width + 50, System.Math.Min(620, list.Controls.Count * (height + 6) + 24));
        }
    }
}
