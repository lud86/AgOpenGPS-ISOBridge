// ISOBUS implement support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AgLibrary.Isobus
{
    /// <summary>
    /// The implement as an AgOpenGPS tool, worked out from its own description: sections side by side from left to right.
    /// An implement whose sections lie over each other (several products) or in another order is not
    /// <see cref="Usable"/>: AgOpenGPS has one row of sections only.
    /// </summary>
    public sealed class ImplementLayout
    {
        public const string NoteWidth = "width", NoteHitch = "hitch", NoteLength = "length";
        public const int MaxSections = 16;
        private const double Same = 0.10; // m: edges closer than this are one

        /// <summary>Section widths in m, left to right.</summary>
        public IReadOnlyList<double> Widths { get; private set; } = new double[0];
        /// <summary>The middle's distance from the tractor's line, + right.</summary>
        public double Offset { get; private set; }
        /// <summary>"rear", "front" or "trailing".</summary>
        public string Mount { get; private set; } = "rear";
        public double FromHitch { get; private set; }
        public double TrailingHitch { get; private set; } = 2.5;
        public double ToolToPivot { get; private set; }
        /// <summary>One row of at most sixteen sections, in order.</summary>
        public bool Usable { get; private set; }
        /// <summary>What the implement didn't say, for the operator to check.</summary>
        public IReadOnlyList<string> Notes { get; private set; } = new string[0];

        public double Width => Widths.Sum();

        /// <summary>Changes when the implement's description would make another tool.</summary>
        public string Stamp => string.Join(",", Widths.Select(F)) + "/" + F(Offset) + "/" + Mount + "/" + F(FromHitch) + "/" + F(TrailingHitch) + "/" + F(ToolToPivot);

        private static string F(double v) => v.ToString("F2", CultureInfo.InvariantCulture);

        private struct Span { public double Left, Right; }

        /// <param name="pool">The implement's description.</param>
        /// <param name="total">The width in m that the implement told the task controller, for one whose description has none
        /// (a spreader: its width is a setting); shared out over the sections that don't say theirs.</param>
        public static ImplementLayout From(ImplementPool pool, double? total = null)
        {
            var notes = new List<string>();
            var booms = pool.Booms.Where(b => b.Sections.Count > 0).ToList();
            // Several booms and not one says where it is: a spreader's left and right halves, one beside the other. Rows
            // that lie over each other (products) have to say so.
            if (booms.Count > 1 && booms.All(b => b.Y == null && b.Sections.All(s => s.Y == null)))
            {
                booms = new List<PoolBoom> { new PoolBoom(booms[0].Name, booms[0].X, null,
                    booms.All(b => b.Width != null) ? booms.Sum(b => b.Width) : null, booms.SelectMany(b => b.Sections).ToList()) };
            }
            if (booms.Count == 1 && total > 0 && total < 200 && booms[0].Width == null && booms[0].Sections.All(s => s.Width == null))
                booms[0] = booms[0].WithWidth((int)Math.Round(total.Value * 1000));
            var rows = booms.Select(b => Row(b, notes)).ToList();
            var main = booms.OrderByDescending(b => b.Sections.Count).FirstOrDefault() ?? pool.Booms.FirstOrDefault(b => b.Width != null);

            List<double> edges;
            if (rows.Count > 0) edges = Edges(rows.SelectMany(r => r));
            else
            {
                // No sections: one, as wide as it says.
                double w = (main?.Width ?? 0) / 1000.0, y = (main?.Y ?? 0) / 1000.0;
                if (w < Same) { w = 3; notes.Add(NoteWidth); }
                edges = new List<double> { y - w / 2, y + w / 2 };
            }
            var widths = Enumerable.Range(0, edges.Count - 1).Select(i => Cm(edges[i + 1] - edges[i])).ToList();

            // One strip for each section, in the implement's own order?
            var all = rows.SelectMany(r => r).ToList();
            bool same = all.Count == 0 || all.Count == widths.Count;
            for (int i = 0; same && i < all.Count; i++)
            {
                double middle = (edges[i] + edges[i + 1]) / 2;
                same = middle > all[i].Left && middle < all[i].Right;
            }

            // Along the tractor: + ahead, from the implement's own reference point.
            double? work = (main?.Sections.Select(s => s.X).FirstOrDefault(x => x != null) ?? main?.X) / 1000.0;
            double hitch = (pool.ConnectorX ?? 0) / 1000.0;
            double behind = hitch - (work ?? hitch);
            int connector = pool.Connector > 0 && pool.Connector <= 10 ? pool.Connector : 0;
            // 3 = three-point mounted, 9 = on the chassis; the others are towed. Not said: taken as mounted, to be checked.
            // Not said, but its coupling is metres ahead of its reference point: that point is an axle (a sprayer with a
            // Mueller computer says type 0, and 5.15 m). A mounted implement measures from its coupling.
            bool isAxle = connector == 0 && hitch > 1.5 && behind > -0.3;
            string mount = behind < -0.3 ? "front" : !isAxle && (connector == 0 || connector == 3 || connector == 9) ? "rear" : "trailing";
            if (connector == 0) notes.Add(NoteHitch);
            double trailing = 2.5, pivot = 0;
            if (mount == "trailing")
            {
                // A towed implement measures from its axle when its coupling is ahead of that point.
                if (hitch > 0.1) { trailing = hitch; pivot = -(work ?? 0); }
                else if (behind > 0.1) trailing = behind;
                else notes.Add(NoteLength);
            }
            else if (work == null) notes.Add(NoteLength);

            return new ImplementLayout
            {
                Widths = widths,
                Offset = Cm(Clamp((edges[0] + edges[edges.Count - 1]) / 2, -25, 25)),
                Mount = mount,
                FromHitch = mount == "trailing" ? 0 : Cm(Clamp(Math.Abs(behind) < 0.005 ? 0 : mount == "front" ? -behind : behind, -10, 30)),
                TrailingHitch = Cm(Clamp(trailing, 0.1, 30)),
                ToolToPivot = Cm(Clamp(pivot, -20, 20)),
                Usable = same && widths.Count <= MaxSections,
                Notes = notes.Distinct().ToList(),
            };
        }

        private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
        private static double Cm(double m) => Math.Round(m, 2);

        // A boom's sections as left and right edges in m.
        private static List<Span> Row(PoolBoom b, List<string> notes)
        {
            int n = b.Sections.Count;
            var widths = b.Sections.Select(s => s.Width / 1000.0).ToArray();
            if (widths.Any(w => w == null))
            {
                double each = b.Width != null ? b.Width.Value / 1000.0 / n : 1;
                if (b.Width == null) notes.Add(NoteWidth);
                for (int i = 0; i < n; i++) widths[i] = widths[i] ?? each;
            }
            bool placed = b.Sections.All(s => s.Y != null) && b.Sections.Select(s => s.Y).Distinct().Count() == n;
            if (placed) return b.Sections.Select((s, i) => new Span { Left = s.Y.Value / 1000.0 - widths[i].Value / 2, Right = s.Y.Value / 1000.0 + widths[i].Value / 2 }).ToList();
            // No place said: side by side in their order, round the boom's middle.
            var row = new List<Span>();
            double at = (b.Y ?? 0) / 1000.0 - widths.Sum(w => w.Value) / 2;
            foreach (var w in widths) { row.Add(new Span { Left = at, Right = at + w.Value }); at += w.Value; }
            return row;
        }

        private static List<double> Edges(IEnumerable<Span> sections)
        {
            var all = sections.SelectMany(s => new[] { s.Left, s.Right }).OrderBy(x => x).ToList();
            var edges = new List<double> { all[0] };
            foreach (double e in all) if (e - edges[edges.Count - 1] >= Same - 1e-6) edges.Add(e);
            // The outer edge is the implement's, not the last one far enough from its neighbour.
            if (edges.Count > 1) edges[edges.Count - 1] = Math.Max(edges[edges.Count - 1], all[all.Count - 1]); else edges.Add(edges[0] + Same);
            return edges;
        }
    }
}
