using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.VirtualTerminal;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.Controls
{
    /// <summary>The implement's screen with its soft keys, beside it or under it, whichever leaves it larger; and the
    /// operator's fingers on it.</summary>
    public sealed class TerminalView : Control
    {
        private const int KeysShown = 12; //as the terminal says of itself

        private readonly TerminalPainter painter;
        private JObject screen;
        private string note = "";
        private Bitmap picture;
        private int page;
        private RectangleF maskPlace, pagerPlace, ackPlace;
        private const ushort AckKey = 0xFFFF; //the terminal's own: an alarm need not have a key to acknowledge it
        private readonly RectangleF[] keyPlaces = new RectangleF[KeysShown];

        //the press under way
        private bool isDown, isDownButton;
        private ushort downId;
        private RectangleF downPlace;

        public event Action<bool, ushort, KeyState> Key;
        public event Action<ushort> Field;

        public TerminalView(TerminalPainter painter)
        {
            this.painter = painter;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
        }

        /// <summary>Null: nothing to show but the note.</summary>
        public JObject Screen
        {
            get => screen;
            set { screen = value; Redraw(); }
        }

        /// <summary>What to say while there is no screen.</summary>
        public string Note
        {
            get => note;
            set { if (note == value) return; note = value; if (screen == null) Redraw(); }
        }

        private JArray Keys => screen?["keys"]?.Type == JTokenType.Object ? (JArray)screen["keys"]["keys"] : null;
        private int Pages => Math.Max(1, ((Keys?.Count ?? 0) + KeysShown - 1) / KeysShown);

        private void Redraw()
        {
            picture?.Dispose();
            picture = null;
            Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            End(KeyState.Aborted);
            Redraw();
        }

        //the mask is w x h; twelve keys in two columns beside it, or in two rows under it
        private void Arrange()
        {
            float w = (float)screen["w"], h = (float)screen["h"], pager = Pages > 1 ? 0.6f : 0;
            float side = Math.Min(Width / (w + w / 3), Height / h), under = Math.Min(Width / w, Height / (h + h / 3));
            float scale = Math.Max(side, under);
            bool isSide = side >= under;
            float mw = w * scale, mh = h * scale, all = isSide ? mw * 4 / 3 : mw;
            float left = (Width - all) / 2, top = isSide ? (Height - mh) / 2 : Math.Max(0, (Height - mh * 4 / 3) / 2);
            maskPlace = new RectangleF(left, top, mw, mh);
            float across = isSide ? mw / 6 : mw / (6 + pager), down = isSide ? mh / (6 + pager) : mh / 6;
            for (int i = 0; i < KeysShown; i++)
            {
                keyPlaces[i] = isSide ? new RectangleF(left + mw + i / 6 * across, top + i % 6 * down, across, down)
                    : new RectangleF(left + i % 6 * across, top + mh + i / 6 * down, across, down);
                keyPlaces[i].Inflate(-1.5f, -1.5f);
            }
            pagerPlace = Pages == 1 ? RectangleF.Empty : isSide ? new RectangleF(left + mw, top + 6 * down, mw / 3, pager * down)
                : new RectangleF(left + 6 * across, top + mh, pager * across, mh / 3);

            //on the last free places: up to three under the mask, two beside it
            ackPlace = RectangleF.Empty;
            if ((string)screen["kind"] != "alarm") return;
            int last = KeysShown - 1;
            while (last > 0 && KeyAt(last) != null) last--;
            ackPlace = keyPlaces[last];
            for (int i = last - 1; i >= Math.Max(last - (isSide ? 1 : 2), last / 6 * 6) && KeyAt(i) == null; i--) ackPlace = RectangleF.Union(ackPlace, keyPlaces[i]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (picture == null && Width > 0 && Height > 0)
            {
                picture = new Bitmap(Width, Height);
                using (Graphics g = Graphics.FromImage(picture)) Draw(g);
            }
            if (picture != null) e.Graphics.DrawImageUnscaled(picture, 0, 0);
            if (isDown) using (var pen = new Pen(Color.DarkOrange, 4)) e.Graphics.DrawRectangle(pen, downPlace.X, downPlace.Y, downPlace.Width, downPlace.Height);
        }

        private void Draw(Graphics g)
        {
            g.Clear(Color.FromArgb(45, 45, 48));
            if (screen == null)
            {
                using (var font = new Font("Tahoma", 14F))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(note, font, Brushes.White, new RectangleF(20, 20, Width - 40, Height - 40), format);
                return;
            }
            if (page >= Pages) page = 0;
            Arrange();
            painter.Paint(g, maskPlace, (float)screen["w"], (float)screen["h"], (string)screen["bg"], screen["items"]);
            JToken keys = screen["keys"];
            for (int i = 0; i < KeysShown; i++)
            {
                JToken key = KeyAt(i);
                if (key != null) painter.Paint(g, keyPlaces[i], (float)keys["w"], (float)keys["h"], (string)key["bg"], key["items"]);
                else using (var b = new SolidBrush(Keys == null ? Color.FromArgb(70, 70, 74) : TerminalPainter.ColorOf((string)keys["bg"], Color.Gray))) g.FillRectangle(b, keyPlaces[i]);
            }
            if (!ackPlace.IsEmpty)
            {
                g.FillRectangle(Brushes.ForestGreen, ackPlace);
                using (var font = new Font("Tahoma", 20F, FontStyle.Bold))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString("ACK", font, Brushes.White, ackPlace, format);
            }
            if (Pages > 1)
            {
                g.FillRectangle(Brushes.Gainsboro, pagerPlace);
                using (var font = new Font("Tahoma", 14F, FontStyle.Bold))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString((page + 1) + "/" + Pages, font, Brushes.Black, pagerPlace, format);
            }
        }

        private JToken KeyAt(int place)
        {
            int i = page * KeysShown + place;
            JToken key = Keys != null && i < Keys.Count ? Keys[i] : null;
            return key == null || key.Type == JTokenType.Null ? null : key;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || screen == null || isDown) return;
            if (pagerPlace.Contains(e.Location)) { page = (page + 1) % Pages; Redraw(); return; }
            if (ackPlace.Contains(e.Location)) { Begin(false, AckKey, ackPlace); return; }
            for (int i = 0; i < KeysShown; i++)
            {
                if (keyPlaces[i].Contains(e.Location) && KeyAt(i) != null) { Begin(false, (ushort)KeyAt(i)["o"], keyPlaces[i]); return; }
            }
            if (!maskPlace.Contains(e.Location)) return;
            float w = (float)screen["w"], h = (float)screen["h"], sx = maskPlace.Width / w, sy = maskPlace.Height / h;
            JToken hit = TerminalPainter.Hit(screen["items"], (e.X - maskPlace.X) / sx, (e.Y - maskPlace.Y) / sy);
            if (hit == null || !((bool?)hit["on"] ?? false)) return;
            if ((string)hit["kind"] == "input") Field?.Invoke((ushort)hit["o"]);
            else Begin(true, (ushort)hit["o"], new RectangleF(maskPlace.X + (float)hit["x"] * sx, maskPlace.Y + (float)hit["y"] * sy, (float)hit["w"] * sx, (float)hit["h"] * sy));
        }

        //a press always ends: released over the key, aborted when the finger slides off or is lost
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (isDown && !downPlace.Contains(e.Location)) End(KeyState.Aborted);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) End(KeyState.Released);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            //also comes just before the mouse-up of an ordinary release
            if (!Capture) End((MouseButtons & MouseButtons.Left) == 0 && downPlace.Contains(PointToClient(MousePosition)) ? KeyState.Released : KeyState.Aborted);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) End(KeyState.Aborted);
        }

        private void Begin(bool isButton, ushort id, RectangleF place)
        {
            isDown = true; isDownButton = isButton; downId = id; downPlace = place;
            Key?.Invoke(isButton, id, KeyState.Pressed);
            Invalidate();
        }

        private void End(KeyState state)
        {
            if (!isDown) return;
            isDown = false;
            Key?.Invoke(isDownButton, downId, state);
            Invalidate();
        }

        //a finger is a press at once: without this, Windows waits to see whether it is a long press (a right click)
        protected override void WndProc(ref Message m)
        {
            const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC, disablePressAndHold = 0x1, disableFlicks = 0x10000;
            if (m.Msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS) { m.Result = (IntPtr)(disablePressAndHold | disableFlicks); return; }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) picture?.Dispose();
            base.Dispose(disposing);
        }
    }
}
