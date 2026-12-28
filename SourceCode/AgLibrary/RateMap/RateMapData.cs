// Variable rate support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AgLibrary.RateMap
{
    /// <summary>One zone: its values (one per column, null = none) and its rings, lon/lat pairs. The rings are
    /// filled even-odd, so a hole is a ring inside another.</summary>
    public sealed class RateZone
    {
        public double?[] Values { get; }
        public double[][] Rings { get; }
        public RateZone(double?[] values, double[][] rings) { Values = values; Rings = rings; }
    }

    /// <summary>
    /// A prescription map as read from its file: zones in WGS84 with their numeric columns. Immutable.
    /// <see cref="Place"/> puts it on a field's plane, for finding the zone under the implement.
    /// </summary>
    public sealed class RateMapData
    {
        public const int MaxZones = 100_000, MaxPoints = 3_000_000;

        public string Name { get; }
        public IReadOnlyList<string> Columns { get; }
        public IReadOnlyList<RateZone> Zones { get; }

        public RateMapData(string name, IReadOnlyList<string> columns, IReadOnlyList<RateZone> zones)
        {
            if (zones.Count == 0) throw new RateMapException("empty");
            if (columns.Count == 0) throw new RateMapException("columns");
            if (zones.Count > MaxZones || zones.Sum(z => (long)z.Rings.Sum(r => r.Length / 2)) > MaxPoints)
                throw new RateMapException("toolarge");
            Name = name; Columns = columns; Zones = zones;
        }

        /// <summary>The smallest and largest value of a column; null when it has none.</summary>
        public (double Min, double Max)? Range(int column)
        {
            double min = double.MaxValue, max = double.MinValue;
            foreach (var z in Zones)
                if (z.Values[column] is double v) { min = Math.Min(min, v); max = Math.Max(max, v); }
            return min <= max ? (min, max) : ((double, double)?)null;
        }

        /// <summary>The column most likely to be the dose, by its name; the operator can choose another.</summary>
        public int GuessColumn()
        {
            int best = 0, bestScore = int.MinValue;
            for (int i = 0; i < Columns.Count; i++)
            {
                var n = Columns[i].ToLowerInvariant();
                int score = Regex.IsMatch(n, "dose|rate|consigne|target|tgt|presc|modul|apport|qte|quant") ? 10
                    : Regex.IsMatch(n, "kg|l_ha|lha|grain|dens|value|valeur|^rx") ? 5
                    : Regex.IsMatch(n, "id$|^id|fid|area|surf|shape|perim|leng|zone|num|class|count|x$|y$") ? -10 : 0;
                if (Range(i) is null) score -= 100;
                if (score > bestScore) { best = i; bestScore = score; }
            }
            return best;
        }

        /// <param name="toField">Latitude and longitude to metres east and north of the field's origin.</param>
        public PlacedRateMap Place(Func<double, double, (double E, double N)> toField) => new PlacedRateMap(this, toField);

        public void Write(Stream to)
        {
            using (var w = new JsonTextWriter(new StreamWriter(to, new UTF8Encoding(false), 65536, true)))
            {
                w.WriteStartObject();
                w.WritePropertyName("version"); w.WriteValue(1);
                w.WritePropertyName("name"); w.WriteValue(Name);
                w.WritePropertyName("columns");
                w.WriteStartArray();
                foreach (var c in Columns) w.WriteValue(c);
                w.WriteEndArray();
                w.WritePropertyName("zones");
                w.WriteStartArray();
                foreach (var z in Zones)
                {
                    w.WriteStartObject();
                    w.WritePropertyName("v");
                    w.WriteStartArray();
                    foreach (var v in z.Values) w.WriteValue(v);
                    w.WriteEndArray();
                    w.WritePropertyName("r");
                    w.WriteStartArray();
                    foreach (var r in z.Rings)
                    {
                        w.WriteStartArray();
                        foreach (var c in r) w.WriteValue(Math.Round(c, 8));
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }

        public static RateMapData Read(Stream from)
        {
            JObject o;
            using (var text = new JsonTextReader(new StreamReader(from)) { DateParseHandling = DateParseHandling.None }) o = JObject.Load(text);
            var columns = o["columns"].Select(c => (string)c ?? "").ToList();
            var zones = new List<RateZone>();
            foreach (var z in o["zones"])
            {
                var values = z["v"].Select(v => (double?)v).ToArray();
                if (values.Length != columns.Count) throw new InvalidDataException("rate map: a zone's values");
                zones.Add(new RateZone(values, z["r"].Select(r => r.Select(c => (double)c).ToArray()).ToArray()));
            }
            return new RateMapData((string)o["name"] ?? "", columns, zones);
        }
    }

    /// <summary>The map on a field's plane (metres east and north of its origin). Immutable but for the last
    /// zone found, which is only a hint; used by one thread at a time (the service's lock).</summary>
    public sealed class PlacedRateMap
    {
        private readonly double[][][] _rings; // zone, ring, e/n pairs
        private readonly (double E0, double N0, double E1, double N1)[] _box;
        private int _last = -1;

        public RateMapData Data { get; }
        public double[][] Rings(int zone) => _rings[zone];

        internal PlacedRateMap(RateMapData data, Func<double, double, (double E, double N)> toField)
        {
            Data = data;
            _rings = new double[data.Zones.Count][][];
            _box = new (double, double, double, double)[data.Zones.Count];
            for (int z = 0; z < _rings.Length; z++)
            {
                double e0 = double.MaxValue, n0 = double.MaxValue, e1 = double.MinValue, n1 = double.MinValue;
                _rings[z] = data.Zones[z].Rings.Select(r =>
                {
                    var p = new double[r.Length];
                    for (int i = 0; i + 1 < r.Length; i += 2)
                    {
                        var c = toField(r[i + 1], r[i]);
                        p[i] = c.E; p[i + 1] = c.N;
                        e0 = Math.Min(e0, c.E); e1 = Math.Max(e1, c.E);
                        n0 = Math.Min(n0, c.N); n1 = Math.Max(n1, c.N);
                    }
                    return p;
                }).ToArray();
                _box[z] = (e0, n0, e1, n1);
            }
        }

        /// <summary>How far the map is from the field's origin, in metres (0 when it covers it).</summary>
        public double DistanceFromOrigin()
        {
            double e0 = _box.Min(b => b.E0), n0 = _box.Min(b => b.N0), e1 = _box.Max(b => b.E1), n1 = _box.Max(b => b.N1);
            double de = Math.Max(0, Math.Max(e0, -e1)), dn = Math.Max(0, Math.Max(n0, -n1));
            return Math.Sqrt(de * de + dn * dn);
        }

        /// <summary>The zone at a point, or -1. Where zones overlap, the one it was in, else the first.</summary>
        public int ZoneAt(double e, double n)
        {
            if (_last >= 0 && Contains(_last, e, n)) return _last;
            for (int z = 0; z < _rings.Length; z++)
                if (Contains(z, e, n)) return _last = z;
            return _last = -1;
        }

        private bool Contains(int z, double e, double n)
        {
            var b = _box[z];
            if (e < b.E0 || e > b.E1 || n < b.N0 || n > b.N1) return false;
            bool inside = false;
            foreach (var r in _rings[z])
                for (int i = 0, j = r.Length - 2; i + 1 < r.Length; j = i, i += 2)
                    if (r[i + 1] > n != r[j + 1] > n && e < (r[j] - r[i]) * (n - r[i + 1]) / (r[j + 1] - r[i + 1]) + r[i])
                        inside = !inside;
            return inside;
        }
    }
}
