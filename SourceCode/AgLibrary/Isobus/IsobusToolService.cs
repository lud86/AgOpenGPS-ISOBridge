// ISOBUS implement support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AgLibrary.Isobus
{
    /// <summary>What <see cref="IsobusToolService"/> needs of AgOpenGPS: its tool profiles and the tool in use.</summary>
    public interface IToolHost
    {
        /// <summary>No field open and no settings window: the tool may change.</summary>
        bool MayChangeTool { get; }
        string ActiveTool { get; }
        /// <summary>Of the tool in use; -1 when it has zones.</summary>
        int SectionCount { get; }
        bool IsTrailing { get; }
        /// <summary>m from the coupling back to the working line, for a trailing tool.</summary>
        double TrailingLength { get; }
        double Offset { get; }
        IEnumerable<string> ToolNames { get; }
        /// <summary>A new profile with this geometry; the tool in use is not touched.</summary>
        void CreateTool(string name, ImplementLayout layout);
        /// <summary>New geometry in an existing profile, its other settings kept.</summary>
        void UpdateTool(string name, ImplementLayout layout);
        bool LoadTool(string name);
        /// <summary>created, picked, updated, failed, field (one is open), nowidth (not said yet).</summary>
        void Say(string what, string tool);
    }

    /// <summary>
    /// Makes an AgOpenGPS tool of the ISOBUS implement that is connected, once, and picks that tool again each time the
    /// implement comes back; and says where each section of it works: the curve of a fertiliser spreader's pattern, and
    /// its one-sided width along a border. AOG-TaskController says that an implement is there (PGN 240) and keeps the
    /// description it was sent on disk; this service reads it there.
    /// <para>The operator's own changes to the tool are kept; a changed description is only offered.</para>
    /// All calls on one thread (the window's), except <see cref="Live"/>, which has a lock of its own.
    /// </summary>
    public sealed class IsobusToolService
    {
        public const string FileName = "isobus-tools.txt", LinesFileName = "isobus-lines.txt";
        private const long Never = long.MinValue / 2, AliveMs = 1500, SettleMs = 2000, GoneMs = 5000, WidthMs = 8000,
            SayingMs = 20000; // an implement that never stops changing its places is taken as it is
        private static readonly Regex WidthSaid = new Regex(@"Implement: .*\((\d{1,3}) sections, (\d{1,3}\.\d+) m\)");

        private sealed class Known { public string Name, Profile, Stamp; }
        private sealed class Found { public ImplementPool Pool; public ImplementLayout Layout; }
        private sealed class FileRead { public DateTime Written; public Found Found; }

        private readonly IToolHost _host;
        private readonly string _tcFolder, _file, _linesFile;
        private readonly Dictionary<string, string> _lines = new Dictionary<string, string>();
        private readonly Func<long> _now;
        private readonly Dictionary<string, FileRead> _read = new Dictionary<string, FileRead>();
        private readonly List<Known> _known;
        private readonly Dictionary<int, long> _counts = new Dictionary<int, long>(); // section counts heard, and when
        private long _heard = Never, _since = Never, _present = Never, _sections = Never, _saidAt = Never;
        private int _count = -1, _saidSections;
        private double _saidWidth;
        private Found _found;
        private bool _missing, _several, _settled;
        private string _activeThen = "";
        private bool _checked;
        private readonly HashSet<string> _recognised = new HashSet<string>(); // implements whose tool was picked on their address claim

        public IsobusToolService(IToolHost host, string dataFolder, string tcFolder = null, Func<long> now = null)
        {
            _host = host;
            _now = now ?? (() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
            _tcFolder = tcFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AOG-TaskController");
            _file = Path.Combine(dataFolder, FileName);
            Live = new LiveGeometry(_now);
            Rates = new LiveRates(_now);
            _known = ReadKnown();
            _linesFile = Path.Combine(dataFolder, LinesFileName);
            ReadLines();
        }

        public LiveGeometry Live { get; }
        public LiveRates Rates { get; }
        /// <summary>The implement in use, as it says it is now.</summary>
        public ImplementPool Pool => InUse ? _found.Pool : null;

        // ---- What it says ----

        /// <summary>"off" (no task controller), "none" (no implement), "reading", "missing" (no description), "several",
        /// "unusable" (its sections don't make one row of sixteen at most) or "found".</summary>
        public string Link => _now() - _heard >= AliveMs ? "off" : _several ? "several" : _found != null ? (_found.Layout.Usable ? "found" : "unusable")
            : _missing ? "missing" : _count >= 0 ? "reading" : "none";
        public string Name => _found?.Pool.Designator ?? "";
        public ImplementLayout Layout => _found?.Layout;
        /// <summary>Its tool's profile, "" while it has none.</summary>
        public string Profile => _found == null ? "" : KnownOf(_found)?.Profile ?? "";
        public bool InUse => _found != null && _found.Layout.Usable && Profile != "" && Profile == _host.ActiveTool && _host.SectionCount == _found.Layout.Widths.Count;
        public bool Changed { get { var k = _found == null ? null : KnownOf(_found); return k != null && !NoWidth(_found) && k.Stamp != _found.Layout.Stamp && !OneSided(k, _found); } }

        /// <summary>m behind the coupling, for each section, while the implement says so.</summary>
        public double[] Behind { get; private set; }
        /// <summary>m further back by the operator's own settings.</summary>
        public double Moved { get; private set; }
        /// <summary>Where the tool in use is by the implement's description, m behind the coupling.</summary>
        public double ToolBehind { get; private set; }
        /// <summary>How far each section works ahead of the tool in use (m; behind is negative); null: all in line.</summary>
        public double[] Ahead { get; private set; }
        /// <summary>The sections' edges (m from the tractor's line, + right; one more than there are sections) while the
        /// implement works wider or narrower on one side; null: the tool's own. The passes stay the tool's width apart.</summary>
        public double[] Edges { get; private set; }
        /// <summary>Where a spreader opens and where it closes, m behind the coupling, by the switching points of the fertiliser
        /// chosen in it; null: not known, both on the line of <see cref="Behind"/>.</summary>
        public LiveGeometry.Lines? Lines { get; private set; }
        /// <summary>They come from its times: its switching points weren't said for this fertiliser.</summary>
        public bool AreLinesTimed { get; private set; }
        public LiveGeometry.Times? Delays => _found == null ? null : Live.Delays(_found.Pool);

        // ---- What it hears ----

        /// <summary>A message from AOG-TaskController through AgIO: the section heartbeat (PGN 240) or a text (221).</summary>
        public void Heard(byte[] data)
        {
            if (data.Length < 7 || data[2] != 0x80 || data.Length < data[4] + 5) return;
            if (data[3] == 0xF0 && data[4] >= 2)
            {
                _heard = _now();
                _counts[data[6]] = _heard;
            }
            else if (data[3] == 0xDD && data[4] > 2)
            {
                // Said once when an implement connects: "Implement: ZA-TS (16 sections, 36.00 m)".
                var m = WidthSaid.Match(Encoding.UTF8.GetString(data, 7, data[4] - 2));
                if (!m.Success) return;
                _saidSections = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                _saidWidth = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                _saidAt = _now();
            }
        }

        /// <summary>Twice a second.</summary>
        public void Tick()
        {
            long now = _now();
            Recognise();
            bool alive = now - _heard < AliveMs;
            var counts = _counts.Where(c => c.Key > 0 && now - c.Value < AliveMs).Select(c => c.Key).ToList();
            int count = alive && counts.Count > 0 ? counts[0] : -1;
            // The task controller reports none for a moment while its implements reconnect.
            if (counts.Count > 0) _sections = now;
            else if (alive && _count > 0 && now - _sections < GoneMs) count = _count;
            _several = counts.Count > 1;
            if (count >= 0) _present = now;
            else if (now - _present > GoneMs) Forget();
            if (count >= 0 && (count != _count || _several))
            {
                Forget();
                _count = count; _since = now;
            }
            if (_count >= 0 && count >= 0 && !_several && _found == null && now - _since > (_several ? SettleMs : Expected(_count) ? 0 : SettleMs))
            {
                _found = Find(_count);
                _missing = _found == null;
                if (_found != null)
                {
                    var live = Said(_found.Pool);
                    // Still saying its sections: a tool made now would have some of them in the wrong place.
                    if (!Live.QuietFor(_found != null && Expected(_count) ? 500 : 1200) && now - _since < SayingMs) _found = null;
                    else if (live != null) _found = live;
                    // Its description has no width: wait for the one the task controller says, a moment later.
                    else if (NoWidth(_found))
                    {
                        if (_saidSections == _count && _saidAt > _since - 10000) _found = new Found { Pool = _found.Pool, Layout = ImplementLayout.From(_found.Pool, _saidWidth) };
                        else if (now - _since < WidthMs) _found = null;
                    }
                }
                if (_found != null) { _activeThen = _host.ActiveTool; _settled = false; }
            }
            // Taken at once because it was expected: the task controller may have written a new description since.
            if (_found != null && !_checked && now - _since > 2 * SettleMs)
            {
                _checked = true;
                var again = Find(_count);
                if (again != null && again.Pool != _found.Pool) _found = Said(again.Pool) ?? (NoWidth(again) ? _found : again);
            }
            // Another width set in the implement since: a changed description, offered like any other.
            if (_found != null && Live.Quiet)
            {
                var said = Said(_found.Pool);
                if (said != null && said.Layout.Stamp != _found.Layout.Stamp) _found = said;
            }
            if (_found != null && _found.Layout.Usable && !_settled)
            {
                string active = _host.ActiveTool;
                var known = KnownOf(_found);
                bool made = false;
                // Not while it may still say its width: a tool made without one would have the wrong passes.
                if (known == null && !NoWidth(_found)) { made = Create(_found); known = KnownOf(_found); }
                // Without a tool and without a width: wait for the implement to say it.
                if (active != _activeThen || known?.Profile == active) _settled = true; // the operator chose another, or it is there
                else if (known == null) _settled = !NoWidth(_found);
                else if (_host.MayChangeTool) { _settled = true; Load(known.Profile, made ? "created" : "picked"); }
            }
            // Not while the implement is still saying its new places.
            if (Live.Quiet || !InUse) { Ahead = Shift(); Edges = LiveEdges(); Lines = FindLines(); }
        }

        // An implement met before claims its address some seconds after it is switched on, long before the task controller has
        // read its description: its tool can be picked then. Once for each implement, and not when two of them are there.
        private void Recognise()
        {
            if (_found != null || _known.Count == 0) return;
            var there = _known.Where(k => ulong.TryParse(k.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong n) && Live.IsThere(n)).ToList();
            if (there.Count != 1 || _recognised.Contains(there[0].Name) || !_host.MayChangeTool) return;
            _recognised.Add(there[0].Name);
            var tool = there[0];
            if (tool.Profile == _host.ActiveTool || !_host.ToolNames.Contains(tool.Profile, StringComparer.OrdinalIgnoreCase)) return;
            Load(tool.Profile, "picked");
        }

        // The task controller's last description with this number of sections is of an implement that is on the bus.
        private bool Expected(int count) { var f = Find(count); return f != null && KnownOf(f) != null && Live.IsThere(f.Pool.Name); }

        /// <summary>The operator's press: picks the implement's tool, making it when there is none.</summary>
        public void Use()
        {
            if (_found == null || !_found.Layout.Usable) return;
            if (KnownOf(_found) == null && NoWidth(_found)) { _host.Say("nowidth", _found.Pool.Designator); return; }
            if (!_host.MayChangeTool) { _host.Say("field", ""); return; }
            bool made = KnownOf(_found) == null && Create(_found);
            var known = KnownOf(_found);
            if (known != null) { _settled = true; Load(known.Profile, made ? "created" : "picked"); }
        }

        /// <summary>The operator's press: the implement's new description goes in its tool.</summary>
        public void Update()
        {
            var known = _found == null || !_found.Layout.Usable ? null : KnownOf(_found);
            if (known == null) return;
            if (!_host.MayChangeTool) { _host.Say("field", ""); return; }
            try { _host.UpdateTool(known.Profile, _found.Layout); Remember(_found, known.Profile); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _host.Say("failed", known.Profile); return; }
            Load(known.Profile, "updated");
        }

        /// <summary>The operator renamed a tool: it stays its implement's.</summary>
        public void Renamed(string from, string to)
        {
            foreach (var k in _known.Where(k => k.Profile == from)) k.Profile = to;
            if (_activeThen == from) _activeThen = to;
            WriteKnown();
        }

        private void Load(string profile, string said) => _host.Say(_host.LoadTool(profile) ? said : "failed", profile);

        // The implement with the widths and places it says while connected, once it said them all. Its distance behind the
        // tractor isn't the tool's: a spreader's is where the fertiliser lands (Shift).
        private Found Said(ImplementPool pool)
        {
            var said = Live.Of(pool);
            if (said == null || said.AllSections.Any(s => s.Y == null || !(s.Width > 0))) return null;
            var booms = said.Booms.Zip(pool.Booms, (s, p) => s.With(s.Sections.Zip(p.Sections, (a, b) => new PoolSection(b.X, a.Y, a.Width, a.Number)).ToList())).ToList();
            return new Found { Pool = pool, Layout = ImplementLayout.From(said.With(booms, pool.ConnectorX)) };
        }

        private double[] Shift()
        {
            Behind = null; Moved = 0;
            var live = _found == null ? null : Live.Of(_found.Pool);
            if (live == null) return null;
            double hitch = live.ConnectorX ?? 0;
            Behind = live.AllSections.Select(s => (hitch - s.X.Value) / 1000).ToArray();
            if (!InUse || Behind.Length != _host.SectionCount) return null;
            // Counted from where the tool is by the implement's description. A trailing length that the operator changes
            // moves the tool, and the whole pattern with it, by the difference. A mounted tool has one length in
            // AgOpenGPS, from the axle: to the coupling for an implement that doesn't describe where it works.
            var f = _found.Layout;
            double tool = f.Mount == "trailing" ? f.TrailingHitch + f.ToolToPivot : f.Mount == "front" ? -f.FromHitch : f.FromHitch;
            if (_host.IsTrailing && f.Mount == "trailing") Moved = Math.Round(_host.TrailingLength - tool, 2);
            ToolBehind = tool;
            var ahead = Behind.Select(b => Math.Round(tool - b, 3)).ToArray();
            return ahead.All(a => Math.Abs(a) < 0.05) ? null : ahead;
        }

        // It says its switching points when a fertiliser is chosen or shown, not each time it connects: the last ones it said
        // with this same pattern are kept.
        private LiveGeometry.Lines? FindLines()
        {
            if (!InUse || Behind == null) return null;
            double? furthest = Live.Furthest(_found.Pool);
            if (furthest == null) return null;
            string key = string.Format(CultureInfo.InvariantCulture, "{0}\t{1:0.00}\t{2:0.00}", Hex(_found.Pool.Name), furthest, Behind.Max());
            var said = Live.SwitchLines(_found.Pool, _found.Layout.Width);
            AreLinesTimed = said == null;
            said = said ?? Live.TimedLines(_found.Pool);
            if (said != null)
            {
                string line = string.Format(CultureInfo.InvariantCulture, "{0:0.000}\t{1:0.000}", said.Value.On, said.Value.Off);
                if (!_lines.TryGetValue(key, out string had) || had != line)
                {
                    _lines[key] = line;
                    try { File.WriteAllLines(_linesFile, _lines.Select(l => l.Key + "\t" + l.Value)); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { } // only for the next start
                }
                return said;
            }
            AreLinesTimed = false;
            if (!_lines.TryGetValue(key, out string kept)) return null;
            var part = kept.Split('\t');
            if (!double.TryParse(part[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double on)
                || !double.TryParse(part[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double off)) return null;
            var lines = new LiveGeometry.Lines { On = on, Off = off };
            return LiveGeometry.Agree(lines, furthest, Live.Delays(_found.Pool)) ? lines : (LiveGeometry.Lines?)null;
        }

        private void ReadLines()
        {
            try
            {
                if (!File.Exists(_linesFile)) return;
                foreach (var p in File.ReadAllLines(_linesFile).Select(l => l.Split('\t')).Where(p => p.Length == 5)) _lines[p[0] + "\t" + p[1] + "\t" + p[2]] = p[3] + "\t" + p[4];
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static bool NoWidth(Found f) => f.Layout.Notes.Contains(ImplementLayout.NoteWidth);

        // One side works wider or narrower than the other for now: a spreader along a border, its headland control. The tool
        // stays as it is, and with it the distance between passes; only where the sections lie follows (LiveEdges).
        private static bool OneSided(Known known, Found f)
        {
            if (!f.Layout.Usable || !Made(known, out double[] made, out _)) return false;
            return made.Length == f.Layout.Widths.Count && Even(made) && !Even(f.Layout.Widths);
        }

        private static bool Even(IReadOnlyList<double> w) => Enumerable.Range(0, w.Count).All(i => Math.Abs(w[i] - w[w.Count - 1 - i]) < 0.03);

        // The widths and the offset its tool was made with.
        private static bool Made(Known known, out double[] widths, out double offset)
        {
            widths = null; offset = 0;
            var part = known.Stamp.Split('/');
            if (part.Length < 2 || !double.TryParse(part[1], NumberStyles.Float, CultureInfo.InvariantCulture, out offset)) return false;
            widths = part[0].Split(',').Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN).ToArray();
            return !widths.Any(double.IsNaN);
        }

        private double[] LiveEdges()
        {
            var known = InUse ? KnownOf(_found) : null;
            if (known == null || !OneSided(known, _found)) return null;
            Made(known, out _, out double made);
            // An offset the operator corrected moves these too.
            var w = _found.Layout.Widths;
            var edges = new double[w.Count + 1];
            edges[0] = Math.Round(_found.Layout.Offset + _host.Offset - made - _found.Layout.Width / 2, 3);
            for (int i = 0; i < w.Count; i++) edges[i + 1] = Math.Round(edges[i] + w[i], 3);
            return edges;
        }

        private void Forget() { _found = null; _checked = false; Behind = null; _missing = false; _count = -1; _settled = false; }

        /// <summary>The tool was made for an implement.</summary>
        public bool IsImplementTool(string profile) => _known.Any(k => k.Profile == profile);

        /// <summary>The tool made for an implement, by its NAME; null when there is none.</summary>
        public string ToolOf(ulong name) => _known.FirstOrDefault(k => k.Name == Hex(name))?.Profile;

        // Its tool, as long as that still exists.
        private Known KnownOf(Found f)
        {
            string name = Hex(f.Pool.Name);
            return _known.FirstOrDefault(k => k.Name == name && _host.ToolNames.Contains(k.Profile, StringComparer.OrdinalIgnoreCase));
        }

        private static string Hex(ulong name) => name.ToString("X16", CultureInfo.InvariantCulture);

        // The description the task controller wrote last among those with this number of sections: it writes an implement's
        // each time the implement connects.
        private Found Find(int count)
        {
            if (!Directory.Exists(_tcFolder)) return null;
            FileInfo best = null; Found found = null;
            foreach (var dir in new DirectoryInfo(_tcFolder).EnumerateDirectories())
            {
                if (!ulong.TryParse(dir.Name, NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
                var file = dir.EnumerateFiles("*.ddop").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                var f2 = file == null ? null : Read(file);
                if (f2 != null && f2.Pool.SectionCount == count && (best == null || file.LastWriteTimeUtc > best.LastWriteTimeUtc)) { best = file; found = f2; }
            }
            return found;
        }

        private Found Read(FileInfo file)
        {
            if (_read.TryGetValue(file.FullName, out var had) && had.Written == file.LastWriteTimeUtc) return had.Found;
            Found found = null;
            try
            {
                if (file.Length < 1 << 20)
                {
                    var pool = ImplementPool.Parse(File.ReadAllBytes(file.FullName));
                    found = new Found { Pool = pool, Layout = ImplementLayout.From(pool) };
                }
            }
            catch (InvalidDataException) { }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; } // being written: next time
            _read[file.FullName] = new FileRead { Written = file.LastWriteTimeUtc, Found = found };
            return found;
        }

        private bool Create(Found f)
        {
            string name = string.Concat(f.Pool.Designator.Select(c => char.IsControl(c) || "/\\:*?\"<>|".IndexOf(c) >= 0 ? '-' : c)).Trim(' ', '.');
            if (name.Length > 50) name = name.Substring(0, 50).TrimEnd();
            if (name.Length == 0) name = "ISOBUS " + Hex(f.Pool.Name);
            var existing = _host.ToolNames.ToList();
            string free = name;
            for (int i = 2; existing.Contains(free, StringComparer.OrdinalIgnoreCase); i++) free = name + " " + i.ToString(CultureInfo.InvariantCulture);
            try { _host.CreateTool(free, f.Layout); Remember(f, free); return true; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _host.Say("failed", free); return false; }
        }

        private void Remember(Found f, string profile)
        {
            _known.RemoveAll(k => k.Name == Hex(f.Pool.Name));
            _known.Add(new Known { Name = Hex(f.Pool.Name), Profile = profile, Stamp = f.Layout.Stamp });
            WriteKnown();
        }

        // One implement a line: its ISOBUS NAME, its tool and the geometry that tool was made with, tabs between.
        private List<Known> ReadKnown()
        {
            try
            {
                if (File.Exists(_file))
                    return File.ReadAllLines(_file).Select(l => l.Split('\t')).Where(p => p.Length == 3).Select(p => new Known { Name = p[0], Profile = p[1], Stamp = p[2] }).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return new List<Known>();
        }

        private void WriteKnown()
        {
            try { File.WriteAllLines(_file, _known.Select(k => k.Name + "\t" + k.Profile + "\t" + k.Stamp)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _host.Say("failed", FileName); }
        }
    }
}
