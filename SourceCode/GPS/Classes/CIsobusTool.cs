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
        //a spreader's own lines: it opens a section on one and closes it on the other; null: both on the line in "ahead"
        private double[] onLine;
        private readonly bool[] isEntered = new bool[64];
        private bool isPatternChangeSaid;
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
            SetLines();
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
        public double AheadOf(int section) => !IsShifted ? 0 : HasLines && !mf.section[section].isMappingOn ? onLine[section] : ahead[section];

        /// <summary>The sections open on one line and close on another.</summary>
        public bool HasLines => IsShifted && onLine != null;

        //the line that decides now: the closing line once it is on the ground to work, the opening line until then
        private double DecidingLine(int section) => HasLines && !IsClosingNext(section) ? onLine[section] : ahead[section];

        /// <summary>s of look ahead. A spreader says the time it takes itself; the longer of its two times holds the distance
        /// between its lines as well, which counts already.</summary>
        public double LookAheadOn => SpreaderTime ?? ToolTimes?.On ?? mf.tool.lookAheadOnSetting;
        public double LookAheadOff => SpreaderTime ?? ToolTimes?.Off ?? mf.tool.lookAheadOffSetting;

        /// <summary>The times the implement says, whatever it is: they always take the place of the tool's settings. A
        /// spreader with its two lines has its own time instead (SpreaderTime). Two zeros are times that nobody has set.</summary>
        public LiveGeometry.Times? SaidTimes
        {
            get
            {
                if (Service == null || !Service.InUse || HasLines) return null;
                LiveGeometry.Times? said = Service.Delays;
                return said == null || said.Value.On + said.Value.Off <= 0 ? null : said;
            }
        }

        /// <summary>Those times with the operator's corrections: they take the place of the tool's settings while the
        /// implement is connected.</summary>
        public LiveGeometry.Times? ToolTimes
        {
            get
            {
                LiveGeometry.Times? said = SaidTimes;
                if (said == null) return null;
                double on = Math.Max(0, said.Value.On + ToolSettings.Default.setTool_isobusOnCorrection);
                double off = Math.Max(0, said.Value.Off + ToolSettings.Default.setTool_isobusOffCorrection);
                //the ground looked at runs from the closing time to the opening time: with a closing time beyond the other
                //there would be none, and no section would ever open
                return new LiveGeometry.Times { On = on, Off = Math.Min(on, off) };
            }
        }
        /// <summary>The same for what is painted; a turn off delay set by hand would count on top of the implement's time.</summary>
        public double PaintOn => SpreaderTime ?? ToolTimes?.On ?? mf.tool.lookAheadOnSetting;
        public double PaintOff => SpreaderTime ?? ToolTimes?.Off ?? mf.tool.lookAheadOffSetting;
        public double TurnOffDelay => SpreaderTime != null || ToolTimes != null ? 0 : mf.tool.turnOffDelay;

        /// <summary>The implement gives the times: the tool's settings aren't used.</summary>
        public bool IsTimesGiven => SpreaderTime != null || ToolTimes != null;
        public double? SpreaderTime => HasLines && Service.Delays != null ? Math.Min(Service.Delays.Value.On, Service.Delays.Value.Off) : (double?)null;

        public double OpeningLine(int section) => onLine[section];
        public double ClosingLine(int section) => ahead[section];

        /// <summary>The section works, and its closing line decides.</summary>
        public bool IsClosingNext(int section) => HasLines && mf.section[section].isMappingOn && isEntered[section];

        /// <summary>The section's ends where it is decided whether it works.</summary>
        public vec2 DecidingLeft(int section) => HasLines ? ToolPoint(mf.section[section].positionLeft, DecidingLine(section)) : mf.section[section].leftPoint;
        public vec2 DecidingRight(int section) => HasLines ? ToolPoint(mf.section[section].positionRight, DecidingLine(section)) : mf.section[section].rightPoint;

        /// <summary>The section furthest behind, m ahead of the tool.</summary>
        public double Furthest { get; private set; }

        /// <summary>The rows of the back buffer are 10 cm of ground each, or this many times more when the lines and the look
        /// ahead don't fit in its 30 m.</summary>
        public double Stretch
        {
            get
            {
                if (!HasLines) return 1;
                double lookAhead = Math.Max(mf.tool.lookAheadDistanceOnPixelsLeft, mf.tool.lookAheadDistanceOnPixelsRight);
                lookAhead = Math.Max(lookAhead, Math.Max(mf.tool.lookAheadDistanceOffPixelsLeft, mf.tool.lookAheadDistanceOffPixelsRight));
                return Math.Max(1, (Math.Max(nearest - Furthest, -Furthest) * 10 + lookAhead) / 280);
            }
        }

        private double nearest;

        //rows of the back buffer: from the section furthest behind
        public int ToolRow => IsShifted ? (int)Math.Round(-Furthest * 10 / Stretch) : 0;

        public int RowOfNearest => IsShifted ? (int)Math.Ceiling((nearest - Furthest) * 10 / Stretch) : 0;

        /// <summary>The row of the back buffer to look at for a section, that many pixels ahead of where it works.</summary>
        public int ScanRow(int section, double pixelsAhead, double height)
        {
            if (!IsShifted) return (int)pixelsAhead;
            return RowOf(DecidingLine(section), pixelsAhead, height);
        }

        private int RowOf(double line, double pixelsAhead, double height)
        {
            //rounded away from the ground it has just painted itself, or that would switch it off
            double stretch = Stretch;
            int row = (int)Math.Ceiling((line - Furthest) * 10 / stretch - 0.001);
            return Math.Max(0, Math.Min((int)(pixelsAhead / stretch) + row, (int)height - 1));
        }

        /// <summary>The section should work, by the ground on its two lines. It opens when its opening line comes on ground to
        /// work; from there on its closing line decides, as soon as that has come on ground to work as well.</summary>
        public bool IsRequired(int j, byte[] pixels, double height)
        {
            if (!mf.section[j].isMappingOn)
            {
                isEntered[j] = false;
                if (!IsFree(j, onLine[j], true, pixels, height)) return false;
                //a strip shorter than the distance between the lines: it would close at once
                return onLine[j] > ahead[j] || (IsFree(j, ahead[j], false, pixels, height) && IsInside(j, true));
            }
            bool free = IsFree(j, ahead[j], false, pixels, height);
            if (free && IsInside(j, false)) isEntered[j] = true;
            return isEntered[j] ? free : IsFree(j, onLine[j], true, pixels, height);
        }

        //not painted yet, on that line and the look ahead
        private bool IsFree(int j, double line, bool isOpening, byte[] pixels, double height)
        {
            CTool tool = mf.tool;
            double left = isOpening ? tool.lookAheadDistanceOnPixelsLeft : tool.lookAheadDistanceOffPixelsLeft;
            double right = isOpening ? tool.lookAheadDistanceOnPixelsRight : tool.lookAheadDistanceOffPixelsRight;
            int start = mf.section[j].rpSectionPosition - mf.section[0].rpSectionPosition;
            int end = Math.Min(start + mf.section[j].rpSectionWidth - 1, tool.rpWidth - 1);
            int free = 0, total = 1;
            for (int pos = start; pos <= end; pos++)
            {
                total++;
                if (pixels[RowOf(line, left + (right - left) * pos / tool.rpWidth, height) * tool.rpWidth + pos] == 0) free++;
            }
            return free * 100 / total > 100 - tool.minCoverage;
        }

        //the closing line is in the field, and out of the headland when that is left out
        private bool IsInside(int j, bool isLookingAhead)
        {
            if (mf.bnd.bndList.Count == 0) return true;
            double line = ahead[j] + (isLookingAhead ? Math.Max(mf.tool.lookAheadDistanceOffPixelsLeft, mf.tool.lookAheadDistanceOffPixelsRight) * 0.1 : 0);
            vec2 left = ToolPoint(mf.section[j].positionLeft, line), right = ToolPoint(mf.section[j].positionRight, line);
            bool isLeft = mf.bnd.IsPointInsideFenceArea(left), isRight = mf.bnd.IsPointInsideFenceArea(right);
            if (mf.tool.isSectionOffWhenOut ? !isLeft || !isRight : !isLeft && !isRight) return false;
            if (!mf.bnd.isHeadlandOn || !mf.bnd.isSectionControlledByHeadland || mf.bnd.bndList[0].hdLine.Count == 0) return true;
            return mf.bnd.IsPointInsideHeadArea(left) || mf.bnd.IsPointInsideHeadArea(right);
        }

        /// <summary>The operator copied the spreader's lines, and it still has the pattern they were copied for.</summary>
        public bool IsLinesUsed => ToolSettings.Default.setTool_isIsobusLinesOn && IsLinesPattern
            && (ToolSettings.Default.setTool_isobusOnLine != 0 || ToolSettings.Default.setTool_isobusOffLine != 0);
        public bool IsLinesPattern => Service?.Behind != null && Service.InUse
            && Math.Abs(Service.Behind.Max() - ToolSettings.Default.setTool_isobusLinesPattern) < 0.05;

        /// <summary>The operator's entry, m behind the lower links as the spreader shows them.</summary>
        public void SaveLines(bool isOn, double on, double off)
        {
            ToolSettings.Default.setTool_isIsobusLinesOn = isOn;
            ToolSettings.Default.setTool_isobusOnLine = on;
            ToolSettings.Default.setTool_isobusOffLine = off;
            if (Service?.Behind != null) ToolSettings.Default.setTool_isobusLinesPattern = Math.Round(Service.Behind.Max(), 3);
            ToolSettings.Default.Save();
            isPatternChangeSaid = false;
            SetLines();
        }

        private void SetLines()
        {
            ahead = Service.Ahead;
            onLine = null;
            double on, off;
            if (IsLinesUsed)
            {
                on = ToolSettings.Default.setTool_isobusOnLine;
                off = ToolSettings.Default.setTool_isobusOffLine;
            }
            else
            {
                on = Service.Lines?.On ?? 0;
                off = Service.Lines?.Off ?? 0;
            }
            if (IsLinesUsed || Service.Lines != null)
            {
                //the lines are for the middle of the pattern; its curve stays
                double[] behind = Service.Behind;
                double middle = behind.Max();
                ahead = behind.Select(b => Service.ToolBehind - off + middle - b).ToArray();
                onLine = behind.Select(b => Service.ToolBehind - on + middle - b).ToArray();
            }
            if (ToolSettings.Default.setTool_isIsobusLinesOn && !IsLinesPattern && Service.Live.Quiet && Service.InUse && Service.Behind != null && !isPatternChangeSaid)
            {
                isPatternChangeSaid = true;
                mf.TimedMessageBox(8000, "Outil ISOBUS", "L'engrais ou ses réglages ont changé dans l'épandeur.\r\nRecopie les lignes verte et rouge (fenêtre Outil ISOBUS).");
            }
            if (!IsShifted) { onLine = null; Furthest = 0; return; }
            Furthest = HasLines ? Math.Min(ahead.Min(), onLine.Min()) : ahead.Min();
            nearest = HasLines ? Math.Max(ahead.Max(), onLine.Max()) : ahead.Max();
        }

        /// <summary>A point by the tool: m to the right of the tractor's line, m ahead of the tool.</summary>
        public vec2 ToolPoint(double right, double forward)
        {
            double sin = Math.Sin(mf.toolPos.heading), cos = Math.Cos(mf.toolPos.heading);
            return new vec2(mf.toolPos.easting + cos * right + sin * forward, mf.toolPos.northing - sin * right + cos * forward);
        }

        /// <summary>The middle of the ground it works: of a spreader's pattern, else the tool itself.</summary>
        public vec2 WorkingPoint => IsShifted && Service.Ahead != null ? ToolPoint(mf.tool.offset, (Service.Ahead.Max() + Service.Ahead.Min()) / 2) : new vec2(mf.toolPos.easting, mf.toolPos.northing);

        /// <summary>After the sections' points and speeds were worked out for the tool's line.</summary>
        public void ShiftSectionPoints()
        {
            if (!IsShifted) return;
            for (int j = 0; j < mf.tool.numOfSections; j++)
            {
                //painted up to the closing line, from the line furthest behind
                double line = HasLines && !mf.section[j].isMappingOn ? Math.Min(ahead[j], onLine[j]) : ahead[j];
                mf.section[j].leftPoint = ToolPoint(mf.section[j].positionLeft, line);
                mf.section[j].rightPoint = ToolPoint(mf.section[j].positionRight, line);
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
