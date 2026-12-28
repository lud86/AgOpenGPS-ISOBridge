using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using AgLibrary.Isobus;
using AgLibrary.Logging;
using AgLibrary.RateMap;
using AgOpenGPS.Controls;
using AgOpenGPS.Core.Models;
using AgOpenGPS.Forms.Isobus;
using OpenTK.Graphics.OpenGL;

namespace AgOpenGPS
{
    /// <summary>
    /// The map of what was applied. While an ISOBUS implement in use says its rate, every stretch of ground it works is
    /// recorded with that rate, whether a prescription map gives it or not: there is nothing to turn on. The worked area
    /// takes the colour of the rate, unless a prescription map lies under it. An implement that applies several products on
    /// the same ground has them recorded one by one, and the operator chooses which one is seen. Written to the field's "applied" folder every
    /// few seconds, and as a shapefile when the field closes. Everything runs on the window's thread.
    /// </summary>
    public sealed class CAppliedMap
    {
        private const int ChunkSize = 64;
        private const string Between = " - ";
        private static readonly Color Nothing = Color.FromArgb(0x70, 0x70, 0x70);

        private sealed class Chunk { public int List; public float E0, N0, E1, N1; }

        private readonly FormGPS mf;
        private readonly Dictionary<string, AppliedRecorder> recorders = new Dictionary<string, AppliedRecorder>();
        private AppliedMap map;
        private string fieldDir, tool;
        private List<AppliedProduct> products = new List<AppliedProduct>();
        private string productsOf = "";
        private List<RateMapService.DoserState> asked = new List<RateMapService.DoserState>();
        private string shown;
        private readonly List<string> applied = new List<string>();
        //the strips of the product shown
        private readonly List<AppliedStrip> seen = new List<AppliedStrip>();
        private int ticks, scaledAt;
        private bool isExportDue;

        private AppliedMap.Scale scale;
        private int scaleDdi;
        private readonly List<Chunk> chunks = new List<Chunk>();
        private readonly List<int> oldLists = new List<int>();

        public CAppliedMap(FormGPS _f)
        {
            mf = _f;
        }

        /// <summary>Null without a field, or without any work of an ISOBUS implement in it.</summary>
        public AppliedMap Map => map;
        public string Tool => tool;
        public int Ddi => scaleDdi;
        public AppliedMap.Scale Scale => scale;
        public static Color ColourOf(AppliedMap.Scale scale, int step) =>
            step < 0 ? Nothing : CRateMap.Colours[scale.Count == 1 ? 3 : (int)Math.Round(step * (CRateMap.Colours.Length - 1.0) / (scale.Count - 1))];

        /// <summary>The worked area is coloured by the rate now.</summary>
        public bool IsShown => seen.Count > 0 && !mf.rateMap.IsPictured && mf.isJobStarted;

        /// <summary>Every 125 ms.</summary>
        public void Tick()
        {
            bool isOpen = mf.isJobStarted && !string.IsNullOrEmpty(mf.currentFieldDirectory);
            string dir = isOpen ? Path.Combine(RegistrySettings.fieldsDirectory, mf.currentFieldDirectory) : null;
            if (dir != fieldDir) { Close(); fieldDir = dir; }
            if (fieldDir == null) return;

            ImplementPool pool = mf.isobusTool.Service?.Pool;
            byte? address = pool == null ? null : mf.isobusTool.Service.Live.AddressOf(pool);
            bool isSaid = address != null && FindProducts(pool, address.Value);
            if (pool == null && products.Count > 0) { BreakAll(); products = new List<AppliedProduct>(); productsOf = ""; }
            string now = isSaid ? RegistrySettings.toolProfileName : null;
            if (now != null && now != tool || map == null && ticks % 16 == 0) Open(now);

            if (now != null && mf.isGPSPositionInitialized && mf.sentenceCounter < 10)
            {
                asked = mf.rateMap.Service.State().Where(d => d.On && d.Dose != null).ToList();
                foreach (AppliedProduct p in products) Record(pool, address.Value, p);
            }
            else BreakAll();

            if (++ticks % 40 == 0) Save();
            if (ticks % 8 == 0) Rescale();
        }

        //false: it says no rate now
        private bool FindProducts(ImplementPool pool, byte address)
        {
            LiveRates rates = mf.isobusTool.Service.Rates;
            List<(int Element, int Ddi)> said = rates.Dosers(address);
            if (said == null) return false;
            string key = pool.Name + "/" + pool.SectionCount + "/" + string.Join(",", said);
            if (key != productsOf)
            {
                productsOf = key;
                BreakAll();
                products = AppliedProduct.Of(pool, said);
            }
            return products.Any(p => rates.Of(address, p.Ddi, p.Dosers) != null);
        }

        private void BreakAll() { foreach (AppliedRecorder r in recorders.Values) r.Break(); }

        #region Which product is seen

        /// <summary>Those of the implement, and those already applied here.</summary>
        public List<string> Products => products.Select(p => p.Name).Concat(applied).Distinct().ToList();

        /// <summary>The one whose rate colours the worked area.</summary>
        public string Product
        {
            get
            {
                if (shown != null) return shown;
                //until the operator chooses: the first that comes out
                return map?.Strips.FirstOrDefault(s => s.Rate > 0)?.Product ?? products.FirstOrDefault()?.Name ?? "";
            }
        }

        /// <summary>The operator's choice. The page of the prescription maps goes along: the ground shows one product.</summary>
        public void Choose(string product)
        {
            Show(product);
            AppliedProduct p = products.FirstOrDefault(x => x.Name == product);
            if (p == null) return;
            List<RateMapService.DoserState> dosers = mf.rateMap.Service.State().Where(d => Is(p, d)).ToList();
            RateMapService.DoserState by = dosers.FirstOrDefault(d => d.On) ?? dosers.FirstOrDefault(d => d.Map != null) ?? dosers.FirstOrDefault();
            if (by != null) mf.rateMap.Shown = by.Key;
        }

        /// <summary>A doser chosen on the page of the prescription maps.</summary>
        public void Choose(RateMapService.DoserState doser)
        {
            AppliedProduct p = products.FirstOrDefault(x => Is(x, doser));
            if (p != null && products.Count > 1) Show(p.Name);
        }

        private static bool Is(AppliedProduct p, RateMapService.DoserState d) => d.RateDdi == p.Ddi - 1 && p.Dosers.Contains(d.Element);

        private void Show(string product)
        {
            if (product == shown) return;
            shown = product;
            See();
            string name = RegistrySettings.toolProfileName + "\t";
            try
            {
                List<string> lines = File.Exists(ChoiceFile) ? File.ReadAllLines(ChoiceFile).Where(l => !l.StartsWith(name, StringComparison.Ordinal)).ToList() : new List<string>();
                lines.Add(name + product);
                File.WriteAllLines(ChoiceFile, lines);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); }
        }

        private static string ChoiceFile => Path.Combine(RegistrySettings.baseDirectory, "isobus-applied.txt");

        private void Recall()
        {
            shown = null;
            try
            {
                string line = tool == null || !File.Exists(ChoiceFile) ? null : File.ReadLines(ChoiceFile).FirstOrDefault(l => l.StartsWith(tool + "\t", StringComparison.Ordinal));
                if (line != null) shown = line.Substring(tool.Length + 1);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); }
            //the implement no longer has it
            if (shown != null && !Products.Contains(shown)) shown = null;
        }

        private void See()
        {
            string product = Product;
            seen.Clear();
            applied.Clear();
            if (map != null) applied.AddRange(map.Strips.Select(s => s.Product).Distinct());
            if (map != null) seen.AddRange(map.Strips.Where(s => s.Product == product));
            Redraw();
            Rescale(true);
        }

        #endregion

        //the work already done here with this implement; without one, the last there was
        private void Open(string name)
        {
            string path = name != null ? AppliedMap.PathFor(fieldDir, name) : AppliedMap.Latest(fieldDir);
            if (path == null) return;
            Close();
            tool = name ?? Path.GetFileNameWithoutExtension(path).Substring(AppliedMap.Current.Length);
            try { map = AppliedMap.Read(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); map = new AppliedMap(path); }
            applied.Clear();
            applied.AddRange(map.Strips.Select(s => s.Product).Distinct());
            Recall();
            See();
        }

        private AppliedRecorder RecorderOf(string product)
        {
            if (recorders.TryGetValue(product, out AppliedRecorder r)) return r;
            return recorders[product] = new AppliedRecorder(s =>
            {
                s.Product = product;
                map.Add(s);
                if (!applied.Contains(product)) applied.Add(product);
                isExportDue = true;
                if (product == Product) { if (seen.Count == 0) See(); else seen.Add(s); }
            });
        }

        //a spreader doses its left and its right side by itself
        private void Record(ImplementPool pool, byte address, AppliedProduct product)
        {
            if (product.BySection.Length != mf.tool.numOfSections) return;
            LiveRates rates = mf.isobusTool.Service.Rates;
            var doses = new Dictionary<int, AppliedRecorder.Dose>();
            var at = new AppliedRecorder.Section[mf.tool.numOfSections];
            for (int j = 0; j < at.Length; j++)
            {
                CSection s = mf.section[j];
                LiveRates.Rate? rate = rates.Of(address, product.Ddi, product.BySection[j]);
                at[j] = new AppliedRecorder.Section
                {
                    IsOpen = s.isMappingOn && rate != null, Part = rate?.Element ?? -1, LeftE = s.leftPoint.easting, LeftN = s.leftPoint.northing, RightE = s.rightPoint.easting, RightN = s.rightPoint.northing,
                };
                if (rate == null || doses.ContainsKey(rate.Value.Element)) continue;
                int element = rate.Value.Element;
                RateMapService.DoserState by = asked.FirstOrDefault(d => d.RateDdi == product.Ddi - 1 && (d.Element == element || pool.IsWithin(element, d.Element)));
                doses[element] = new AppliedRecorder.Dose
                {
                    Name = pool.NameOf(element).Trim('\0', ' '), Ddi = product.Ddi, Rate = rate.Value.Value,
                    Target = by == null ? null : by.Dose * RateUnit.Find(by.Unit).Steps / RateUnit.All.First(u => u.Ddi == by.RateDdi).Steps,
                };
            }
            RecorderOf(product.Name).Step(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond, DateTime.UtcNow, at, doses, Math.Abs(mf.avgSpeed));
        }

        private void Save()
        {
            try { map?.Save(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); }
        }

        /// <summary>The field closes, or another implement takes over: all of it goes to disk.</summary>
        public void Close()
        {
            if (map != null)
            {
                BreakAll();
                Save();
                if (isExportDue && map.Strips.Count > 0) Export(out _);
            }
            map = null; tool = null; shown = null; isExportDue = false;
            See();
        }

        /// <summary>The operator cleared the worked area, or begins another application: this one is put away.</summary>
        public void PutAway()
        {
            if (map == null) return;
            BreakAll();
            try
            {
                if (map.Strips.Count > 0)
                {
                    string kept = map.PutAway();
                    if (kept != null) Shapefile(Path.Combine(Path.GetDirectoryName(kept), Path.GetFileNameWithoutExtension(kept)));
                    string name = Path.GetFileNameWithoutExtension(map.FilePath);
                    foreach (string old in Directory.GetFiles(Path.GetDirectoryName(map.FilePath)))
                    {
                        string its = Path.GetFileNameWithoutExtension(old);
                        if (Path.GetExtension(old) != ".txt" && (its == name || its.StartsWith(name + Between, StringComparison.Ordinal))) File.Delete(old);
                    }
                }
                map = new AppliedMap(map.FilePath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); }
            isExportDue = false;
            See();
        }

        public bool Export(out string path)
        {
            path = null;
            if (map == null || map.Strips.Count == 0) return false;
            BreakAll();
            try { path = Path.Combine(Path.GetDirectoryName(map.FilePath), Path.GetFileNameWithoutExtension(map.FilePath)); Shapefile(path); isExportDue = false; return true; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.EventWriter("Applied map: " + e.Message); return false; }
        }

        private void Shapefile(string path)
        {
            LocalPlane plane = mf.AppModel.LocalPlane;
            if (plane == null) return;
            //products over each other: a file each
            List<string> each = map.Strips.Select(s => s.Product).Distinct().ToList();
            foreach (string product in each)
            {
                string to = each.Count == 1 ? path : path + Between + string.Concat(product.Select(c => Path.GetInvalidFileNameChars().Contains(c) || "/\\:*?\"<>|".IndexOf(c) >= 0 ? '-' : c));
                map.WriteShapefile(to, (e, n) => { Wgs84 w = plane.ConvertGeoCoordToWgs84(new GeoCoord(n, e)); return (w.Longitude, w.Latitude); }, product);
            }
        }

        #region On the map

        private void Redraw()
        {
            oldLists.AddRange(chunks.Select(c => c.List));
            chunks.Clear();
            scaledAt = 0;
            scale = default(AppliedMap.Scale);
        }

        //the steps follow the rates applied; all is painted again only when they change
        private void Rescale(bool isNow = false)
        {
            if (seen.Count == 0 || seen.Count == scaledAt) return;
            if (!isNow && scaledAt > 200 && seen.Count - scaledAt < scaledAt / 20) return;
            int ddi = seen[seen.Count - 1].Ddi;
            AppliedMap.Scale s = AppliedMap.ScaleOf(seen.Where(x => x.Ddi == ddi).Select(x => x.Rate));
            bool isSame = ddi == scaleDdi && s.Low == scale.Low && s.Step == scale.Step && s.Count == scale.Count;
            if (!isSame) { Redraw(); scale = s; scaleDdi = ddi; }
            scaledAt = seen.Count;
        }

        /// <summary>From the map's own painting, over the worked area.</summary>
        public void Draw(double[] frustum)
        {
            foreach (int list in oldLists) GL.DeleteLists(list, 1);
            oldLists.Clear();
            if (!IsShown || scale.Count == 0) return;
            List<AppliedStrip> strips = seen;
            while ((chunks.Count + 1) * ChunkSize <= strips.Count) chunks.Add(MakeChunk(chunks.Count * ChunkSize));
            GL.Disable(EnableCap.Blend);
            foreach (Chunk c in chunks) if (IsInView(c, frustum)) GL.CallList(c.List);
            GL.Begin(PrimitiveType.Quads);
            for (int i = chunks.Count * ChunkSize; i < strips.Count; i++) Paint(strips[i]);
            GL.End();
            GL.Enable(EnableCap.Blend);
        }

        private Chunk MakeChunk(int first)
        {
            var c = new Chunk { List = GL.GenLists(1), E0 = float.MaxValue, N0 = float.MaxValue, E1 = float.MinValue, N1 = float.MinValue };
            GL.NewList(c.List, ListMode.Compile);
            GL.Begin(PrimitiveType.Quads);
            for (int i = first; i < first + ChunkSize; i++)
            {
                float[] p = seen[i].Corners;
                for (int k = 0; k + 1 < p.Length; k += 2)
                {
                    c.E0 = Math.Min(c.E0, p[k]); c.E1 = Math.Max(c.E1, p[k]); c.N0 = Math.Min(c.N0, p[k + 1]); c.N1 = Math.Max(c.N1, p[k + 1]);
                }
                Paint(seen[i]);
            }
            GL.End();
            GL.EndList();
            return c;
        }

        private void Paint(AppliedStrip s)
        {
            Color colour = s.Ddi == scaleDdi ? ColourOf(scale, AppliedMap.StepOf(scale, s.Rate)) : Nothing;
            GL.Color3(colour.R, colour.G, colour.B);
            for (int k = 0; k + 1 < s.Corners.Length; k += 2) GL.Vertex3(s.Corners[k], s.Corners[k + 1], 0);
        }

        //all corners outside one of the planes: not in view
        private static bool IsInView(Chunk c, double[] frustum)
        {
            for (int plane = 0; plane < 24; plane += 4)
            {
                double a = frustum[plane], b = frustum[plane + 1], d = frustum[plane + 3];
                if (a * c.E0 + b * c.N0 + d <= 0 && a * c.E1 + b * c.N0 + d <= 0 && a * c.E0 + b * c.N1 + d <= 0 && a * c.E1 + b * c.N1 + d <= 0) return false;
            }
            return true;
        }

        #endregion
    }
}
