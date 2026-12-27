using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AgLibrary.Isobus;
using AgLibrary.Logging;
using AgLibrary.Settings;
using AgOpenGPS.Forms;
using AgOpenGPS.Properties;

namespace AgOpenGPS
{
    /// <summary>
    /// The ISOBUS implement as an AgOpenGPS tool, and a tool whose sections don't work in one line: a fertiliser spreader,
    /// whose pattern lands in a curve 15 to 21 m behind it, and which works wider on one side along a border. Section
    /// control, the headland, the painted area and the drawing take each section where it works; the tool itself, the
    /// distance between passes, the U-turns and the lift stay as they are. Without such an implement nothing changes.
    /// Everything runs on the window's thread.
    /// </summary>
    public class CIsobusTool : IToolHost
    {
        private readonly FormGPS mf;
        private bool isEdgesApplied;
        private double[] ahead;
        private int ticks;
        private FormIsobusTool form;

        public CIsobusTool(FormGPS _f)
        {
            mf = _f;
        }

        /// <summary>Null until the settings are loaded.</summary>
        public IsobusToolService Service { get; private set; }

        /// <summary>Every 250 ms.</summary>
        public void Tick()
        {
            //the first profiles aren't there yet
            if (string.IsNullOrEmpty(RegistrySettings.toolProfileName) || string.IsNullOrEmpty(RegistrySettings.baseDirectory)) return;
            if (Service == null) Service = new IsobusToolService(this, RegistrySettings.baseDirectory);

            if (++ticks % 2 != 0) return;
            try
            {
                Service.Tick();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.EventWriter("ISOBUS tool: " + ex.Message);
            }
            SetAhead(Service.Ahead);
        }

        public void ShowForm()
        {
            if (Service == null) return;
            if (form == null || form.IsDisposed) form = new FormIsobusTool(mf);
            if (!form.Visible) form.Show(mf);
            form.Activate();
        }

        #region Where the sections work

        /// <summary>The sections aren't in one line.</summary>
        public bool IsShifted => ahead != null && ahead.Length == mf.tool.numOfSections && mf.tool.isSectionsNotZones;

        /// <summary>How far a section works ahead of the tool, m; behind is negative.</summary>
        public double AheadOf(int section) => IsShifted ? ahead[section] : 0;

        /// <summary>The section furthest behind, m ahead of the tool.</summary>
        public double Furthest { get; private set; }

        //rows of the back buffer, 10 cm each: from the section furthest behind
        public int ToolRow => IsShifted ? (int)Math.Round(-Furthest * 10) : 0;

        public int RowOfNearest { get; private set; }

        /// <summary>The row of the back buffer to look at for a section, that many pixels ahead of where it works.</summary>
        public int ScanRow(int section, double pixelsAhead, double height)
        {
            if (!IsShifted) return (int)pixelsAhead;
            //rounded away from the ground it has just painted itself, or that would switch it off
            int line = (int)Math.Ceiling((ahead[section] - Furthest) * 10 - 0.001);
            return Math.Max(0, Math.Min((int)pixelsAhead + line, (int)height - 1));
        }

        private void SetAhead(double[] value)
        {
            ahead = value;
            Furthest = IsShifted ? ahead.Min() : 0;
            RowOfNearest = IsShifted ? (int)Math.Ceiling((ahead.Max() - Furthest) * 10) : 0;
        }

        /// <summary>A point by the tool: m to the right of the tractor's line, m ahead of the tool.</summary>
        public vec2 ToolPoint(double right, double forward)
        {
            double sin = Math.Sin(mf.toolPos.heading), cos = Math.Cos(mf.toolPos.heading);
            return new vec2(mf.toolPos.easting + cos * right + sin * forward, mf.toolPos.northing - sin * right + cos * forward);
        }

        /// <summary>The middle of the ground it works: of a spreader's pattern, else the tool itself.</summary>
        public vec2 WorkingPoint => IsShifted ? ToolPoint(mf.tool.offset, (ahead.Max() + ahead.Min()) / 2) : new vec2(mf.toolPos.easting, mf.toolPos.northing);

        /// <summary>After the sections' points and speeds were worked out for the tool's line.</summary>
        public void ShiftSectionPoints()
        {
            if (!IsShifted) return;
            for (int j = 0; j < mf.tool.numOfSections; j++)
            {
                mf.section[j].leftPoint = ToolPoint(mf.section[j].positionLeft, ahead[j]);
                mf.section[j].rightPoint = ToolPoint(mf.section[j].positionRight, ahead[j]);
            }
        }

        /// <summary>Is there ground to work within the hydraulic lift's look ahead of the tool?</summary>
        public bool IsWorkAhead()
        {
            const int steps = 8;
            for (int across = 0; across <= steps; across++)
            {
                double part = (double)across / steps;
                double right = mf.tool.farLeftPosition + part * (mf.tool.farRightPosition - mf.tool.farLeftPosition);
                double distance = 0.1 * (mf.vehicle.hydLiftLookAheadDistanceLeft
                    + part * (mf.vehicle.hydLiftLookAheadDistanceRight - mf.vehicle.hydLiftLookAheadDistanceLeft));
                for (int along = 0; along <= steps; along++)
                {
                    if (mf.bnd.IsPointInsideHeadArea(ToolPoint(right, distance * along / steps))) return true;
                }
            }
            return false;
        }

        /// <summary>Before the sections' points are worked out: the sections lie where the implement says while it works wider
        /// or narrower on one side. The tool's width, and with it the distance between passes, stays.</summary>
        public void ApplyEdges()
        {
            //the settings may have put the tool's own sections back meanwhile
            double[] edges = Service?.Edges;
            int count = mf.tool.numOfSections;
            if (edges != null && mf.tool.isSectionsNotZones && edges.Length == count + 1)
            {
                isEdgesApplied = true;
                for (int j = 0; j < count; j++)
                {
                    CSection s = mf.section[j];
                    if (Math.Abs(s.positionLeft - edges[j]) < 0.001 && Math.Abs(s.positionRight - edges[j + 1]) < 0.001) continue;
                    MoveSection(s, edges[j], edges[j + 1]);
                }
                SetScan();
            }
            else if (isEdgesApplied)
            {
                isEdgesApplied = false;
                if (!mf.tool.isSectionsNotZones || count != SavedSections) return;
                var before = mf.section.Take(count).Select(s => new { s.positionLeft, s.positionRight }).ToList();
                mf.SectionSetPosition();
                mf.SectionCalcWidths();
                for (int j = 0; j < count; j++)
                {
                    double left = mf.section[j].positionLeft, right = mf.section[j].positionRight;
                    mf.section[j].positionLeft = before[j].positionLeft;
                    mf.section[j].positionRight = before[j].positionRight;
                    MoveSection(mf.section[j], left, right);
                }
            }
        }

        private static int SavedSections => ToolSettings.Default.setVehicle_numSections;

        //the last points move along, or the jump would be taken for speed
        private void MoveSection(CSection s, double left, double right)
        {
            double sin = Math.Sin(mf.toolPos.heading), cos = Math.Cos(mf.toolPos.heading);
            double dLeft = left - s.positionLeft, dRight = right - s.positionRight;
            s.lastLeftPoint = new vec2(s.lastLeftPoint.easting + cos * dLeft, s.lastLeftPoint.northing - sin * dLeft);
            s.lastRightPoint = new vec2(s.lastRightPoint.easting + cos * dRight, s.lastRightPoint.northing - sin * dRight);
            s.positionLeft = left;
            s.positionRight = right;
        }

        //as SectionCalcWidths, but for the tool's width
        private void SetScan()
        {
            int count = mf.tool.numOfSections;
            for (int j = 0; j < count; j++)
            {
                CSection s = mf.section[j];
                s.sectionWidth = s.positionRight - s.positionLeft;
                s.rpSectionPosition = 250 + (int)Math.Round(s.positionLeft * 10, 0, MidpointRounding.AwayFromZero);
                s.rpSectionWidth = (int)Math.Round(s.sectionWidth * 10, 0, MidpointRounding.AwayFromZero);
            }
            mf.tool.farLeftPosition = mf.section[0].positionLeft;
            mf.tool.farRightPosition = mf.section[count - 1].positionRight;
            mf.tool.rpXPosition = 250 + (int)Math.Round(mf.tool.farLeftPosition * 10, 0, MidpointRounding.AwayFromZero);
            mf.tool.rpWidth = (int)Math.Round((mf.tool.farRightPosition - mf.tool.farLeftPosition) * 10, 0, MidpointRounding.AwayFromZero);
        }

        #endregion

        #region The tool profiles

        public bool MayChangeTool => !mf.isJobStarted && !Application.OpenForms.Cast<Form>().Any(f => f.Modal);
        public string ActiveTool => RegistrySettings.toolProfileName;
        public int SectionCount => mf.tool.isSectionsNotZones ? mf.tool.numOfSections : -1;
        public bool IsTrailing => mf.tool.isToolTrailing;
        public double TrailingLength => mf.tool.trailingToolToPivotLength - mf.tool.trailingHitchLength;
        public double Offset => mf.tool.offset;

        public IEnumerable<string> ToolNames => Directory.EnumerateFiles(RegistrySettings.toolsDirectory, "*.xml").Select(Path.GetFileNameWithoutExtension);

        /// <summary>m; no tractor has its lower links further behind the axle.</summary>
        public const double LongestAxleToHitch = 4;

        private static string PathOf(string name) => Path.Combine(RegistrySettings.toolsDirectory, name + ".xml");

        public void CreateTool(string name, ImplementLayout layout)
        {
            var settings = new ToolSettings();
            //the implement can't know the tractor: the distance from its axle is the present tool's, to be checked
            double axleToHitch = Math.Abs(ToolSettings.Default.setVehicle_hitchLength);
            //a spreader set by hand has the throwing distance in there, which the implement says itself: not twice
            if (axleToHitch > LongestAxleToHitch) axleToHitch = 1;
            settings.setVehicle_hitchLength = axleToHitch + layout.FromHitch;
            Put(layout, settings);
            XmlSettingsHandler.SaveXMLFile(PathOf(name), settings);
            Log.EventWriter($"ISOBUS tool created: {name} ({layout.Stamp})");
        }

        public void UpdateTool(string name, ImplementLayout layout)
        {
            if (name == ActiveTool) ToolSettings.Default.Save();
            var settings = new ToolSettings();
            if (XmlSettingsHandler.LoadXMLFile(PathOf(name), settings) != LoadResult.Ok) throw new IOException("Unreadable: " + name);
            Put(layout, settings);
            settings.Save(name);
            //or loading it would first write the old one back
            if (name == ActiveTool) XmlSettingsHandler.LoadXMLFile(PathOf(name), ToolSettings.Default);
            Log.EventWriter($"ISOBUS tool updated: {name} ({layout.Stamp})");
        }

        private static void Put(ImplementLayout layout, ToolSettings settings)
        {
            settings.setTool_isToolFront = layout.Mount == "front";
            settings.setTool_isToolTrailing = layout.Mount == "trailing";
            settings.setTool_isToolRearFixed = layout.Mount == "rear";
            settings.setTool_isToolTBT = false;
            settings.setVehicle_hitchLength = Math.Abs(settings.setVehicle_hitchLength) * (layout.Mount == "front" ? 1 : -1);
            settings.setVehicle_toolTrailingHitchLength = -layout.TrailingHitch;
            settings.setTool_trailingToolToPivotLength = layout.ToolToPivot;
            settings.setVehicle_toolWidth = layout.Width;
            settings.setVehicle_toolOffset = layout.Offset;
            settings.setTool_isSectionsNotZones = true;
            settings.setVehicle_numSections = layout.Widths.Count;
            settings.setTool_defaultSectionWidth = layout.Widths[0];

            double at = -layout.Width / 2;
            for (int i = 0; i <= 16; i++)
            {
                decimal position = i <= layout.Widths.Count ? Math.Round((decimal)at, 3) : 0;
                typeof(ToolSettings).GetField("setSection_position" + (i + 1)).SetValue(settings, position);
                if (i < layout.Widths.Count) at += layout.Widths[i];
            }
        }

        public bool LoadTool(string name)
        {
            //as the profile window does
            if (name != ActiveTool) ToolSettings.Default.Save();
            string before = ActiveTool;
            LoadResult result = ToolSettings.Default.Load(name);
            if (result != LoadResult.Ok)
            {
                Log.EventWriter($"Error loading tool {name}.xml ({result})");
                ToolSettings.Default.Load(before);
                return false;
            }
            RegistrySettings.Save(RegKeys.toolProfileName, name);
            Log.EventWriter($"Tool loaded: {name}");

            mf.tool = new CTool(mf);
            isEdgesApplied = false;
            mf.LoadSettings();
            mf.SendSettings();
            mf.SendRelaySettingsToMachineModule();
            return true;
        }

        public void Say(string what, string tool)
        {
            const string title = "Outil ISOBUS";
            switch (what)
            {
                case "created": mf.TimedMessageBox(6000, title, $"Outil « {tool} » créé d'après l'outil branché.\r\nVérifie la distance essieu - attelage (Outil > Attelage)."); break;
                case "picked": mf.TimedMessageBox(2500, title, $"Outil « {tool} » repris."); break;
                case "updated": mf.TimedMessageBox(2500, title, $"Outil « {tool} » mis à jour."); break;
                case "field": mf.TimedMessageBox(2500, title, "Ferme d'abord le champ."); break;
                case "nowidth": mf.TimedMessageBox(4000, title, $"« {tool} » n'a pas encore donné sa largeur."); break;
                default: mf.TimedMessageBox(4000, title, $"Impossible d'enregistrer ou de charger « {tool} »."); break;
            }
        }

        #endregion
    }
}
