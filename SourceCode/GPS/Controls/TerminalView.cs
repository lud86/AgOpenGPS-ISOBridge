using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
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
        private uint finger; //0: none

        public event Action<bool, ushort, KeyState> Key;
        public event Action<ushort> Field;

        public TerminalView(TerminalPainter painter)
        {
            this.painter = painter;
            watch.Tick += (s, e) => Watch();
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
            downAt = Environment.TickCount;
            Tell("+mouse " + e.Button);
            if (e.Button == MouseButtons.Left) Down(e.Location);
        }

        private void Down(Point at)
        {
            if (screen == null || isDown) return;
            if (pagerPlace.Contains(at)) { page = (page + 1) % Pages; Redraw(); return; }
            if (ackPlace.Contains(at)) { Begin(false, AckKey, ackPlace); return; }
            for (int i = 0; i < KeysShown; i++)
            {
                if (keyPlaces[i].Contains(at) && KeyAt(i) != null) { Begin(false, (ushort)KeyAt(i)["o"], keyPlaces[i]); return; }
            }
            if (!maskPlace.Contains(at)) return;
            float w = (float)screen["w"], h = (float)screen["h"], sx = maskPlace.Width / w, sy = maskPlace.Height / h;
            JToken hit = TerminalPainter.Hit(screen["items"], (at.X - maskPlace.X) / sx, (at.Y - maskPlace.Y) / sy);
            if (hit == null || !((bool?)hit["on"] ?? false)) return;
            if ((string)hit["kind"] == "input") BeginInvoke((Action)(() => Field?.Invoke((ushort)hit["o"])));
            else Begin(true, (ushort)hit["o"], new RectangleF(maskPlace.X + (float)hit["x"] * sx, maskPlace.Y + (float)hit["y"] * sy, (float)hit["w"] * sx, (float)hit["h"] * sy));
        }

        //a press always ends: released over the key, aborted when the finger slides off or is lost
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Move(e.Location);
        }

        private void Move(Point at)
        {
            if (isDown && !downPlace.Contains(at)) End(KeyState.Aborted);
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
            Tell("key " + downId + " " + state);
            Key?.Invoke(isDownButton, downId, state);
            Invalidate();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
        [DllImport("user32.dll")] private static extern bool SetWindowFeedbackSetting(IntPtr window, int feedback, uint flags, uint size, ref int isOn);

        [StructLayout(LayoutKind.Sequential)] private struct GestureConfig { public int Id, Want, Block; }
        [DllImport("user32.dll")] private static extern bool SetGestureConfig(IntPtr window, int reserved, int count, ref GestureConfig config, int size);

        /// <summary>What the operator's fingers do, for the log: a key that isn't held as it should be can be found out.</summary>
        public event Action<string> Touched;
        private long downAt;
        private void Tell(string what) => Touched?.Invoke(what + (what.StartsWith("+") ? "" : $" after {Environment.TickCount - downAt} ms"));

        //no waiting for a press-and-hold here, and none of its pictures: this window has no right click
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                SetProp(Handle, "MicrosoftTabletPenServiceProperty", (IntPtr)(0x1 | 0x8 | 0x10 | 0x10000));
                var none = new GestureConfig { Block = 1 }; //all gestures
                SetGestureConfig(Handle, 0, 1, ref none, Marshal.SizeOf(typeof(GestureConfig)));
                int off = 0;
                for (int feedback = 1; feedback <= 11; feedback++) SetWindowFeedbackSetting(Handle, feedback, 0, sizeof(int), ref off);
            }
            catch (EntryPointNotFoundException) { } //Windows 7
            catch (DllNotFoundException) { }
        }

        [DllImport("user32.dll")] private static extern bool GetPointerType(uint pointer, out int type);

        //A finger is a press at once and as long as it lasts. As a mouse, Windows would wait to see whether it is a long
        //press and make that a right click: the implement would never hear of a key held.
        private bool Finger(ref Message m)
        {
            const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247, WM_POINTERCAPTURECHANGED = 0x024C;
            const int mouse = 4, primary = 0x2000, canceled = 0x8000, slack = 12;
            if (m.Msg < WM_POINTERUPDATE || m.Msg > WM_POINTERCAPTURECHANGED) return false;
            uint word = (uint)m.WParam.ToInt64(), pointer = word & 0xFFFF;
            int flags = (int)(word >> 16);
            if (pointer != finger || m.Msg == WM_POINTERDOWN)
            {
                //All that a finger does stays here, also a second one's: whatever goes on to Windows comes back as a click,
                //or a right click after a long press.
                if (GetPointerType(pointer, out int type) && type == mouse) return false;
                if (m.Msg != WM_POINTERDOWN || (flags & primary) == 0) return true;
                //The first finger on the screen: the one before has left it, even if its end was never told (a window that
                //opened under it).
                if (finger != 0) { Lift("lost finger"); End(KeyState.Aborted); }
                finger = pointer;
                downAt = Environment.TickCount;
                heardAt = downAt; updates = 0;
                Tell($"+finger {pointer} {flags:X}");
                watch.Start();
                Down(PlaceOf(m.LParam));
                if (isDown) downPlace.Inflate(slack, slack); //a finger rolls a little
                return true;
            }
            switch (m.Msg)
            {
                case WM_POINTERUPDATE: heardAt = Environment.TickCount; updates++; Move(PlaceOf(m.LParam)); return true;
                case WM_POINTERUP: Lift($"-finger, {updates} moves,"); End((flags & canceled) != 0 ? KeyState.Aborted : KeyState.Released); return true;
                case WM_POINTERCAPTURECHANGED: Lift("finger taken"); End(KeyState.Aborted); return true;
                default: return false;
            }
        }

        private void Lift(string why) { finger = 0; watch.Stop(); Tell(why); }

        //A key moves the implement for as long as it is held: it may never stay down when the end of a touch isn't told. A
        //finger on the screen is heard of all the time; one that no longer is has gone.
        private const int SilentMs = 2000;
        private readonly Timer watch = new Timer { Interval = 100 };
        private long heardAt;
        private int updates;
        private void Watch()
        {
            if (finger == 0) { watch.Stop(); return; }
            if (Environment.TickCount - heardAt < SilentMs) return;
            Lift($"silent finger, {updates} moves,");
            End(KeyState.Aborted);
        }

        private Point PlaceOf(IntPtr lParam)
        {
            int at = (int)lParam.ToInt64();
            return PointToClient(new Point((short)(at & 0xFFFF), (short)(at >> 16)));
        }

        protected override void WndProc(ref Message m)
        {
            if (Finger(ref m)) { m.Result = IntPtr.Zero; return; }
            const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC, disablePressAndHold = 0x1, disableFlicks = 0x10000;
            if (m.Msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS) { m.Result = (IntPtr)(disablePressAndHold | disableFlicks); return; }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { picture?.Dispose(); watch.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
