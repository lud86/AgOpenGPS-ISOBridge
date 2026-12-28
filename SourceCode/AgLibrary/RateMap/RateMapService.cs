// Variable rate support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AgLibrary.RateMap
{
    /// <summary>What is applied where the map has no value: off its zones, or in a zone without one.</summary>
    public enum NoValueDose { Last, Manual, Zero }

    /// <summary>A unit the doses are read and typed in: the setpoint DDI it belongs to, and the DDI's steps in one unit.</summary>
    public sealed class RateUnit
    {
        public string Id { get; }
        public int Ddi { get; }
        public double Steps { get; }
        private RateUnit(string id, int ddi, double steps) { Id = id; Ddi = ddi; Steps = steps; }

        // ISO 11783-11: DDI 1 in 0.01 mm³/m² (1 L/ha = 100 mm³/m²), DDI 6 in 1 mg/m² (1 kg/ha = 100 mg/m²), DDI 11 in 0.001/m².
        public static readonly RateUnit[] All =
        {
            new RateUnit("L/ha", 1, 10_000), new RateUnit("m³/ha", 1, 10_000_000),
            new RateUnit("kg/ha", 6, 100), new RateUnit("t/ha", 6, 100_000),
            new RateUnit("grains/m²", 11, 1_000), new RateUnit("grains/ha", 11, 0.1), new RateUnit("x1000 grains/ha", 11, 100),
        };
        public static RateUnit Find(string id) => All.FirstOrDefault(u => u.Id == id);
    }

    /// <summary>
    /// Variable rate from prescription maps (lud86 fork): finds the doses under the implement and sends them to
    /// AOG-TaskController, which puts them on the ISOBUS. The TC reads no map itself; its docs/PROTOCOL.md calls the
    /// sender of these messages "RateController" (source 0x70), and one sender at a time may use them.
    /// <para>
    /// A doser is one rate element of an implement (a bin, a tank, a boom), as the TC lists them. Each has a map of its
    /// own in each field, with its column, unit, percentage and dose where the map has no value, and is turned on and
    /// off by itself. The TC has five rate channels, so five dosers at most are on at once, each on a channel of its own.
    /// </para>
    /// <para>
    /// What goes out (to the TC's own address, from the module socket, so its answers come back there): PGN 244, the
    /// five channels, every 2 s, so the TC lists the implements' dosers (PGN 246) and the page knows them; for each doser
    /// that is on, PGN 242 with its setpoint, on change and every second; PGN 247 when a doser is not on its channel.
    /// Nothing touches an implement before the operator turns a doser on, and none turns itself on: not at start, not
    /// with a field.
    /// </para>
    /// <para>
    /// Off: DDI 158 = 0 for 5 s, which hands the doser back its own rate. No position for 3 s: nothing is sent, and the
    /// TC puts the implement on its default rate, with its alarm. The field closed, or the implement gone for 15 s: off.
    /// </para>
    /// Threads: everything under <see cref="_lock"/>. The GPS cycle's worker gives the position, the UDP thread the
    /// TC's answers, the host loop the commands, a 100 ms timer sends; maps are read from disk on the pool.
    /// </summary>
    public sealed class RateMapService : IDisposable
    {
        public const byte Source = 0x70;
        public const int Channels = 5;
        private const byte TcSource = 0x80, PgnProcessData = 242, PgnChannelInfo = 244, PgnActuals = 245, PgnImplements = 246, PgnAssign = 247;
        private const int RxStateDdi = 158, HandBack = 0, AskAgain = 1, OffMap = 2;
        private const int InfoMs = 2000, ResendMs = 1000, FixMs = 3000, ReleaseMs = 5000, GoneMs = 15000, ListMs = 6000, AssignMs = 2000;
        private const long Never = long.MinValue / 2;
        /// <summary>In the field's folder: for each doser &lt;key&gt;.json, its map, and &lt;key&gt;.settings.json.</summary>
        private const string Folder = "ratemaps";

        /// <summary>A row of the TC's list.</summary>
        private sealed class Element
        {
            public ulong Name;
            public int Number, Ddi, Mode, Resolved, State, Flags;
            public string Label, Implement;
            public string Key => Name.ToString("X16", CultureInfo.InvariantCulture) + "-" + Number + "-" + Ddi;
            public bool Applying => (Flags & 1) != 0;
        }

        private sealed class Doser
        {
            public string Key;
            public int Ddi;
            public Element Now;                 // null while the TC doesn't list it
            public PlacedRateMap Map;
            public int Version, Load, Column;
            public RateUnit Unit;
            public double Percent = 100, Manual;
            public NoValueDose NoValue = NoValueDose.Last;
            public string Notice = "", Where = "";
            public bool On, Ask;
            public int Channel;                  // 1-5 while on
            public long SeenAt = Never, SentAt = Never, AssignAt = Never, ActualAt = Never, SentValue = -1;
            public double? LastMapValue, Target, Actual;
        }

        /// <summary>What a TC channel is used for: a doser that is on, or one being handed back.</summary>
        private sealed class Channel { public string Key = ""; public int Ddi; public long ReleaseUntil = Never, SentAt = Never; }

        private readonly object _lock = new object();
        private readonly Action<byte[]> _send;
        private readonly Func<bool> _isTcHeard;
        private readonly Func<long> _now;
        private readonly Func<bool> _otherSender;
            private string _fieldDir;
        private Func<double, double, (double E, double N)> _toField;
        private readonly Dictionary<string, Doser> _dosers = new Dictionary<string, Doser>(); // of the open field, by key
        private int _nextVersion;                                   // never the same for two maps, whatever the doser

        private readonly Dictionary<int, Element> _rows = new Dictionary<int, Element>();
        private List<Element> _elements = new List<Element>();
        private int _generation = -1;
        private long _listAt = Never;

        private readonly Channel[] _channels = Enumerable.Range(0, Channels).Select(_ => new Channel()).ToArray();
        private readonly int[] _infoDdi = { -1, -1, -1, -1, -1 };
        private long _infoAt = Never, _otherAt = Never, _fixAt = Never;
        private bool _other;
        private double _e, _n;

        /// <param name="send">A message for AOG-TaskController.</param>
        /// <param name="isTcHeard">It is there.</param>
        /// <param name="now">Milliseconds, for tests.</param>
        /// <param name="otherSender">Whether RateController runs on this computer, for tests.</param>
        public RateMapService(Action<byte[]> send, Func<bool> isTcHeard, Func<long> now = null, Func<bool> otherSender = null)
        {
            _send = send; _isTcHeard = isTcHeard;
            _now = now ?? (() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
            _otherSender = otherSender ?? RateControllerRuns;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                // The implement's own rate, not the TC's 3 s alarm.
                foreach (var d in _dosers.Values.Where(d => d.On)) { Send(Value(RxStateDdi, HandBack, d.Channel)); d.On = false; }
            }
        }

        // Windows: RateController beside us would be a second sender, and the TC would jump between the two.
        private static bool RateControllerRuns()
        {
            try
            {
                var found = Process.GetProcessesByName("RateController");
                foreach (var p in found) p.Dispose();
                return found.Length > 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { return false; }
        }

        // ---- The field, its dosers and their maps ----

        /// <summary>The open field's folder, null when none is; and latitude and longitude to its metres east and north.</summary>
        public void SetField(string dir, Func<double, double, (double E, double N)> toField)
        {
            lock (_lock)
            {
                if (dir == _fieldDir && toField == _toField) return;
                foreach (var d in _dosers.Values) { TurnOff(d, ""); d.Load++; }
                _dosers.Clear();
                _fieldDir = dir;
                _toField = toField;
                MeetDosers();
            }
        }

        // The dosers the TC lists, each made once a field and given its map from the field's folder.
        private void MeetDosers()
        {
            foreach (var d in _dosers.Values) d.Now = null;
            foreach (var e in _elements)
            {
                if (!_dosers.TryGetValue(e.Key, out var d))
                {
                    d = new Doser { Key = e.Key, Ddi = e.Ddi, Unit = RateUnit.All.First(u => u.Ddi == e.Ddi) };
                    _dosers[e.Key] = d;
                    if (_fieldDir != null) LoadMap(d, _fieldDir, _toField);
                }
                d.Now = e;
                d.SeenAt = _now();
            }
        }

        private void LoadMap(Doser d, string dir, Func<double, double, (double E, double N)> toField)
        {
            int load = ++d.Load;
            var path = Path.Combine(dir, Folder, d.Key + ".json");
            // Off the caller's thread: a big map takes a moment to read.
            var read = Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(path)) return;
                    PlacedRateMap placed;
                    using (var f = File.OpenRead(path)) placed = RateMapData.Read(f).Place(toField);
                    lock (_lock)
                    {
                        if (load != d.Load) return; // another field, or another map, since
                        SetMap(d, placed);
                        ReadSettings(d, Path.ChangeExtension(path, ".settings.json"));
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException
                    || ex is InvalidOperationException || ex is InvalidDataException || ex is RateMapException || ex is NullReferenceException || ex is InvalidCastException || ex is FormatException)
                {
                    lock (_lock) if (load == d.Load) d.Notice = "unreadable";
                }
            });
            Loading = Task.WhenAll(Loading, read);
        }

        /// <summary>The maps being read (tests wait on it).</summary>
        public Task Loading { get; private set; } = Task.FromResult(0);

        private void SetMap(Doser d, PlacedRateMap map)
        {
            d.Map = map;
            d.Version = ++_nextVersion;
            d.Column = map?.Data.GuessColumn() ?? 0;
            d.Percent = 100; d.Manual = 0; d.NoValue = NoValueDose.Last;
            d.LastMapValue = null; d.Target = null; d.Where = "";
        }

        private static void ReadSettings(Doser d, string path)
        {
            try
            {
                var o = JObject.Parse(File.ReadAllText(path));
                int column = d.Map.Data.Columns.ToList().IndexOf((string)o["column"] ?? "");
                if (column >= 0) d.Column = column;
                if (RateUnit.Find((string)o["unit"] ?? "") is RateUnit u && u.Ddi == d.Ddi) d.Unit = u;
                double percent = (double)o["percent"], manual = (double)o["manual"];
                if (percent >= 0 && percent <= 200) d.Percent = percent;
                if (manual >= 0 && Fits(d, manual)) d.Manual = manual;
                if (Enum.TryParse<NoValueDose>((string)o["noValue"], out var nv) && Enum.IsDefined(typeof(NoValueDose), nv)) d.NoValue = nv;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException || ex is FormatException || ex is InvalidCastException) { }
        }

        private void SaveSettings(Doser d)
        {
            if (_fieldDir == null || d.Map == null) return;
            var o = new JObject { ["column"] = d.Map.Data.Columns[d.Column], ["unit"] = d.Unit.Id, ["percent"] = d.Percent, ["manual"] = d.Manual, ["noValue"] = d.NoValue.ToString() };
            byte[] text = Encoding.UTF8.GetBytes(o.ToString());
            WriteFile(Path.Combine(_fieldDir, Folder, d.Key + ".settings.json"), s => s.Write(text, 0, text.Length));
        }

        private static void WriteFile(string path, Action<Stream> write)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var scratch = path + ".tmp";
            using (var f = File.Create(scratch)) { write(f); f.Flush(true); }
            File.Delete(path);
            File.Move(scratch, path);
        }

        // ---- The page ----

        /// <summary>Take a map in for one doser in the open field. Returns "" or the refusal's code.</summary>
        public string Import(string key, IReadOnlyList<(string Name, byte[] Bytes)> files)
        {
            Doser d; string dir; Func<double, double, (double E, double N)> toField; int load;
            lock (_lock)
            {
                if (!_dosers.TryGetValue(key, out d)) return "notool";
                if (d.On) return "on";
                if (_fieldDir == null) return "nofield";
                dir = _fieldDir; toField = _toField; load = d.Load;
            }
            try
            {
                var placed = RateMapReader.Read(files).Place(toField);
                if (placed.DistanceFromOrigin() > 5000) return "far";
                lock (_lock)
                {
                    if (d.On) return "on";
                    if (load != d.Load) return "nofield"; // closed meanwhile
                    WriteFile(Path.Combine(dir, Folder, d.Key + ".json"), placed.Data.Write);
                    d.Load++;
                    SetMap(d, placed);
                    d.Notice = "";
                    SaveSettings(d);
                }
                return "";
            }
            catch (RateMapException ex) { return ex.Code; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return "save"; }
        }

        /// <summary>A command from the screen in control: arg is the doser's key, then a tab and the value where
        /// there is one. Unknown ones and bad values are ignored.</summary>
        public void Command(string cmd, string arg)
        {
            lock (_lock)
            {
                if (cmd == "ratemap.allOff") { foreach (var x in _dosers.Values) TurnOff(x, ""); return; }
                int tab = arg.IndexOf('\t');
                var value = tab < 0 ? "" : arg.Substring(tab + 1);
                if (!_dosers.TryGetValue(tab < 0 ? arg : arg.Substring(0, tab), out var d)) return;
                bool number = double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && MapProjection.IsFinite(v);
                switch (cmd)
                {
                    case "ratemap.on": TurnOn(d); return;
                    case "ratemap.off": TurnOff(d, ""); return;
                    case "ratemap.ask": if (d.On) d.Ask = true; return;
                    case "ratemap.percent" when number && v >= 0 && v <= 200: d.Percent = v; break;
                    case "ratemap.manual" when number && v >= 0 && Fits(d, v): d.Manual = v; break;
                    case "ratemap.noValue" when Enum.TryParse<NoValueDose>(value, out var nv) && Enum.IsDefined(typeof(NoValueDose), nv): d.NoValue = nv; break;
                    // What the numbers mean changes only while nothing is sent.
                    case "ratemap.column" when !d.On && number && d.Map != null && v >= 0 && v < d.Map.Data.Columns.Count:
                        d.Column = (int)v; d.Version = ++_nextVersion; d.LastMapValue = null; break;
                    case "ratemap.unit" when !d.On && RateUnit.Find(value) is RateUnit u && u.Ddi == d.Ddi: d.Unit = u; break;
                    case "ratemap.remove" when !d.On && _fieldDir != null:
                        try
                        {
                            File.Delete(Path.Combine(_fieldDir, Folder, d.Key + ".json"));
                            File.Delete(Path.Combine(_fieldDir, Folder, d.Key + ".settings.json"));
                        }
                        catch (DirectoryNotFoundException) { }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { d.Notice = "save"; return; }
                        d.Load++; SetMap(d, null); d.Notice = "";
                        return;
                    default: return;
                }
                try { SaveSettings(d); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { d.Notice = "save"; }
            }
        }

        private static bool Fits(Doser d, double dose) => dose * d.Unit.Steps <= int.MaxValue;

        private void TurnOn(Doser d)
        {
            if (d.On || _other) return;
            d.Notice = d.Map == null || _fieldDir == null ? "nomap" : d.Now == null ? "notool"
                : !(d.Map.Data.Range(d.Column) is ValueTuple<double, double> range) || !Fits(d, range.Item2 * 2) ? "values" : "";
            if (d.Notice.Length > 0) return;
            // The channel it had, if it is still its own; else a free one; else one being handed back is not taken.
            long now = _now();
            int channel = Array.FindIndex(_channels, c => c.Key == d.Key);
            if (channel < 0) channel = Array.FindIndex(_channels, c => c.Key.Length == 0);
            if (channel < 0) { d.Notice = "channels"; return; }
            _channels[channel].Key = d.Key; _channels[channel].Ddi = d.Ddi; _channels[channel].ReleaseUntil = Never;
            d.Channel = channel + 1;
            d.On = true; d.Ask = false; d.SentValue = -1; d.Actual = null;
            d.SeenAt = now; // the count to "gone" starts here
            d.SentAt = d.AssignAt = Never;
            _infoAt = Never;
        }

        private void TurnOff(Doser d, string notice)
        {
            if (!d.On) return;
            d.On = false; d.Notice = notice; d.Actual = null;
            var c = _channels[d.Channel - 1];
            c.ReleaseUntil = _now() + ReleaseMs; c.SentAt = Never;
            d.Channel = 0;
        }

        // ---- Position and dose ----

        /// <summary>The implement's position on the field plane, each GPS cycle.</summary>
        public void SetPosition(bool valid, double easting, double northing)
        {
            if (!valid || !MapProjection.IsFinite(easting) || !MapProjection.IsFinite(northing)) return;
            lock (_lock) { _e = easting; _n = northing; _fixAt = _now(); }
        }

        // The dose here, in the operator's unit; null with Where = "default": the implement's own default rate
        // (the last dose asked for, and the map not entered yet).
        private void FindDose(Doser d)
        {
            int zone = d.Map.ZoneAt(_e, _n);
            if (zone >= 0 && d.Map.Data.Zones[zone].Values[d.Column] is double v)
            {
                d.LastMapValue = v;
                (d.Where, d.Target) = ("map", v * d.Percent / 100);
                return;
            }
            if (d.NoValue == NoValueDose.Zero) (d.Where, d.Target) = ("zero", 0.0);
            else if (d.NoValue == NoValueDose.Manual) (d.Where, d.Target) = ("manual", d.Manual); // as typed: the percentage is the map's
            else if (d.LastMapValue is double last) (d.Where, d.Target) = ("last", last * d.Percent / 100);
            else (d.Where, d.Target) = ("default", (double?)null);
        }

        // ---- To the task controller ----

        /// <summary>One step of the sender; the timer calls it every 100 ms.</summary>
        public void Tick()
        {
            lock (_lock)
            {
                long now = _now();
                if (now - _otherAt >= 5000)
                {
                    _otherAt = now;
                    _other = _otherSender();
                    if (_other) foreach (var d in _dosers.Values) TurnOff(d, "other");
                }
                if (now - _listAt > ListMs && _elements.Count > 0) { _elements = new List<Element>(); _rows.Clear(); _generation = -1; MeetDosers(); }
                bool fix = now - _fixAt < FixMs;
                foreach (var d in _dosers.Values)
                {
                    if (d.On && now - d.SeenAt > GoneMs) TurnOff(d, "gone");
                    if (d.Map != null && fix) FindDose(d); else { d.Target = null; d.Where = d.Map != null ? "gps" : ""; }
                }
                if (_other || !_isTcHeard()) return;

                // A channel is let go once its doser has been handed back.
                foreach (var c in _channels)
                    if (c.Key.Length > 0 && c.ReleaseUntil != Never && now >= c.ReleaseUntil) { c.Key = ""; c.Ddi = 0; c.ReleaseUntil = Never; }

                bool changed = false;
                for (int i = 0; i < Channels; i++) changed |= _channels[i].Ddi != _infoDdi[i];
                if (changed || now - _infoAt >= InfoMs)
                {
                    _infoAt = now;
                    for (int i = 0; i < Channels; i++) { _infoDdi[i] = _channels[i].Ddi; Send(ChannelInfo(i + 1, _channels[i].Ddi)); }
                }
                for (int i = 0; i < Channels; i++)
                {
                    var c = _channels[i];
                    if (c.ReleaseUntil == Never || now - c.SentAt < ResendMs) continue;
                    c.SentAt = now;
                    Send(Value(RxStateDdi, HandBack, i + 1));
                }
                foreach (var d in _dosers.Values) if (d.On && d.Now != null) SendDose(d, now, fix);
            }
        }

        private void SendDose(Doser d, long now, bool fix)
        {
            // Other dosers the TC has on this channel would get this dose too: not until it has taken them off.
            var strays = _elements.Where(e => e.Key != d.Key && e.Resolved == d.Channel).ToList();
            if (now - d.AssignAt >= AssignMs)
            {
                d.AssignAt = now;
                // The TC puts a doser that is the only one of its kind on the channel of that kind by itself.
                bool alone = _elements.Count(e => e.Ddi == d.Ddi) == 1;
                if (d.Now.Resolved != d.Channel && (!alone || d.Now.Mode != 0)) Send(Assign(d.Now, 1, d.Channel));
                // One that is on asks for its own channel itself.
                foreach (var s in strays) if (!_dosers[s.Key].On) Send(Assign(s, 2, 0));
            }
            if (strays.Count > 0 || !fix) return; // no position: the TC goes to the default rate by itself after 3 s
            if (d.Ask) { d.Ask = false; Send(Value(RxStateDdi, AskAgain, d.Channel)); }

            long value = d.Target is double t ? (long)Math.Round(Math.Max(0, Math.Min(t * d.Unit.Steps, int.MaxValue))) : -2;
            if (value == d.SentValue && now - d.SentAt < ResendMs) return;
            d.SentValue = value; d.SentAt = now;
            Send(value >= 0 ? Value(d.Ddi, (int)value, d.Channel) : Value(RxStateDdi, OffMap, d.Channel));
        }

        private void Send(byte[] packet) => _send(packet);

        private static byte[] Packet(byte pgn, params byte[] body)
        {
            var p = new byte[body.Length + 6];
            p[0] = 0x80; p[1] = 0x81; p[2] = Source; p[3] = pgn; p[4] = (byte)body.Length;
            body.CopyTo(p, 5);
            int crc = 0;
            for (int i = 2; i < p.Length - 1; i++) crc += p[i];
            p[p.Length - 1] = (byte)crc;
            return p;
        }

        private static byte[] ChannelInfo(int channel, int ddi)
            => Packet(PgnChannelInfo, new[] { (byte)channel, (byte)ddi, (byte)(ddi >> 8) }
                .Concat(ddi != 0 ? Encoding.UTF8.GetBytes("AgOpenGPS " + channel) : new byte[0]).ToArray());

        private static byte[] Value(int ddi, int value, int channel)
            => Packet(PgnProcessData, (byte)ddi, (byte)(ddi >> 8), (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24), (byte)channel);

        // mode 1: channel; mode 2: none, the implement's own rate.
        private static byte[] Assign(Element e, byte mode, int channel)
        {
            var b = new byte[14];
            BinaryPrimitives.WriteUInt64LittleEndian(b, e.Name);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), (ushort)e.Number);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), (ushort)e.Ddi);
            b[12] = mode; b[13] = (byte)channel;
            return Packet(PgnAssign, b);
        }

        // ---- From the task controller ----

        /// <summary>A message from the TC: a channel's actual rate (PGN 245), or a row of its list of dosers (246).</summary>
        public void Heard(byte[] data)
        {
            if (data.Length < 6 || data[2] != TcSource || data.Length < data[4] + 6) return;
            var b = data.Skip(5).Take(data[4]).ToArray();
            lock (_lock)
            {
                if (data[3] == PgnImplements) { ReadImplement(b); return; }
                // A channel's actual rate, valid, in the DDI that goes with the setpoint's (the next number).
                if (data[3] != PgnActuals || b.Length < 15 || (b[14] & 1) == 0) return;
                foreach (var d in _dosers.Values)
                    if (d.On && d.Channel == b[0] && BitConverter.ToUInt16(b, 1) == d.Ddi + 1)
                    {
                        d.Actual = BitConverter.ToInt32(b, 3) / d.Unit.Steps;
                        d.ActualAt = _now();
                    }
            }
        }

        private void ReadImplement(byte[] b)
        {
            if (b.Length < 4) return;
            int generation = BitConverter.ToUInt16(b, 0), row = b[2], rows = b[3];
            if (generation != _generation) { _generation = generation; _rows.Clear(); }
            if (rows == 0) { _listAt = _now(); _elements = new List<Element>(); MeetDosers(); return; }
            if (b.Length < 24 || b.Length < 24 + b[23]) return;
            _rows[row] = new Element
            {
                Name = BitConverter.ToUInt64(b, 4), Number = BitConverter.ToUInt16(b, 12), Ddi = BitConverter.ToUInt16(b, 14),
                Mode = b[16], Resolved = b[18], State = b[19], Flags = b[20],
                Label = Encoding.UTF8.GetString(b, 24, b[23]).Trim('\0', ' '), Implement = Encoding.UTF8.GetString(b, 24 + b[23], b.Length - 24 - b[23]).Trim('\0', ' '),
            };
            if (_rows.Count < rows) return;
            _listAt = _now();
            _elements = _rows.OrderBy(r => r.Key).Select(r => r.Value).Where(x => x.Ddi == 1 || x.Ddi == 6 || x.Ddi == 11)
                .GroupBy(x => x.Key).Select(g => g.First()).ToList();
            MeetDosers();
        }

        // ---- For the screens ----

        /// <summary>A copy of a doser's state, for the page.</summary>
        public sealed class DoserState
        {
            /// <summary>Short: what tells it from the others of its implement.</summary>
            public string Short;
            public int Element, RateDdi;
            public string Key, Name, Tool, Notice, Where, Unit, MapName = "";
            public int State, Version, Column, Zones;
            public bool On, Ours, Applying;
            public double Percent, Manual;
            public NoValueDose NoValue;
            public string[] Units;
            public IReadOnlyList<string> Columns = new string[0];
            public PlacedRateMap Map;
            public double? Min, Max, Dose, Actual;
        }

        public bool OtherSender { get { lock (_lock) return _other; } }
        public bool HasField { get { lock (_lock) return _fieldDir != null; } }

        /// <summary>In the TC's order, then those that are on and not listed just now.</summary>
        public List<DoserState> State()
        {
            lock (_lock)
            {
                var list = _elements.Where(e => _dosers.ContainsKey(e.Key)).Select(e => _dosers[e.Key])
                    .Concat(_dosers.Values.Where(d => d.On && d.Now == null)).Select(d =>
                    {
                        var range = d.Map?.Data.Range(d.Column);
                        return new DoserState
                        {
                            Element = d.Now?.Number ?? -1, RateDdi = d.Ddi, Key = d.Key, Name = d.Now?.Label ?? "", Tool = d.Now?.Implement ?? "", State = d.Now?.State ?? 0,
                            Ours = d.On && d.Now?.Resolved == d.Channel, Applying = d.Now?.Applying == true, On = d.On, Notice = d.Notice, Where = d.Where,
                            Version = d.Version, Unit = d.Unit.Id, Units = RateUnit.All.Where(u => u.Ddi == d.Ddi).Select(u => u.Id).ToArray(),
                            Percent = d.Percent, Manual = d.Manual, NoValue = d.NoValue, Map = d.Map, Column = d.Column,
                            MapName = d.Map?.Data.Name ?? "", Zones = d.Map?.Data.Zones.Count ?? 0, Columns = d.Map?.Data.Columns ?? new string[0],
                            Min = range?.Min, Max = range?.Max, Dose = d.Map == null ? null : d.Target,
                            Actual = d.On && _now() - d.ActualAt < 3000 ? d.Actual : null,
                        };
                    }).ToList();
                foreach (var tool in list.GroupBy(d => d.Tool))
                {
                    var names = DoserNames.Short(tool.Select(d => d.Name).ToList());
                    int i = 0;
                    foreach (var d in tool) d.Short = names[i++];
                }
                return list;
            }
        }
    }
}
