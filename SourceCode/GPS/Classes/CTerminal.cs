using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Media;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgLibrary.Logging;
using AgLibrary.VirtualTerminal;
using AgOpenGPS.Controls;
using AgOpenGPS.Forms.Isobus;
using AgOpenGPS.Properties;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS
{
    /// <summary>
    /// The ISOBUS virtual terminal inside AgOpenGPS: the implement's own screens beside the map, and joysticks (AUX-N).
    /// On the bus through the ISOBridge of the ECU, whose address AgIO tells (PGN 249). Hiding the screens leaves the
    /// terminal at work, or the implement and the joysticks would stop.
    /// Threads: the window's, but for the engine's and the bridge's callbacks, which only hand over.
    /// </summary>
    public sealed class CTerminal : IDisposable
    {
        private const string Rival = "AgISOVirtualTerminal";

        private readonly FormGPS mf;
        private readonly TerminalPainter painter = new TerminalPainter();
        private TerminalEngine engine;
        private IsoBridgeClient bridge;
        private IPAddress address;
        private AuxMemory memory;
        private bool isLinked, isRival;
        private string failure = "";
        private int ticks;
        private JObject screen, workingSets;
        private string refusal = ""; //why the last screen was refused, while none is shown
        private List<JToken> alarms = new List<JToken>();
        private Form entry;
        private int entryId = -1;

        public CTerminal(FormGPS _f)
        {
            mf = _f;
            Panel = new TerminalPanel(this, painter) { Visible = false };
        }

        public TerminalPanel Panel { get; }
        public TerminalEngine Engine => engine;
        /// <summary>The last "aux" message: joysticks, functions, assignments. Null before the first.</summary>
        public JObject Aux { get; private set; }
        /// <summary>A joystick's input was moved, in learn mode: unit and object id.</summary>
        public event Action<ulong, ushort> Moved;
        public event Action AuxChanged;
        public bool IsOn => Settings.Default.setTerminal_isOn;
        public bool IsShown => Settings.Default.setTerminal_isShown;
        /// <summary>1 to 32, as implements number terminals.</summary>
        public int Number => Settings.Default.setTerminal_number;

        /// <summary>Pixels across, as the implements are told. One that has finer pictures sends those.</summary>
        public static readonly int[] MaskSizes = { 480, 600, 720 };
        public int MaskSize => MaskSizes.Contains(Settings.Default.setTerminal_mask) ? Settings.Default.setTerminal_mask : MaskSizes[0];

        #region Life

        /// <summary>Every 125 ms.</summary>
        public void Tick()
        {
            if (++ticks % 4 != 0) return;
            if (IsOn && engine == null && ticks % 16 == 0) Start();
            if (engine == null) { ShowState(); return; }

            bool up = bridge != null && bridge.IsConnected;
            if (up != isLinked)
            {
                isLinked = up;
                engine.Link(up);
                Log.EventWriter(up ? "Terminal: on the bus" : "Terminal: ISOBridge lost");
            }
            foreach (AuxMemory.Item item in memory.Due(Aux, Environment.TickCount))
            {
                engine.Assign(item.Implement, item.Function, item.Unit, item.Input, false,
                    result => Log.EventWriter($"Joystick assignment given back: {item.Implement:X16} {item.Function}: {result}"));
            }
            ShowState();
        }

        /// <summary>AgIO says where the bridge is.</summary>
        public void SetBridge(IPAddress ip)
        {
            if (ip.Equals(address)) return;
            address = ip;
            if (engine != null) Connect();
        }

        public void Show(bool isShown)
        {
            Settings.Default.setTerminal_isShown = isShown;
            if (isShown) Settings.Default.setTerminal_isOn = true;
            Settings.Default.Save();
            if (isShown && engine == null) Start();
            mf.LayoutTerminal();
            ShowState();
        }

        /// <summary>Off: AgISOVirtualTerminal or the tractor's own terminal does the job.</summary>
        public void SetOn(bool isOn, int number, int maskSize)
        {
            Settings.Default.setTerminal_mask = maskSize;
            Settings.Default.setTerminal_isOn = isOn;
            if (number != Number) Settings.Default.setTerminal_address = 0; //another NAME: from the beginning
            Settings.Default.setTerminal_number = number;
            Settings.Default.Save();
            Stop();
            if (isOn) Start(); else Show(false);
        }

        private void Start()
        {
            isRival = IsRunning(Rival);
            if (isRival || engine != null) return;
            if (string.IsNullOrEmpty(RegistrySettings.baseDirectory)) return;
            if (memory == null) memory = new AuxMemory(Path.Combine(RegistrySettings.baseDirectory, "isobus-joysticks.txt"));
            var made = new TerminalEngine(Path.Combine(RegistrySettings.baseDirectory, MaskSize == MaskSizes[0] ? "VtPools" : "VtPools" + MaskSize), (id, data, length) => bridge?.Send(id, data, length)) { MaskSize = (ushort)MaskSize };
            made.Message += json => Heard(made, json);
            made.Image += (id, width, height, rgba) => Later(made, () => painter.AddImage(id, width, height, rgba));
            //implements ask the time every few seconds: that would push all else out of the log
            made.Log += text => { if (!text.Contains("NACK-ing PGN request")) Log.EventWriter("Terminal: " + text); };
            made.Claimed += at => Later(made, () =>
            {
                Log.EventWriter("Terminal: address " + at);
                if (at == Settings.Default.setTerminal_address) return;
                Settings.Default.setTerminal_address = at;
                Settings.Default.Save();
            });
            int last = Settings.Default.setTerminal_address;
            try
            {
                made.Start((byte)(Number - 1), (byte)(last > 0 && last < 248 ? last : 0));
            }
            catch (InvalidOperationException e)
            {
                if (failure != e.Message) Log.EventWriter("Terminal: " + e.Message);
                failure = e.Message;
                return;
            }
            failure = "";
            engine = made;
            Connect();
        }

        private void Connect()
        {
            bridge?.Dispose();
            bridge = null;
            if (address == null) return;
            TerminalEngine to = engine;
            try
            {
                bridge = new IsoBridgeClient(address, "AgOpenGPS-VT", (id, packet, at, length) => to.Receive(id, packet, at, length));
            }
            catch (SocketException e) { Log.EventWriter("Terminal: " + e.Message); }
        }

        private void Stop()
        {
            entry?.Close();
            TerminalEngine was = engine;
            engine = null;
            was?.Dispose();
            bridge?.Dispose();
            bridge = null;
            isLinked = false;
            screen = null; workingSets = null; Aux = null; refusal = "";
            Panel.ShowNotice("", false);
            alarms.Clear();
            Panel.View.Screen = null;
            AuxChanged?.Invoke();
        }

        public void Dispose()
        {
            Stop();
        }

        private static bool IsRunning(string name)
        {
            Process[] found = Process.GetProcessesByName(name);
            foreach (Process p in found) p.Dispose();
            return found.Length > 0;
        }

        #endregion

        #region From the engine

        private void Later(TerminalEngine from, Action call)
        {
            if (!mf.IsHandleCreated || mf.IsDisposed) return;
            try { mf.BeginInvoke((MethodInvoker)(() => { if (engine == from) call(); })); }
            catch (InvalidOperationException) { } //the window is closing
        }

        private void Heard(TerminalEngine from, string json)
        {
            //read here: a screen is long, and the window has a map to draw
            JObject m = JObject.Parse(json);
            Later(from, () => Handle(m));
        }

        private void Handle(JObject m)
        {
            switch ((string)m["type"])
            {
                case "screen":
                    screen = (string)m["ws"] == null || (string)m["kind"] == null ? null : m;
                    if (screen != null) refusal = "";
                    Panel.View.Screen = screen;
                    break;

                case "workingSets":
                    workingSets = m;
                    Panel.ShowImplements(Implements, (string)m["active"]);
                    break;

                case "alarms":
                    List<JToken> list = m["list"].ToList();
                    bool isNew = list.Any(a => !alarms.Any(b => (string)b["ws"] == (string)a["ws"] && (int)b["mask"] == (int)a["mask"]));
                    alarms = list;
                    //an alarm is seen, whatever was hidden or shown
                    if (isNew)
                    {
                        engine?.Activate(AuxMemory.Name(list.OrderBy(a => (int)a["priority"]).First()["ws"]));
                        if (!IsShown) Show(true);
                    }
                    break;

                case "notice": Tell(m); break;

                case "edit": Edit(m); break;

                case "aux":
                    Aux = m;
                    AuxChanged?.Invoke();
                    break;

                case "auxInput":
                    Moved?.Invoke(AuxMemory.Name(m["unit"]), (ushort)m["i"]);
                    break;

                case "audio": Beep((int)m["activations"], (int)m["frequency"], (int)m["on"], (int)m["off"]); break;

                case "identify":
                    mf.TimedMessageBox(3000, "Terminal ISOBUS", "Terminal n° " + Number);
                    break;
            }
            ShowState();
        }

        private void Tell(JObject m)
        {
            string what = (string)m["what"], tool = mf.isobusTool?.Service?.ToolOf(AuxMemory.Name(m["ws"]));
            string text = TerminalNotice.Text(what, tool ?? "L'outil à l'adresse " + (int)m["address"], (int)m["errors"], (int)m["pool"], (int)m["object"]);
            Log.EventWriter("Terminal: " + text + " [" + m["ws"] + " " + m["errors"] + " " + m["pool"] + " " + m["object"] + " " + m["parent"] + "]");
            if (what == "rejected") refusal = text;
            if (what != "rejected" || screen != null) Panel.ShowNotice(text, what == "rejected"); //else it is in the middle, for want of a screen
        }

        /// <summary>The implements (and joysticks) with screens of their own.</summary>
        public List<JToken> Implements => workingSets == null ? new List<JToken>() : workingSets["list"].Where(w => (bool?)w["selectable"] != false).ToList();

        /// <summary>"" while there is a screen to show.</summary>
        public string State
        {
            get
            {
                if (isRival) return "AgISOVirtualTerminal est ouvert.\r\nFerme-le : un seul terminal à la fois.";
                if (failure != "") return "Le terminal n'a pas pu démarrer.\r\n" + failure;
                if (!IsOn) return "Terminal arrêté.";
                if (address == null) return "En attente de l'adresse du boîtier.\r\nAgIO doit être ouvert, avec ISOBridge choisi dans sa fenêtre ISOBUS.";
                if (bridge != null && bridge.IsFull) return "Le boîtier a déjà quatre programmes reliés.";
                if (!isLinked) return "Pas de réponse du boîtier (" + address + ").";
                if (screen != null) return "";
                if (refusal != "") return refusal;
                JToken loading = workingSets?["list"].FirstOrDefault(w => (string)w["state"] != "ready");
                if (loading == null) return "Aucun outil sur ce terminal (n° " + Number + ").";
                return (string)loading["state"] == "failed" ? "Les écrans de l'outil n'ont pas pu être lus."
                    : "Chargement des écrans de l'outil" + ((string)loading["state"] == "transferring" ? $" : {(int)loading["progress"]} %" : "...");
            }
        }

        private void ShowState()
        {
            Panel.View.Note = State;
        }

        //Control Audio Signal: the implement's beeps, made as a sound of their own
        private SoundPlayer player;
        private void Beep(int times, int hertz, int on, int off)
        {
            player?.Stop();
            player?.Dispose();
            player = null;
            if (times <= 0 || on <= 0) return;
            const int rate = 22050;
            hertz = Math.Max(200, Math.Min(hertz, 8000));
            times = Math.Min(times, 20);
            int sounding = rate * Math.Min(on, 3000) / 1000, silent = rate * Math.Min(off, 3000) / 1000, length = Math.Min(rate * 20, times * (sounding + silent));
            var wave = new MemoryStream();
            var w = new BinaryWriter(wave);
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + length); w.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate); w.Write((short)1); w.Write((short)8);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(length);
            for (int i = 0; i < length; i++) w.Write((byte)(128 + (i % (sounding + silent) < sounding ? 60 * Math.Sin(2 * Math.PI * hertz * i / rate) : 0)));
            wave.Position = 0;
            player = new SoundPlayer(wave);
            player.Play();
        }

        #endregion

        #region Entering a value

        //the field the operator touched, or that the implement opened
        private void Edit(JObject m)
        {
            if (m["o"] == null || m["o"].Type == JTokenType.Null)
            {
                //closed by the implement, or its screen changed under it
                entryId = -1;
                Form open = entry;
                entry = null;
                open?.Close();
                return;
            }
            int id = (int)m["o"];
            if (id == entryId || engine == null) return;
            entryId = id;
            //after this message: the entry window runs a loop of its own
            mf.BeginInvoke((MethodInvoker)(() => Enter(m, (ushort)id)));
        }

        private void Enter(JObject m, ushort id)
        {
            if (entryId != id || engine == null) return;
            bool isEntered = false;
            switch ((string)m["kind"])
            {
                case "bool":
                    engine.SetNumber(id, (int)m["value"] != 0 ? 0u : 1u, Said);
                    isEntered = true;
                    break;

                case "number":
                    double scale = (double)m["scale"], offset = (double)m["offset"];
                    int decimals = (int)m["decimals"];
                    double Shown(double raw) => Math.Round((raw + offset) * scale, Math.Min(decimals, 10));
                    double a = Shown((double)m["min"]), b = Shown((double)m["max"]);
                    using (var form = new FormNumeric(Math.Min(a, b), Math.Max(a, b), Shown((double)m["value"])))
                    {
                        if (Ask(form) && scale != 0)
                        {
                            double raw = Math.Round(form.ReturnValue / scale - offset);
                            engine.SetNumber(id, (uint)Math.Max((double)m["min"], Math.Min((double)m["max"], raw)), Said);
                            isEntered = true;
                        }
                    }
                    break;

                case "string":
                    using (var form = new FormKeyboard((string)m["value"] ?? ""))
                    {
                        if (Ask(form))
                        {
                            string text = form.ReturnString ?? "";
                            int most = (int)m["length"];
                            engine.SetString(id, text.Length > most ? text.Substring(0, most) : text, Said);
                            isEntered = true;
                        }
                    }
                    break;

                case "list":
                    using (var form = new FormTerminalList(m, painter))
                    {
                        if (Ask(form))
                        {
                            engine.SetNumber(id, (uint)form.Choice, Said);
                            isEntered = true;
                        }
                    }
                    break;
            }
            if (!isEntered && entryId == id) engine?.Escape();
            if (entryId == id) entryId = -1;
        }

        private bool Ask(Form form)
        {
            entry = form;
            bool ok = form.ShowDialog(mf) == DialogResult.OK;
            //closed by the implement meanwhile: nothing to enter it in
            ok = ok && entry == form && engine != null;
            entry = null;
            return ok;
        }

        private void Said(int result)
        {
            if (result == 1) return;
            TerminalEngine from = engine;
            if (from == null) return;
            Later(from, () =>
            {
                from.Escape();
                mf.TimedMessageBox(2000, "Terminal ISOBUS", "Valeur refusée par l'outil.");
            });
        }

        #endregion

        #region Joysticks

        /// <summary>The operator's choice for a function; unit 0: none.</summary>
        public void Assign(ulong implement, ushort function, ulong unit, ushort input, Action<int> done)
        {
            TerminalEngine to = engine;
            if (to == null) return;
            to.Assign(implement, function, unit, input, true, result => Later(to, () =>
            {
                if (result == 1) memory.Set(implement, function, unit, input);
                Log.EventWriter($"Joystick: {implement:X16} {function} <- {unit:X16} {input}: {result}");
                done(result);
            }));
        }

        public void ShowJoysticks()
        {
            using (var form = new FormJoysticks(this, painter)) form.ShowDialog(mf);
        }

        #endregion
    }
}
