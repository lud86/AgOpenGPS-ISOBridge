using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AgLibrary.Isobus;
using NUnit.Framework;

namespace AgLibrary.Tests.Isobus
{
    /// <summary>The ISOBUS implement's description read, turned into a tool made once, and a spreader's pattern followed.</summary>
    [TestFixture]
    public class IsobusToolTests
    {
        // ---- A description, as the implement sends it ----

        internal sealed class Pool
        {
            private readonly MemoryStream _b = new MemoryStream();
            private int _id = 1, _number;
            public Pool(ulong name, string designator, bool v4 = true)
            {
                Head("DVC", 0); Text(designator); Text("1.0"); Raw(BitConverter.GetBytes(name)); Text("SN"); Raw(new byte[14]);
                if (v4) Text("ext");
            }
            private void Raw(byte[] b) => _b.Write(b, 0, b.Length);
            private void Head(string tag, int id) { Raw(Encoding.ASCII.GetBytes(tag)); U16(id); }
            private void U16(int v) => Raw(new[] { (byte)v, (byte)(v >> 8) });
            private void Text(string s) { var b = Encoding.UTF8.GetBytes(s); _b.WriteByte((byte)b.Length); Raw(b); }
            /// <param name="says">DDI, value, DDI, value...</param>
            public int Element(int type, string text, int parent, params int[] says)
            {
                var ids = new List<int>();
                for (int i = 0; i < says.Length; i += 2)
                {
                    Head("DPT", ++_id); U16(says[i]); Raw(BitConverter.GetBytes(says[i + 1])); Text("p"); U16(0xFFFF);
                    ids.Add(_id);
                }
                Head("DPD", ++_id); U16(141); _b.WriteByte(1); _b.WriteByte(8); Text("state"); U16(0xFFFF);
                ids.Add(_id);
                Head("DVP", ++_id); Raw(new byte[9]); Text("m");
                int id = ++_id;
                Head("DET", id); _b.WriteByte((byte)type); Text(text); U16(_number++); U16(parent); U16(ids.Count);
                foreach (int i in ids) U16(i);
                return id;
            }
            public Pool Boom(int root, string name, int x, params int[] widths)
            {
                int f = Element(2, name, root, 134, x, 67, widths.Sum()), left = -widths.Sum() / 2;
                foreach (int w in widths) { Element(4, "s", f, 134, x, 135, left + w / 2, 67, w); left += w; }
                return this;
            }
            public byte[] Bytes => _b.ToArray();
        }

        private static ImplementLayout Layout(Pool p) => ImplementLayout.From(ImplementPool.Parse(p.Bytes));
        private static int[] Eight => Enumerable.Repeat(750, 8).ToArray();

        [TestCase(true)]
        [TestCase(false)]
        public void A_mounted_tool_is_read_as_it_is(bool v4)
        {
            var p = new Pool(42, "Pulvé", v4);
            int root = p.Element(1, "d", 0);
            p.Element(6, "c", root, 157, 3, 134, 0);
            p.Boom(root, "Rampe", -1800, 6000, 3000, 6000);
            var pool = ImplementPool.Parse(p.Bytes);
            var l = ImplementLayout.From(pool);
            Assert.That(pool.Name, Is.EqualTo(42UL));
            Assert.That(pool.Designator, Is.EqualTo("Pulvé"));
            Assert.That(l.Widths, Is.EqualTo(new[] { 6.0, 3, 6 }));
            Assert.That(l.Mount, Is.EqualTo("rear"));
            Assert.That(l.FromHitch, Is.EqualTo(1.8));
            Assert.That(l.Usable, Is.True);
            Assert.That(l.Notes, Is.Empty);
        }

        [Test]
        public void Rows_over_each_other_or_in_another_order_are_left_alone()
        {
            var p = new Pool(1, "Semoir");
            int root = p.Element(1, "d", 0);
            p.Boom(root, "Engrais", -1500, 3000, 3000).Boom(root, "Graine", -2500, Eight);
            Assert.That(Layout(p).Usable, Is.False);
            p = new Pool(1, "x");
            int f = p.Element(2, "f", p.Element(1, "d", 0));
            p.Element(4, "right", f, 135, 2000, 67, 2000); p.Element(4, "left", f, 135, -1000, 67, 4000);
            Assert.That(Layout(p).Usable, Is.False);
        }

        [Test]
        public void A_towed_tool_off_centre()
        {
            var p = new Pool(1, "x");
            int root = p.Element(1, "d", 0);
            p.Element(6, "c", root, 157, 1, 134, 4200);
            p.Element(4, "s", p.Element(2, "f", root), 134, -800, 135, 500, 67, 3000);
            var l = Layout(p);
            Assert.That(l.Mount, Is.EqualTo("trailing"));
            Assert.That(new[] { l.TrailingHitch, l.ToolToPivot, l.Offset }, Is.EqualTo(new[] { 4.2, 0.8, 0.5 }));
        }

        [Test]
        public void A_damaged_description_is_refused_at_any_length()
        {
            var p = new Pool(1, "x"); p.Boom(p.Element(1, "d", 0), "f", 0, Eight);
            var all = p.Bytes;
            for (int n = 0; n < all.Length; n++)
                try { ImplementPool.Parse(all.Take(n).ToArray()); } catch (InvalidDataException) { }
            Assert.Throws<InvalidDataException>(() => ImplementPool.Parse(all.Take(all.Length - 3).ToArray()));
        }

        // ---- The tool made once ----

        private sealed class Host : IToolHost
        {
            public readonly Dictionary<string, ImplementLayout> Tools = new Dictionary<string, ImplementLayout> { { "Default", null } };
            public readonly List<string> Told = new List<string>();
            public bool MayChangeTool { get; set; } = true;
            public string ActiveTool { get; set; } = "Default";
            public int SectionCount => Tools[ActiveTool]?.Widths.Count ?? 3;
            public bool IsTrailing => Tools[ActiveTool]?.Mount == "trailing";
            public double TrailingLength { get; set; }
            public double Offset => Tools[ActiveTool]?.Offset ?? 0;
            public IEnumerable<string> ToolNames => Tools.Keys;
            public void CreateTool(string name, ImplementLayout layout) => Tools.Add(name, layout);
            public void UpdateTool(string name, ImplementLayout layout) => Tools[name] = layout;
            public bool LoadTool(string name) { ActiveTool = name; return true; }
            public void Say(string what, string tool) => Told.Add(what);
        }

        private string _dir;
        private Host _host;
        private long _now;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _host = new Host();
            _now = 100000;
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_dir, true);

        private IsobusToolService Service() => new IsobusToolService(_host, _dir, Path.Combine(_dir, "tc"), () => _now);

        private void Write(ulong name, byte[] pool)
        {
            string folder = Path.Combine(_dir, "tc", name.ToString(CultureInfo.InvariantCulture)), file = Path.Combine(folder, "L.ddop");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, pool);
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 26).AddSeconds(name + (ulong)_now / 1000));
        }

        private void Write(ulong name, int[] widths, string designator = "Pulvé 6/m")
        {
            var p = new Pool(name, designator);
            Write(name, p.Boom(p.Element(1, "d", 0), "f", -1500, widths).Bytes);
        }

        private void Run(IsobusToolService s, int sections, int ms = 4000)
        {
            for (int t = 0; t < ms; t += 500)
            {
                _now += 500;
                int n = 2 + (sections + 7) / 8;
                var data = new byte[6 + n];
                data[0] = 0x80; data[1] = 0x81; data[2] = 0x80; data[3] = 0xF0; data[4] = (byte)n; data[6] = (byte)sections;
                s.Heard(data);
                s.Tick();
            }
        }

        [Test]
        public void The_tool_is_made_once_and_picked_again()
        {
            Write(7, Eight);
            Run(Service(), 8);
            Assert.That(_host.ActiveTool, Is.EqualTo("Pulvé 6-m"));
            _host.ActiveTool = "Default";
            Run(Service(), 8);
            Assert.That(_host.ActiveTool, Is.EqualTo("Pulvé 6-m"));
            Assert.That(_host.Tools, Has.Count.EqualTo(2));
            Assert.That(_host.Told, Is.EqualTo(new[] { "created", "picked" }));
        }

        [Test]
        public void Nothing_changes_with_a_field_open_and_a_tool_chosen_by_hand_stays()
        {
            Write(7, Eight);
            _host.MayChangeTool = false;
            var s = Service();
            Run(s, 8);
            s.Use();
            Assert.That(_host.ActiveTool, Is.EqualTo("Default"));
            Assert.That(_host.Told, Is.EqualTo(new[] { "field" }));
            _host.MayChangeTool = true;
            Run(s, 8, 500);
            Assert.That(_host.ActiveTool, Is.EqualTo("Pulvé 6-m"));
            _host.ActiveTool = "Default";
            Run(s, 8, 9000); Run(s, 0, 2000); Run(s, 8); // the task controller's short silence is no new connection
            Assert.That(_host.ActiveTool, Is.EqualTo("Default"));
        }

        [Test]
        public void A_changed_description_is_offered_not_taken()
        {
            Write(7, Eight);
            Run(Service(), 8);
            Write(7, new[] { 3000, 3000, 3000 });
            var s = Service();
            Run(s, 3);
            Assert.That(s.Changed, Is.True);
            Assert.That(_host.SectionCount, Is.EqualTo(8));
            s.Update();
            Assert.That(_host.SectionCount, Is.EqualTo(3));
            Assert.That(s.Changed, Is.False);
        }

        [Test]
        public void A_renamed_tool_stays_the_implements()
        {
            Write(7, Eight);
            var s = Service();
            Run(s, 8);
            _host.Tools.Add("Mon pulvé", _host.Tools["Pulvé 6-m"]); _host.Tools.Remove("Pulvé 6-m"); _host.ActiveTool = "Default";
            s.Renamed("Pulvé 6-m", "Mon pulvé");
            Run(Service(), 8);
            Assert.That(_host.ActiveTool, Is.EqualTo("Mon pulvé"));
        }

        // Ludovic's Amazone ZA-TS: a left and a right half of eight sections, no size nor place in the description.
        private static Pool Spreader(List<int> numbers)
        {
            var p = new Pool(7, "ZA-TS");
            int root = p.Element(1, "d", 0), n = 2;
            p.Element(6, "c", root, 157, 3);
            foreach (string side in new[] { "gauche", "droite" })
            {
                int half = p.Element(2, side, root); n++;
                for (int i = 0; i < 8; i++) { p.Element(4, "s", half); numbers.Add(n++); }
            }
            return p;
        }

        [Test]
        public void A_spreader_waits_for_its_width()
        {
            Write(7, Spreader(new List<int>()).Bytes);
            var s = Service();
            Run(s, 16, 12000);
            Assert.That(_host.Tools, Has.Count.EqualTo(1), "no tool of a guessed width");
            s.Use();
            Assert.That(_host.Told, Is.EqualTo(new[] { "nowidth" }));
            s = Service();
            Run(s, 16, 1000);
            var text = Encoding.UTF8.GetBytes("Implement: ZA-TS (16 sections, 36.00 m)");
            s.Heard(new byte[] { 0x80, 0x81, 0x80, 0xDD, (byte)(text.Length + 2), 5, 0 }.Concat(text).Concat(new byte[1]).ToArray());
            Run(s, 16);
            Assert.That(_host.ActiveTool, Is.EqualTo("ZA-TS"));
            Assert.That(_host.Tools["ZA-TS"].Width, Is.EqualTo(36).Within(1e-9));
        }

        // Ludovic's sprayer (Mueller SPRAYER-Controller MIDI 3): towed, though it says its coupling is of an unknown type.
        [Test]
        public void A_coupling_metres_ahead_of_the_axle_is_a_towed_implement()
        {
            var p = new Pool(9, "MESpritze_1");
            int root = p.Element(1, "Appareil", 0);
            p.Element(6, "Attelage 1", root, 157, 0, 134, 5150, 135, 0);
            int boom = p.Element(2, "Rampe", root, 134, -2000, 135, 0, 70, 36000);
            int left = -18000;
            foreach (int w in new[] { 2500, 2500, 3000, 3000, 3000, 3000, 2000, 3000, 3000, 3000, 3000, 2500, 2500 }) { p.Element(4, "Section", boom, 70, w, 134, -2000, 135, left + w / 2); left += w; }
            var l = Layout(p);
            Assert.That(l.Usable, Is.True);
            Assert.That(l.Mount, Is.EqualTo("trailing"));
            Assert.That(new[] { l.Widths.Count, l.Width, l.TrailingHitch, l.ToolToPivot }, Is.EqualTo(new[] { 13, 36, 5.15, 2 }));
            Assert.That(l.Notes, Does.Contain(ImplementLayout.NoteHitch));
        }

        // What the ZA-TS sent on 26/12/2026, two fertilisers one after the other.
        private static readonly int[] Yara = { -15132, -16592, -17844, -18886, -19721, -20346, -20764, -20972 };
        private static readonly int[] Potash = { -8093, -9893, -11436, -12722, -13750, -14522, -15036, -15294 };

        private static byte[] Value(int element, int ddi, int value, byte command = 3) =>
            new[] { (byte)(element << 4 | command), (byte)(element >> 4), (byte)ddi, (byte)(ddi >> 8) }.Concat(BitConverter.GetBytes(value)).ToArray();

        [Test]
        public void A_spreaders_pattern_moves_its_sections_with_the_fertiliser()
        {
            var numbers = new List<int>();
            Write(7, Spreader(numbers).Bytes);
            // As on the tablet: AgIO hears the bus and passes on what it holds.
            var agio = new LiveGeometry(() => _now);
            var s = Service();
            void Say(int element, int ddi, int value) => agio.Heard(0x0CCB81A0, Value(element, ddi, value));
            void PassOn() { foreach (var m in agio.Pack()) { Assert.That(m.Length, Is.LessThanOrEqualTo(240)); s.Live.Unpack(new byte[5].Concat(m).ToArray(), 5, m.Length); } }
            void Pattern(int[] x)
            {
                for (int i = 0; i < 16; i++) { Say(numbers[i], 134, x[i < 8 ? i : 15 - i]); Say(numbers[i], 135, -16875 + 2250 * i); Say(numbers[i], 67, 2250); }
                PassOn();
            }
            Pattern(Yara);
            Run(s, 16);
            var tool = _host.Tools["ZA-TS"];
            Assert.That(_host.ActiveTool, Is.EqualTo("ZA-TS"));
            Assert.That(new[] { tool.Widths.Count, tool.Width, tool.Offset, tool.FromHitch }, Is.EqualTo(new[] { 16.0, 36, 0, 0 }));
            Assert.That(new[] { s.Ahead[0], s.Ahead[7], s.Ahead[8], s.Ahead[15] }, Is.EqualTo(new[] { -15.132, -20.972, -20.972, -15.132 }));
            Assert.That(s.Changed, Is.False);

            agio.Heard(0x0CCB81A0, Value(numbers[0], 134, -999, command: 2)); // a request, not a value
            agio.Heard(0x18EEFFA0, BitConverter.GetBytes(7UL));                // its address claim: what it said before is forgotten
            Pattern(Potash);
            agio.Heard(0x0CCBA081, Value(numbers[0], 134, -999));              // another address
            PassOn();
            Run(s, 16, 500);
            Assert.That(new[] { s.Ahead[0], s.Ahead[7] }, Is.EqualTo(new[] { -8.093, -15.294 }));

            // Headland control along a border: the left half 22 m wide in place of 18.
            void Left(double w) { for (int i = 0; i < 8; i++) { Say(numbers[i], 135, (int)(-w * 1000 * (7.5 - i))); Say(numbers[i], 67, (int)(w * 1000)); } PassOn(); }
            Say(2, 205, 1000); Say(2, 206, 1300);
            Left(2.75); s.Tick();
            Assert.That(s.Edges, Is.Null, "still being said");
            Run(s, 16, 500);
            Assert.That(new[] { s.Edges[0], s.Edges[1], s.Edges[8], s.Edges[16] }, Is.EqualTo(new[] { -22.0, -19.25, 0, 18 }));
            Assert.That(s.Changed, Is.False, "the passes stay 36 m apart");
            Assert.That(new[] { s.Delays.Value.On, s.Delays.Value.Off }, Is.EqualTo(new[] { 1.0, 1.3 }));
            Left(2.25); Run(s, 16, 500);
            Assert.That(s.Edges, Is.Null, "headland control off again");

            _host.ActiveTool = "Default"; Run(s, 16, 500);
            Assert.That(s.Ahead, Is.Null, "another tool in use");
            _host.ActiveTool = "ZA-TS"; Run(s, 16, 500);
            Assert.That(s.Ahead, Is.Not.Null);
            Run(s, 0, 12000);
            Assert.That(s.Ahead, Is.Null, "the implement is gone");
        }

        // As recorded on a ZA-TS, 36 m: activation and stop point, the line it says to the task controller, the lines on its page.
        [TestCase(390, 980, -21750, 1000, 21.75, 20.75)]
        [TestCase(300, 1040, -14750, null, 12.75, 14.75)]
        [TestCase(360, 1000, -18750, null, 18.75, 18.75)]
        [TestCase(300, 1020, -16750, 4000, 12.75, 16.75)]
        public void A_spreaders_switching_points_give_its_two_lines(int on, int off, int boom, int? length, double opens, double closes)
        {
            var numbers = new List<int>();
            Write(7, Spreader(numbers).Bytes);
            var agio = new LiveGeometry(() => _now);
            var s = Service();
            void PassOn(IsobusToolService to) { foreach (var m in agio.Pack()) to.Live.Unpack(new byte[5].Concat(m).ToArray(), 5, m.Length); }
            byte[] Shown(int number, int value) => new byte[] { 0xA8, (byte)number, (byte)(number >> 8), 0xFF }.Concat(BitConverter.GetBytes(value)).ToArray();
            for (int i = 0; i < 16; i++) { agio.Heard(0x0CCB81A0, Value(numbers[i], 134, Yara[i < 8 ? i : 15 - i])); agio.Heard(0x0CCB81A0, Value(numbers[i], 135, -16875 + 2250 * i)); agio.Heard(0x0CCB81A0, Value(numbers[i], 67, 2250)); }
            agio.Heard(0x0CCB81A0, Value(2, 134, boom));
            if (length != null) agio.Heard(0x0CCB81A0, Value(numbers[0], 226, length.Value));
            PassOn(s); Run(s, 16);
            Assert.That(s.Lines, Is.Null, "not said yet");
            agio.Heard(0x1CE726A0, Shown(348, off)); agio.Heard(0x1CE726A0, Shown(347, on));
            PassOn(s); Run(s, 16, 500);
            Assert.That(new[] { s.Lines.Value.On, s.Lines.Value.Off }, Is.EqualTo(new[] { opens, closes }).Within(0.001));

            // The next day it says its pattern alone: the points it said with it are kept.
            var next = Service();
            foreach (var m in agio.Pack()) for (int at = 0; at < m.Length; at += 12) if (m[at + 4] >> 4 != 15 || m[at + 5] != 0xFF) next.Live.Heard(BitConverter.ToUInt32(m, at), m, at + 4);
            Run(next, 16);
            Assert.That(new[] { next.Lines.Value.On, next.Lines.Value.Off }, Is.EqualTo(new[] { opens, closes }).Within(0.001));

            // Points that don't give the line it says: another machine's numbers.
            agio.Heard(0x1CE726A0, Shown(347, 700)); PassOn(s); Run(s, 16, 500);
            Assert.That(s.Lines?.On ?? 0, Is.Not.EqualTo(70 - 18 + 0.75));
        }

        // The two pages photographed on the ZA-TS: the line furthest behind, their distance, the times, green and red.
        [TestCase(-22750, 1000, 1000, 1300, 22.75, 21.75)]
        [TestCase(-16750, 4000, 2200, 1000, 12.75, 16.75)]
        [TestCase(-18750, 0, 1000, 1000, 18.75, 18.75)]
        // Its working length (DDI 226) not said, or wrong: the times give the distance, made at 12 km/h.
        [TestCase(-22750, null, 1000, 1300, 22.75, 21.75)]
        [TestCase(-16750, null, 2200, 1000, 12.75, 16.75)]
        [TestCase(-16750, 0, 1000, 1000, 16.75, 16.75)] // urea, 31/12/2026
        [TestCase(-16750, 0, 2200, 1000, 12.75, 16.75)] // Nexen 42-9, the same day
        [TestCase(-22750, -1000, 1000, 1300, 22.75, 21.75)]
        [TestCase(-16750, 4000, 0, 0, null, null)] // no times
        public void Its_times_tell_which_line_opens(int boom, int? length, int on, int off, double? opens, double? closes)
        {
            var numbers = new List<int>();
            Write(7, Spreader(numbers).Bytes);
            var s = Service();
            void Say(int element, int ddi, int value) => s.Live.Heard(0x0CCB81A0, Value(element, ddi, value));
            for (int i = 0; i < 16; i++) { Say(numbers[i], 134, Yara[i < 8 ? i : 15 - i]); Say(numbers[i], 135, -16875 + 2250 * i); Say(numbers[i], 67, 2250); if (length != null) Say(numbers[i], 226, length.Value); }
            Say(2, 134, boom); Say(2, 205, on); Say(2, 206, off);
            Run(s, 16);
            Assert.That(s.Lines?.On, opens == null ? (NUnit.Framework.Constraints.IResolveConstraint)Is.Null : Is.EqualTo(opens).Within(0.001));
            Assert.That(s.Lines?.Off, closes == null ? (NUnit.Framework.Constraints.IResolveConstraint)Is.Null : Is.EqualTo(closes).Within(0.001));
            if (opens == null) return;
            Assert.That(s.AreLinesTimed, Is.True);

            // Its halves still say the fertiliser before: the whole boom counts, the one with the times.
            Say(21, 134, -18750); Say(22, 134, -18750); Run(s, 16, 1000);
            Assert.That(s.Lines?.On, Is.EqualTo(opens).Within(0.001));
        }

        // Nexen 42-9 (30 / 2 m) on 31/12/2026, its page open, after urea (34 / 2): the same line furthest behind.
        [Test]
        public void The_lines_follow_the_fertiliser_with_or_without_its_page()
        {
            var numbers = new List<int>();
            Write(7, Spreader(numbers).Bytes);
            var s = Service();
            void Say(int element, int ddi, int value) => s.Live.Heard(0x0CCB81A0, Value(element, ddi, value));
            void Shown(int number, int value) => s.Live.Heard(0x1CE726A0, new byte[] { 0xA8, (byte)number, (byte)(number >> 8), 0xFF }.Concat(BitConverter.GetBytes(value)).ToArray());
            void Lines(double opens, double closes, bool isTimed, string why)
            {
                Run(s, 16, 1000);
                Assert.That(new[] { s.Lines.Value.On, s.Lines.Value.Off }, Is.EqualTo(new[] { opens, closes }).Within(0.001), why);
                Assert.That(s.AreLinesTimed, Is.EqualTo(isTimed), why);
            }
            for (int i = 0; i < 16; i++) { Say(numbers[i], 134, Yara[i < 8 ? i : 15 - i]); Say(numbers[i], 135, -16875 + 2250 * i); Say(numbers[i], 67, 2250); Say(numbers[i], 226, 0); }
            Say(2, 134, -16750); Say(2, 205, 1000); Say(2, 206, 1000); Shown(348, 1020); Shown(347, 340);
            Run(s, 16);
            Lines(16.75, 16.75, false, "urea, by its points");
            Say(2, 205, 2200);
            Lines(12.75, 16.75, true, "Nexen chosen, its page not opened: urea's points no longer count");
            Shown(347, 300);
            Lines(12.75, 16.75, false, "its page opened");
        }

        // A sprayer's times are only what its valves take.
        [Test]
        public void Another_implements_times_make_no_lines()
        {
            var pool = new Pool(9, "Autre");
            int root = pool.Element(1, "d", 0), boom = pool.Element(2, "f", root);
            for (int i = 0; i < 4; i++) pool.Element(4, "s", boom);
            var read = ImplementPool.Parse(pool.Bytes);
            var live = new LiveGeometry(() => _now);
            live.Heard(0x18EEFFA0, BitConverter.GetBytes(9UL));
            live.Heard(0x0CCB81A0, Value(2, 134, -5000)); live.Heard(0x0CCB81A0, Value(2, 205, 1000)); live.Heard(0x0CCB81A0, Value(2, 206, 500));
            Assert.That(live.Delays(read), Is.Not.Null);
            Assert.That(live.TimedLines(read), Is.Null);
        }

        [Test]
        public void A_known_implement_is_recognised_by_its_address_claim()
        {
            var numbers = new List<int>();
            Write(7, Spreader(numbers).Bytes);
            var s = Service();
            for (int i = 0; i < 16; i++) { s.Live.Heard(0x0CCB81A0, Value(numbers[i], 134, Yara[i < 8 ? i : 15 - i])); s.Live.Heard(0x0CCB81A0, Value(numbers[i], 135, -16875 + 2250 * i)); s.Live.Heard(0x0CCB81A0, Value(numbers[i], 67, 2250)); }
            Run(s, 16);
            string tool = _host.ActiveTool;
            Assert.That(s.Profile, Is.EqualTo(tool));

            _host.ActiveTool = "Default";
            var next = Service();
            next.Tick();
            Assert.That(_host.ActiveTool, Is.EqualTo("Default"), "it isn't on the bus");
            next.Live.Heard(0x18EEFFA0, BitConverter.GetBytes(7ul));
            next.Tick();
            Assert.That(_host.ActiveTool, Is.EqualTo(tool), "no task controller heard yet");
            _host.ActiveTool = "Default";
            next.Tick();
            Assert.That(_host.ActiveTool, Is.EqualTo("Default"), "the operator's choice stands");
        }

        // ---- The bridge ----

        [Test]
        public void The_listener_registers_hears_and_says_goodbye_without_a_frame_for_the_bus()
        {
            using (var bridge = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 5000 })
            using (var said = new ManualResetEvent(false))
            {
                bridge.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                uint id = 0; byte[] data = null;
                var listener = new IsoBridgeClient(IPAddress.Loopback, "Test", (i, b, at, length) => { id = i; data = b.Skip(at).Take(8).ToArray(); said.Set(); }, ((IPEndPoint)bridge.LocalEndPoint).Port);
                var got = new byte[100];
                EndPoint client = new IPEndPoint(IPAddress.Any, 0);
                int n = bridge.ReceiveFrom(got, ref client);
                Assert.That(n, Is.EqualTo(28));
                Assert.That(got.Take(4), Is.EqualTo(new byte[] { (byte)'A', (byte)'C', 1, 2 }));
                var ack = new byte[36]; ack[0] = (byte)'A'; ack[1] = (byte)'C'; ack[2] = 1; ack[3] = 3;
                bridge.SendTo(ack, client);
                var frame = new byte[24]; ack.Take(3).ToArray().CopyTo(frame, 0); frame[3] = 1; frame[6] = 1;
                BitConverter.GetBytes(0x8CCB81A0).CopyTo(frame, 8); frame[12] = 8; Value(3, 134, -15132).CopyTo(frame, 16);
                bridge.SendTo(frame, client);
                Assert.That(said.WaitOne(5000), Is.True);
                Assert.That(id, Is.EqualTo(0x0CCB81A0u));
                Assert.That(data, Is.EqualTo(Value(3, 134, -15132)));
                Assert.That(listener.IsConnected, Is.True);
                listener.Dispose();
                var types = new List<byte>();
                do { bridge.ReceiveFrom(got, ref client); types.Add(got[3]); } while (got[3] != 5);
                Assert.That(types, Has.None.EqualTo((byte)1), "nothing for the bus");
            }
        }
    }
}
