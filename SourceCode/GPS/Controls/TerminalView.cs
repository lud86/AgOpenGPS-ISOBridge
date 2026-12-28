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
    public sealed class TerminalView : Control, IMessageFilter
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
        private uint finger, outside; //0: none

        public event Action<bool, ushort, KeyState> Key;
        public event Action<ushort> Field;

        public TerminalView(TerminalPainter painter)
        {
            this.painter = painter;
            watch.Tick += (s, e) => Watch();
            Application.AddMessageFilter(this);
            hold.Tick += (s, e) => { hold.Stop(); End(KeyState.Released); };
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
            isResized = true;
            End(KeyState.Aborted);
            isResized = false;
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
            if (IsFingersClick()) return;
            if (e.Button == MouseButtons.Right && SoftKeyAt(e.Location) is int key && IsLongKey((ushort)key)) { IsLongNext = true; Down(e.Location); return; }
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
            if (finger != 0) return;
            Move(e.Location);
        }

        private void Move(Point at)
        {
            if (isDown && !downPlace.Contains(at)) End(KeyState.Aborted);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (finger == 0 && e.Button == MouseButtons.Left) End(KeyState.Released);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            //also comes just before the mouse-up of an ordinary release
            if (!Capture && finger == 0) End((MouseButtons & MouseButtons.Left) == 0 && downPlace.Contains(PointToClient(MousePosition)) ? KeyState.Released : KeyState.Aborted);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) End(KeyState.Aborted);
        }

        private void Begin(bool isButton, ushort id, RectangleF place)
        {
            if (IsLongNext) { IsLongNext = false; LongUsed?.Invoke(isButton ? null : KeyName(id)); hold.Start(); }
            isDown = true; isDownButton = isButton; downId = id; downPlace = place;
            Key?.Invoke(isButton, id, KeyState.Pressed);
            Invalidate();
        }

        private void End(KeyState state)
        {
            if (!isDown) return;
            //a long press asked for by the button goes on after the finger; it ends by itself, or with the screen
            if (hold.Enabled && Visible && !isResized) return;
            hold.Stop();
            isDown = false;
            Tell("key " + downId + " " + state);
            Key?.Invoke(isDownButton, downId, state);
            Invalidate();
        }

        [DllImport("user32.dll")] private static extern bool GetTouchInputInfo(IntPtr touch, int count, [In, Out] TouchInput[] inputs, int size);
        [DllImport("user32.dll")] private static extern bool CloseTouchInputHandle(IntPtr touch);
        [DllImport("user32.dll")] private static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr window, ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetMessageExtraInfo();

        [StructLayout(LayoutKind.Sequential)]
        private struct TouchInput { public int X, Y; public IntPtr Source; public uint Id, Flags, Mask, Time; public IntPtr Extra; public uint Width, Height; }

        /// <summary>What the operator's fingers do, for the log: a key that isn't held as it should be can be found out.</summary>
        public event Action<string> Touched;
        private long downAt;
        private void Tell(string what) => Touched?.Invoke(what + (what.StartsWith("+") ? "" : $" after {Environment.TickCount - downAt} ms"));

        [DllImport("user32.dll")] private static extern bool GetPointerType(uint pointer, out int type);

        //A finger is a press at once and as long as it lasts. As a mouse, Windows would wait to see whether it is a long
        //press and make that a right click: the implement would never hear of a key held.
        private bool Finger(ref Message m)
        {
            const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247, WM_POINTERCAPTURECHANGED = 0x024C;
            const int mouse = 4, primary = 0x2000, canceled = 0x8000;
            if (m.Msg < WM_POINTERUPDATE || m.Msg > WM_POINTERCAPTURECHANGED) return false;
            uint word = (uint)m.WParam.ToInt64(), pointer = word & 0xFFFF;
            int flags = (int)(word >> 16);
            //All that a finger does stays here, also a second one's: whatever goes on to Windows comes back as a click.
            if (GetPointerType(pointer, out int type) && type == mouse) return false;
            fingerAt = Environment.TickCount;
            if (m.Msg == WM_POINTERDOWN)
            {
                //Windows can give a finger near an edge to the neighbour: that press belongs to the map's buttons
                if (!ClientRectangle.Contains(PlaceOf(m.LParam))) { outside = pointer; Tell("+finger outside"); return false; }
                if (pointer == outside) outside = 0;
                if ((flags & primary) != 0) FingerDown(pointer, PlaceOf(m.LParam), "pointer");
            }
            else if (pointer == outside && outside != 0) return false;
            else if (pointer != finger) return true;
            else if (m.Msg == WM_POINTERUPDATE) FingerMove(PlaceOf(m.LParam));
            else if (m.Msg == WM_POINTERUP) FingerUp((flags & canceled) == 0);
            else if (m.Msg == WM_POINTERCAPTURECHANGED) FingerUp(false);
            else return false;
            return true;
        }

        //the older messages: what comes when Windows gives no pointers
        private void Touches(ref Message m)
        {
            const uint move = 1, down = 2, up = 4, primary = 0x10, ofTouch = 0x10000;
            var inputs = new TouchInput[(int)(m.WParam.ToInt64() & 0xFFFF)];
            if (!GetTouchInputInfo(m.LParam, inputs.Length, inputs, Marshal.SizeOf(typeof(TouchInput)))) return;
            CloseTouchInputHandle(m.LParam);
            fingerAt = Environment.TickCount;
            foreach (TouchInput t in inputs)
            {
                uint id = t.Id | ofTouch;
                var at = new Point(t.X / 100, t.Y / 100);
                try { PhysicalToLogicalPointForPerMonitorDPI(Handle, ref at); } catch (EntryPointNotFoundException) { }
                at = PointToClient(at);
                if ((t.Flags & down) != 0) { if ((t.Flags & primary) != 0) FingerDown(id, at, "touch"); }
                else if (id != finger) continue;
                else if ((t.Flags & up) != 0) FingerUp(true);
                else if ((t.Flags & move) != 0) FingerMove(at);
            }
        }

        //What Windows sends while the screen is touched here, and to which window: each kind once a second, for the log.
        private readonly Dictionary<int, long> traced = new Dictionary<int, long>();
        bool IMessageFilter.PreFilterMessage(ref Message m)
        {
            int id = m.Msg;
            bool isTouch = id >= 0x0240 && id <= 0x0252 || id == 0x0119 || id == 0x011A || id == 0x02CC, isButton = id >= 0x0201 && id <= 0x0206 || id == 0x007B;
            if (!isTouch && !isButton || !Visible || !IsHandleCreated) return false;
            if (m.HWnd != Handle && !ClientRectangle.Contains(PointToClient(MousePosition)) && (id < 0x0245 || !ClientRectangle.Contains(PlaceOf(m.LParam)))) return false;
            long now = Environment.TickCount;
            if (traced.TryGetValue(id, out long last) && now - last < 1000) return false;
            traced[id] = now;
            string to = m.HWnd == Handle ? "here" : FromHandle(m.HWnd)?.GetType().Name ?? "another window";
            Tell($"+message {id:X4} {m.WParam.ToInt64():X} to {to}, extra {GetMessageExtraInfo().ToInt64() & 0xFFFFFFFF:X}");
            return false;
        }

        private void FingerDown(uint id, Point at, string by)
        {
            //the one before has left the screen, even if its end was never told (a window that opened under it)
            if (finger != 0) { Lift("lost finger"); End(KeyState.Aborted); }
            finger = id;
            downAt = heardAt = Environment.TickCount; updates = 0;
            Tell("+finger by " + by);
            watch.Start();
            Down(at);
            if (isDown) downPlace.Inflate(12, 12); //a finger rolls a little
        }

        private void FingerMove(Point at) { heardAt = Environment.TickCount; updates++; Move(at); }

        private void FingerUp(bool isWhole)
        {
            Lift($"-finger{(isWhole ? "" : " taken")}, {updates} moves,");
            if (!isWhole && isDown && Environment.TickCount - downAt > 300 && IsLongKey(downId)) { hold.Start(); return; } //Windows took a finger that stayed
            End(isWhole ? KeyState.Released : KeyState.Aborted);
        }

        #region Keys that are held

        /// <summary>The keys the operator said take a long press, by implement and what is drawn on them: an implement has
        /// another key in each of its menus for the same thing, with the same picture. On these a finger
        /// that stays counts as one even where Windows only makes a right click of it, when it is lifted. Never on others:
        /// a key that moves the machine must not begin when the finger leaves.</summary>
        public HashSet<string> LongKeys { get; } = new HashSet<string>();
        public string KeyName(ushort id)
        {
            //the objects and their places; not the numbers of the pictures, which are only of today
            IEnumerable<string> drawn = Keys?.FirstOrDefault(k => k.Type != JTokenType.Null && (int)k["o"] == id)?["items"]
                ?.Where(i => (string)i["t"] != "clip" && (string)i["t"] != "unclip").Select(i => $"{i["t"]}:{i["o"]}:{i["x"]}:{i["y"]}");
            string drawing = drawn == null ? "" : string.Join(",", drawn);
            return NumberName(id, drawing);
        }
        private string NumberName(ushort id, string drawing = "") => (string)screen?["ws"] + " " + (drawing != "" ? drawing : id.ToString());

        private bool IsLongKey(ushort id)
        {
            if (LongKeys.Contains(KeyName(id))) return true;
            //kept by its number, by the version before
            if (!LongKeys.Remove(NumberName(id))) return false;
            LongKeys.Add(KeyName(id));
            LongKeysChanged?.Invoke();
            return true;
        }
        public event Action LongKeysChanged;

        //the soft key at a place; null: none
        private int? SoftKeyAt(Point at)
        {
            if (screen == null) return null;
            for (int i = 0; i < KeysShown; i++) if (keyPlaces[i].Contains(at) && KeyAt(i) != null) return (int)KeyAt(i)["o"];
            return null;
        }

        #endregion

        private long fingerAt = -100000;

        //the click that Windows makes of a finger that was heard here already
        private bool IsFingersClick()
        {
            if (finger != 0) return true;
            return Environment.TickCount - fingerAt < 1500 && (GetMessageExtraInfo().ToInt64() & 0xFFFFFF00) == 0xFF515700;
        }

        private void Lift(string why) { finger = 0; watch.Stop(); Tell(why); }

        //A key moves the implement for as long as it is held: it may never stay down when the end of a touch isn't told. A
        //finger on the screen is heard of all the time; one that no longer is has gone.
        private const int SilentMs = 3000;
        private readonly Timer watch = new Timer { Interval = 100 };
        private long heardAt;
        private int updates;
        private void Watch()
        {
            if (finger == 0) { watch.Stop(); return; }
            if (Environment.TickCount - heardAt < SilentMs && FindForm()?.CanFocus != false) return; //or a window opened over it
            Lift($"silent finger, {updates} moves,");
            End(KeyState.Aborted);
        }

        /// <summary>The next key touched is held for two seconds, however short the touch: for a touch screen that gives no
        /// long presses.</summary>
        public bool IsLongNext { get; set; }
        public event Action<string> LongUsed;
        private readonly Timer hold = new Timer { Interval = 2000 };
        private bool isResized;

        private Point PlaceOf(IntPtr lParam)
        {
            int at = (int)lParam.ToInt64();
            return PointToClient(new Point((short)(at & 0xFFFF), (short)(at >> 16)));
        }

        protected override void WndProc(ref Message m)
        {
            if (Finger(ref m)) { m.Result = IntPtr.Zero; return; }
            if (m.Msg == 0x0240) { Touches(ref m); m.Result = IntPtr.Zero; return; } //WM_TOUCH
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Application.RemoveMessageFilter(this); picture?.Dispose(); watch.Dispose(); hold.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
