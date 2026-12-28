// ISOBUS implement support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AgLibrary.Isobus
{
    /// <summary>One section as the implement describes it, in mm; null where it doesn't say.</summary>
    public sealed class PoolSection
    {
        public PoolSection(int? x, int? y, int? width, int number = 0) { X = x; Y = y; Width = width; Number = number; }
        public int? X { get; }
        public int? Y { get; }
        public int? Width { get; }
        /// <summary>Its device element number, as in process data.</summary>
        public int Number { get; }
    }

    /// <summary>A part of the implement with its sections (a boom, one half of a spreader, one product's metering).</summary>
    public sealed class PoolBoom
    {
        public PoolBoom(string name, int? x, int? y, int? width, IReadOnlyList<PoolSection> sections, IReadOnlyList<int> numbers = null)
        { Name = name; X = x; Y = y; Width = width; Sections = sections; Numbers = numbers ?? new int[0]; }
        public string Name { get; }
        public int? X { get; }
        public int? Y { get; }
        public int? Width { get; }
        public IReadOnlyList<PoolSection> Sections { get; }
        /// <summary>Its device element number, then those it is a part of, the nearest first.</summary>
        public IReadOnlyList<int> Numbers { get; }
        public PoolBoom With(IReadOnlyList<PoolSection> sections) => new PoolBoom(Name, X, Y, Width, sections, Numbers);
        public PoolBoom WithWidth(int width) => new PoolBoom(Name, X, Y, width, Sections, Numbers);
    }

    /// <summary>
    /// What an ISOBUS implement says of itself: the device descriptor object pool, ISO 11783-10 annex A, as
    /// AOG-TaskController keeps it on disk. The booms and their sections are in the task controller's own order, so
    /// section n here is bit n of the section PGNs. Read only, no state.
    /// </summary>
    public sealed class ImplementPool
    {
        private const int TypeFunction = 2, TypeSection = 4, TypeConnector = 6;
        private const int OffsetX = 134, OffsetY = 135, ActualWidth = 67, DefaultWidth = 68, MaximumWidth = 70, ConnectorType = 157;

        private readonly IReadOnlyList<Element> _elements;

        private ImplementPool(ulong name, string designator, int connector, int? connectorX, IReadOnlyList<PoolBoom> booms, int connectorNumber, IReadOnlyList<Element> elements)
        { _elements = elements; Name = name; Designator = designator; Connector = connector; ConnectorX = connectorX; Booms = booms; ConnectorNumber = connectorNumber; }

        public ulong Name { get; }
        public string Designator { get; }
        public int Connector { get; }
        public int? ConnectorX { get; }
        public IReadOnlyList<PoolBoom> Booms { get; }
        public int ConnectorNumber { get; }
        public int SectionCount => Booms.Sum(b => b.Sections.Count);
        public IEnumerable<PoolSection> AllSections => Booms.SelectMany(b => b.Sections);
        public ImplementPool With(IReadOnlyList<PoolBoom> booms, int? connectorX) => new ImplementPool(Name, Designator, Connector, connectorX, booms, ConnectorNumber, _elements);

        // ---- Any of its elements, by number ----

        private Element Find(int number) => _elements.FirstOrDefault(e => e.Number == number);
        private Element ParentOf(Element e) => e.Parent == 0 || e.Parent == e.Id ? null : _elements.FirstOrDefault(o => o.Id == e.Parent);
        public bool Knows(int number) => Find(number) != null;
        public string NameOf(int number) => Find(number)?.Name ?? "";
        /// <summary>Its place in the description.</summary>
        public int OrderOf(int number) { for (int i = 0; i < _elements.Count; i++) if (_elements[i].Number == number) return i; return int.MaxValue; }
        public int DepthOf(int number) { int n = 0; for (var e = Find(number); e != null && n < 20; e = ParentOf(e)) n++; return n; }
        /// <summary>It is a part, however far down, of the other.</summary>
        public bool IsWithin(int number, int of)
        {
            var e = Find(number);
            for (int n = 0; e != null && n < 20; n++) { e = ParentOf(e); if (e != null && e.Number == of) return true; }
            return false;
        }
        /// <summary>The sections an element works for, by their order in <see cref="AllSections"/>: its own, or, for a bin or
        /// anything else without sections, those of what it is a part of. An implement without sections counts as one.</summary>
        public IReadOnlyList<int> Covers(int number)
        {
            if (SectionCount == 0) return new[] { 0 };
            var all = AllSections.Select(s => s.Number).ToList();
            var e = Find(number);
            for (int n = 0; e != null && n < 20; e = ParentOf(e), n++)
            {
                var its = Enumerable.Range(0, all.Count).Where(i => all[i] == e.Number || IsWithin(all[i], e.Number)).ToList();
                if (its.Count > 0 || e.Type == TypeSection) return its;
            }
            return new int[0];
        }

        private sealed class Element
        {
            public int Id, Type, Number, Parent;
            public string Name;
            public int[] Children;
        }

        /// <exception cref="InvalidDataException">Not a pool, or one cut short.</exception>
        public static ImplementPool Parse(byte[] b)
        {
            ulong name = 0;
            string designator = "";
            bool device = false;
            var elements = new List<Element>();
            var properties = new Dictionary<int, KeyValuePair<int, int>>(); // id: DDI, value
            int p = 0;
            while (p < b.Length)
            {
                Need(b, p + 7);
                int id = U16(b, p + 3), next;
                if (Tag(b, p, "DVC"))
                {
                    designator = Text(b, p + 5, out int at);
                    Text(b, at, out at);                       // software version
                    Need(b, at + 8);
                    name = U64(b, at);
                    Text(b, at + 8, out at);                   // serial number
                    next = at + 14;                            // structure and localisation labels
                    // Version 4 adds a label with its length; version 3 goes straight on to the next object.
                    if (b.Length > next && !AnyTag(b, next)) next += 1 + b[next];
                    device = true;
                }
                else if (Tag(b, p, "DET"))
                {
                    string text = Text(b, p + 6, out int at);
                    Need(b, at + 6);
                    int parent = U16(b, at + 2), n = U16(b, at + 4);
                    next = at + 6 + 2 * n;
                    Need(b, next);
                    var children = new int[n];
                    for (int i = 0; i < n; i++) children[i] = U16(b, at + 6 + 2 * i);
                    elements.Add(new Element { Id = id, Type = b[p + 5], Name = text, Number = U16(b, at), Parent = parent, Children = children });
                }
                else if (Tag(b, p, "DPT"))
                {
                    Need(b, p + 12);
                    properties[id] = new KeyValuePair<int, int>(U16(b, p + 5), I32(b, p + 7));
                    next = p + 14 + b[p + 11];
                }
                else if (Tag(b, p, "DPD")) { Need(b, p + 10); next = p + 12 + b[p + 9]; }
                else if (Tag(b, p, "DVP")) { Need(b, p + 15); next = p + 15 + b[p + 14]; }
                else throw Bad();
                Need(b, next);
                p = next;
            }
            if (!device) throw Bad();

            int? Value(Element e, params int[] ddis)
            {
                foreach (int ddi in ddis)
                    foreach (int child in e.Children)
                        if (properties.TryGetValue(child, out var v) && v.Key == ddi) return v.Value;
                return null;
            }
            int? Width(Element e) { int? w = Value(e, ActualWidth, DefaultWidth, MaximumWidth); return w > 0 ? w : null; }
            List<PoolSection> Sections(Element e) => elements.Where(s => s.Type == TypeSection && s.Parent == e.Id)
                .Select(s => new PoolSection(Value(s, OffsetX), Value(s, OffsetY), Width(s), s.Number)).ToList();
            List<int> Numbers(Element e)
            {
                var numbers = new List<int>();
                for (; e != null && numbers.Count < 10; e = elements.FirstOrDefault(o => o.Id == e.Parent && o.Id != 0)) numbers.Add(e.Number);
                return numbers;
            }
            PoolBoom Boom(Element e) => new PoolBoom(e.Name, Value(e, OffsetX), Value(e, OffsetY), Width(e), Sections(e), Numbers(e));

            var booms = new List<PoolBoom>();
            var root = elements.FirstOrDefault(e => e.Parent == 0 && e.Id != 0);
            if (root != null)
            {
                var functions = elements.Where(e => e.Type == TypeFunction && e.Parent == root.Id).ToList();
                foreach (var f in functions)
                {
                    // Functions under a function hold the sections; the task controller then leaves the outer one's own aside.
                    var inner = elements.Where(e => e.Type == TypeFunction && e.Parent == f.Id).ToList();
                    if (inner.Count == 0) booms.Add(Boom(f)); else booms.AddRange(inner.Select(Boom));
                }
                if (functions.Count == 0) booms.Add(Boom(root));
            }
            var connector = elements.FirstOrDefault(e => e.Type == TypeConnector);
            int kind = elements.Select(e => Value(e, ConnectorType)).FirstOrDefault(c => c != null) ?? 0;
            return new ImplementPool(name, designator.Trim('\0', ' '), kind, connector == null ? null : Value(connector, OffsetX), booms, connector?.Number ?? -1, elements);
        }

        private static InvalidDataException Bad() => new InvalidDataException("Not an implement description");
        private static void Need(byte[] b, int length) { if (b.Length < length) throw Bad(); }
        private static int U16(byte[] b, int at) => b[at] | b[at + 1] << 8;
        private static int I32(byte[] b, int at) => b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24;
        internal static ulong U64(byte[] b, int at) => (uint)I32(b, at) | (ulong)(uint)I32(b, at + 4) << 32;
        private static bool Tag(byte[] b, int at, string tag) => b.Length >= at + 3 && b[at] == tag[0] && b[at + 1] == tag[1] && b[at + 2] == tag[2];
        private static bool AnyTag(byte[] b, int at) => Tag(b, at, "DET") || Tag(b, at, "DPT") || Tag(b, at, "DPD") || Tag(b, at, "DVP");

        private static string Text(byte[] b, int at, out int next)
        {
            Need(b, at + 1);
            next = at + 1 + b[at];
            Need(b, next);
            return Encoding.UTF8.GetString(b, at + 1, b[at]);
        }
    }
}
