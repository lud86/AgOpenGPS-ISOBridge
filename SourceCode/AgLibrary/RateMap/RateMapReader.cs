// Variable rate support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AgLibrary.RateMap
{
    /// <summary>
    /// Reads a prescription map: a shapefile (.shp with its .dbf and .prj, picked together or in one .zip) or a
    /// GeoJSON of polygons. What can't be read for certain is refused with a code (<see cref="RateMapException"/>).
    /// </summary>
    public static class RateMapReader
    {
        private static readonly string[] Wanted = { ".shp", ".dbf", ".prj", ".geojson", ".json" };
        private const long MaxUnzipped = 200L * 1024 * 1024;

        public static RateMapData Read(IReadOnlyList<(string Name, byte[] Bytes)> files)
        {
            try
            {
                var all = new List<(string Name, byte[] Bytes)>();
                foreach (var f in files)
                {
                    if (Ext(f.Name) == ".zip") all.AddRange(Unzip(f.Bytes)); else all.Add(f);
                }
                var shp = all.Where(f => Ext(f.Name) == ".shp").ToList();
                if (shp.Count > 1) throw new RateMapException("several");
                if (shp.Count == 1)
                {
                    var stem = Path.GetFileNameWithoutExtension(shp[0].Name);
                    byte[] Side(string ext) => all.FirstOrDefault(f => Ext(f.Name) == ext
                        && string.Equals(Path.GetFileNameWithoutExtension(f.Name), stem, StringComparison.OrdinalIgnoreCase)).Bytes;
                    return Shapefile(stem, shp[0].Bytes, Side(".dbf") ?? throw new RateMapException("dbf"), Side(".prj"));
                }
                var json = all.Where(f => Ext(f.Name) == ".geojson" || Ext(f.Name) == ".json").ToList();
                if (json.Count > 1) throw new RateMapException("several");
                if (json.Count == 1) return GeoJson(Path.GetFileNameWithoutExtension(json[0].Name), json[0].Bytes);
                throw new RateMapException("format");
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException || ex is ArgumentException || ex is InvalidDataException || ex is JsonException
                || ex is InvalidOperationException || ex is KeyNotFoundException || ex is FormatException || ex is OverflowException || ex is EndOfStreamException
                || ex is NullReferenceException || ex is InvalidCastException)
            {
                throw new RateMapException("damaged");
            }
        }

        private static string Ext(string name) => Path.GetExtension(name).ToLowerInvariant();

        private static IEnumerable<(string, byte[])> Unzip(byte[] zip)
        {
            long total = 0;
            var found = new List<(string, byte[])>();
            using (var z = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            {
                foreach (var e in z.Entries)
                {
                    if (!Wanted.Contains(Ext(e.Name)) || e.FullName.Contains("__MACOSX")) continue;
                    using (var from = e.Open())
                    using (var to = new MemoryStream())
                    {
                        var buf = new byte[81920];
                        int n;
                        while ((n = from.Read(buf, 0, buf.Length)) > 0)
                        {
                            if ((total += n) > MaxUnzipped) throw new RateMapException("toolarge");
                            to.Write(buf, 0, n);
                        }
                        found.Add((e.Name, to.ToArray()));
                    }
                }
            }
            return found;
        }

        // ESRI Shapefile Technical Description (1998): polygons, with or without Z and M.
        private static RateMapData Shapefile(string name, byte[] shp, byte[] dbf, byte[] prj)
        {
            if (shp.Length < 100 || BinaryPrimitives.ReadInt32BigEndian(shp) != 9994) throw new RateMapException("damaged");
            int type = BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(32));
            if (type != 5 && type != 15 && type != 25) throw new RateMapException("polygons");
            double D(int at) => BitConverter.ToDouble(shp, at);
            int I(int at) => BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(at, 4));
            var projection = prj != null ? MapProjection.FromPrj(Encoding.UTF8.GetString(prj)) : MapProjection.FromBounds(D(36), D(44), D(52), D(60));

            var (columns, rows) = Dbf(dbf);
            var zones = new List<RateZone>();
            long points = 0;
            for (int at = 100, record = 0; at + 12 <= shp.Length; record++)
            {
                int next = checked(at + 8 + 2 * BinaryPrimitives.ReadInt32BigEndian(shp.AsSpan(at + 4)));
                if (next <= at + 8 || next > shp.Length) throw new RateMapException("damaged");
                if (record >= rows.Count) throw new RateMapException("damaged"); // the table is not this shapefile's
                int c = at + 8;
                if (I(c) != 0 && rows[record] is double?[] values)
                {
                    int parts = I(c + 36), count = I(c + 40), start = c + 44 + 4 * parts;
                    if (parts < 1 || count < 3 || (long)start + 16L * count > next) throw new RateMapException("damaged");
                    if ((points += count) > RateMapData.MaxPoints || zones.Count >= RateMapData.MaxZones) throw new RateMapException("toolarge");
                    var rings = new double[parts][];
                    for (int p = 0; p < parts; p++)
                    {
                        int first = I(c + 44 + 4 * p), last = p + 1 < parts ? I(c + 48 + 4 * p) : count;
                        if (first < 0 || last <= first || last > count) throw new RateMapException("damaged");
                        var ring = rings[p] = new double[2 * (last - first)];
                        for (int i = first; i < last; i++)
                        {
                            var (lat, lon) = projection.ToWgs84(D(start + 16 * i), D(start + 16 * i + 8));
                            ring[2 * (i - first)] = lon; ring[2 * (i - first) + 1] = lat;
                        }
                    }
                    zones.Add(new RateZone(values, rings));
                }
                at = next;
            }
            return new RateMapData(name, columns, zones);
        }

        // dBASE III: the numeric columns, and the text ones that hold only numbers. A deleted row is null.
        private static (List<string>, List<double?[]>) Dbf(byte[] d)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(4)), head = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(8)),
                size = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(10));
            if (count < 0 || size < 1) throw new RateMapException("damaged");
            var fields = new List<(string Name, char Type, int At, int Length)>();
            for (int f = 32, at = 1; f + 32 <= head && d[f] != 0x0D; at += d[f + 16], f += 32)
            {
                int n = Array.IndexOf(d, (byte)0, f, 11);
                fields.Add((Latin1.GetString(d, f, n < 0 ? 11 : n - f).Trim(), (char)d[f + 11], at, d[f + 16]));
            }
            var cells = new List<double?[]>();
            var isText = new bool[fields.Count];
            for (int r = 0; r < count; r++)
            {
                int at = head + r * size;
                if (at + size > d.Length) throw new RateMapException("damaged");
                if (d[at] == (byte)'*') { cells.Add(null); continue; }
                var row = new double?[fields.Count];
                for (int f = 0; f < fields.Count; f++)
                {
                    var (_, type, offset, length) = fields[f];
                    if (type != 'N' && type != 'F' && type != 'C') { isText[f] = true; continue; }
                    var text = Latin1.GetString(d, at + offset, length).Trim('\0', ' ').Replace(',', '.');
                    if (text.Length == 0 || text[0] == '*') continue; // null
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && MapProjection.IsFinite(v)) row[f] = Dose(v);
                    else isText[f] = true;
                }
                cells.Add(row);
            }
            var keep = Enumerable.Range(0, fields.Count).Where(f => !isText[f] && cells.Any(c => c?[f] != null)).ToList();
            return (keep.Select(f => fields[f].Name).ToList(), cells.Select(c => c == null ? null : keep.Select(f => c[f]).ToArray()).ToList());
        }

        // A dose is never negative: a negative number is a file's way of saying "no value" (-9999, -1).
        private static double? Dose(double v) => v < 0 ? (double?)null : v;

        private static RateMapData GeoJson(string name, byte[] bytes)
        {
            JObject root;
            using (var text = new JsonTextReader(new StreamReader(new MemoryStream(bytes), Encoding.UTF8)) { DateParseHandling = DateParseHandling.None }) root = JObject.Load(text);
            if ((string)root["type"] != "FeatureCollection") throw new RateMapException("format");
            if (root["crs"] is JObject crs && crs.ToString() is string raw && !raw.Contains("CRS84") && !raw.Contains("4326")) throw new RateMapException("projection");
            var features = ((JArray)root["features"]).ToList();
            var columns = new List<string>();
            foreach (var f in features)
                if (f["properties"] is JObject p)
                    foreach (var q in p.Properties())
                        if (Number(q.Value) != null && !columns.Contains(q.Name)) columns.Add(q.Name);
            var zones = new List<RateZone>();
            foreach (var f in features)
            {
                if (!(f["geometry"] is JObject g)) continue;
                var values = columns.Select(c => f["properties"] is JObject p && p[c] != null ? Number(p[c]) : null).ToArray();
                var type = (string)g["type"];
                if (type != "Polygon" && type != "MultiPolygon") throw new RateMapException("polygons");
                foreach (var polygon in type == "Polygon" ? new[] { g["coordinates"] } : g["coordinates"].ToArray())
                    zones.Add(new RateZone(values, polygon.Select(ring => ring.SelectMany(c =>
                    {
                        var (lat, lon) = MapProjection.Geographic.ToWgs84((double)c[0], (double)c[1]);
                        return new[] { lon, lat };
                    }).ToArray()).Where(r => r.Length >= 6).ToArray()));
            }
            return new RateMapData(name, columns, zones);
        }

        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        private static double? Number(JToken v)
        {
            if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float) return Dose((double)v);
            return v.Type == JTokenType.String && double.TryParse(((string)v).Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                && MapProjection.IsFinite(d) ? Dose(d) : null;
        }
    }
}
