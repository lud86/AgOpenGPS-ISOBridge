using System;
using System.Collections.Generic;
using System.Linq;

namespace AgLibrary.RateMap
{
    /// <summary>Short names for the dosers of an implement. A spreader calls its three "Zones d'épandage", "Zones
    /// d'épandage gauche" and "Zones d'épandage droite": what they share says nothing.</summary>
    public static class DoserNames
    {
        public const string Both = "Les deux côtés", Whole = "Ensemble";
        private static readonly string[] Sides = { "gauche", "droite", "droit", "left", "right", "links", "rechts" };

        public static List<string> Short(IReadOnlyList<string> names)
        {
            if (names.Count < 2 || names.Any(string.IsNullOrWhiteSpace)) return names.ToList();
            var words = names.Select(n => n.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToList();
            int shared = 0, least = words.Min(w => w.Length);
            while (shared < least && words.All(w => string.Equals(w[shared], words[0][shared], StringComparison.OrdinalIgnoreCase))) shared++;
            var rest = words.Select(w => string.Join(" ", w.Skip(shared))).ToList();
            if (shared == 0 || rest.Distinct(StringComparer.OrdinalIgnoreCase).Count() < rest.Count) return names.ToList();
            // "Trémie 1", "Trémie 2": the bare number wouldn't say of what.
            if (rest.Any(r => r != "" && !r.Any(char.IsLetter))) return names.ToList();
            bool sides = rest.Where(r => r != "").All(r => Sides.Contains(r.ToLowerInvariant()));
            return rest.Select(r => r == "" ? (sides ? Both : Whole) : char.ToUpper(r[0]) + r.Substring(1)).ToList();
        }
    }
}
