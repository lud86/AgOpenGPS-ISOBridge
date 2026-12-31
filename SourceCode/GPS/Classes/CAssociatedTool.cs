using System;
using System.Net;
using AgLibrary.Isobus;
using AgOpenGPS.Forms;
using AgOpenGPS.Properties;

namespace AgOpenGPS
{
    /// <summary>
    /// A second tool that works through the one in use, such as a liquid fertiliser tank in front that feeds the row units
    /// of a planter: one section over the whole width, on from the first row that opens to the last one that closes, with
    /// its own times. It is saved with the tool. An ISOBUS tank gets it through AOG-TaskController; RateController gets the
    /// tool's section messages with this one section in place of the rows. The rows themselves aren't changed by it.
    /// Everything runs on the window's thread.
    /// </summary>
    public class CAssociatedTool
    {
        public enum Command { None = 0, Isobus = 1, RateController = 2 }

        private readonly FormGPS mf;
        private readonly AssociatedSection state = new AssociatedSection();
        private readonly bool[] isRowNeeded = new bool[FormGPS.MAXSECTIONS];
        private string isobusTool = "";
        private bool wasOwnList;
        private int ticks;
        private FormAssociatedTool form;

        //AgIO listens on 127.0.0.1 alone and RateController on every address of this computer: a message to another
        //loopback address reaches RateController only, one to 127.0.0.1 AgIO only
        private static readonly EndPoint agIO = new IPEndPoint(IPAddress.Loopback, 17777);
        private static readonly EndPoint rateController = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 17777);

        public CAssociatedTool(FormGPS _f)
        {
            mf = _f;
        }

        public Command Mode => ToolSettings.Default.setTool_associatedCommand == 1 ? Command.Isobus
            : ToolSettings.Default.setTool_associatedCommand == 2 ? Command.RateController : Command.None;
        public bool IsUsed => Mode != Command.None;
        public bool IsOn => IsUsed && state.IsOn;
        public AssociatedSection.Reason Why => state.Why;
        public double SecondsOn => Math.Max(0, ToolSettings.Default.setTool_associatedOn);
        public double SecondsOff => Math.Max(0, ToolSettings.Default.setTool_associatedOff);

        public bool IsAnswered => state.IsAnswered(Now);
        public bool IsTankConnected => state.IsTankConnected(Now);
        public bool IsTankAutomatic => state.IsTankAutomatic(Now);
        public bool IsTankWorking => state.IsTankWorking(Now);

        private static long Now => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        public void ShowForm(System.Windows.Forms.IWin32Window owner)
        {
            if (form == null || form.IsDisposed) form = new FormAssociatedTool(mf);
            if (!form.Visible) form.Show(owner);
            form.Activate();
        }

        /// <summary>The operator's choice; the first time the times start as the tool's own.</summary>
        public void Choose(Command mode)
        {
            ToolSettings saved = ToolSettings.Default;
            if (mode != Command.None && saved.setTool_associatedOn == 0 && saved.setTool_associatedOff == 0)
            {
                saved.setTool_associatedOn = Math.Round(mf.isobusTool.LookAheadOn, 1);
                saved.setTool_associatedOff = Math.Round(mf.isobusTool.LookAheadOff, 1);
            }
            saved.setTool_associatedCommand = (int)mode;
            saved.Save();
            if (mode == Command.None) state.Stop();
            SendWidths();
        }

        #region Is it needed

        //pixels of 10 cm; both ends of the tool, as for its own look ahead
        private static double Pixels(double speed, double seconds, double least) => Math.Max(least, Math.Min(200, speed * seconds * 10));

        /// <summary>Rows of the back buffer it has to see.</summary>
        public int RowsToRead => !IsUsed || mf.isobusTool.IsShifted ? 0
            : (int)Pixels(Math.Max(mf.tool.farLeftSpeed, mf.tool.farRightSpeed), Math.Max(SecondsOn, SecondsOff), LeastAhead) + 1;

        //the ground right at the rows is being painted: look at least this far ahead of it
        private const double LeastAhead = 3;

        /// <summary>After the tool's own sections are decided, with the same picture of the ground.</summary>
        public void Update(byte[] pixels, double height)
        {
            if (!IsUsed) return;
            bool isAsked = false;
            for (int j = 0; j < mf.tool.numOfSections; j++)
            {
                isRowNeeded[j] = IsRowNeeded(j, pixels, (int)height);
                if (isRowNeeded[j]) isAsked = true;
            }
            state.Update(isAsked, SecondsOn, Planter(), Now);
        }

        private AssociatedSection.Planter Planter()
        {
            string tool = RegistrySettings.toolProfileName;
            bool isTcThere = mf.isobus.IsAlive(), isConnected = isTcThere && mf.isobus.HasActiveClients;
            //seen on the bus since this tool was taken, or known as an implement's tool
            if (isConnected) isobusTool = tool;
            var planter = new AssociatedSection.Planter
            {
                IsConnected = isConnected,
                IsIsobus = isobusTool == tool || (isTcThere && mf.isobusTool.Service != null && mf.isobusTool.Service.IsImplementTool(tool)),
                IsAutomatic = mf.isobus.SectionControlEnabled,
            };
            for (int j = 0; isConnected && j < mf.tool.numOfSections; j++) planter.IsAnyRowOpen |= mf.isobus.IsSectionOn(j);
            return planter;
        }

        private bool IsRowNeeded(int j, byte[] pixels, int height)
        {
            CSection row = mf.section[j];
            if (row.sectionBtnState == btnStates.On) return true;
            if (row.sectionBtnState == btnStates.Off || mf.avgSpeed < mf.vehicle.slowSpeedCutoff || row.speedPixels < 0) return false;
            //the rows of a tool that doesn't work in one line have their own reckoning
            if (mf.isobusTool.IsShifted) return row.isSectionOn;
            if (mf.bnd.bndList.Count > 0 && !row.isInBoundary) return false;

            //as the tool's own sections: the ground between its closing and its opening time
            if (SecondsOff <= SecondsOn) return IsWork(j, SecondsOff, SecondsOn, pixels, height);
            //closes earlier than it opens: a strip shorter than that would close it at once
            return IsWork(j, SecondsOn, SecondsOn, pixels, height) && IsWork(j, SecondsOff, SecondsOff, pixels, height);
        }

        private bool IsWork(int j, double from, double to, byte[] pixels, int height)
        {
            CTool tool = mf.tool;
            double nearLeft = Pixels(tool.farLeftSpeed, from, from == to ? LeastAhead : 0), nearRight = Pixels(tool.farRightSpeed, from, from == to ? LeastAhead : 0);
            double farLeft = Pixels(tool.farLeftSpeed, to, LeastAhead), farRight = Pixels(tool.farRightSpeed, to, LeastAhead);
            int start = mf.section[j].rpSectionPosition - mf.section[0].rpSectionPosition;
            int end = Math.Min(start + mf.section[j].rpSectionWidth - 1, tool.rpWidth - 1);
            int total = 1, unworked = 0, unworkedColumns = 0;
            bool isHeadlandLine = false;
            for (int pos = start; pos <= end; pos++)
            {
                double part = (double)pos / tool.rpWidth;
                int first = Math.Min((int)(nearLeft + (nearRight - nearLeft) * part), height - 1);
                int last = Math.Min((int)(farLeft + (farRight - farLeft) * part), height - 1);
                int before = unworked;
                for (int y = first; y <= last; y++)
                {
                    byte pixel = pixels[y * tool.rpWidth + pos];
                    total++;
                    if (pixel == 0) unworked++;
                    else if (pixel == 250) isHeadlandLine = true;
                }
                if (unworked > before) unworkedColumns++;
            }
            if (!tool.IsGroundToWork(j, isRowNeeded[j], unworked * 100 / total, unworkedColumns, end - start + 1)) return false;
            if (mf.bnd.bndList.Count == 0 || !mf.bnd.isHeadlandOn || !mf.bnd.isSectionControlledByHeadland || mf.bnd.bndList[0].hdLine.Count == 0 || isHeadlandLine) return true;
            return IsOutOfHeadland(mf.section[j].leftPoint, (farLeft + (farRight - farLeft) * start / tool.rpWidth) * 0.1)
                || IsOutOfHeadland(mf.section[j].rightPoint, (farLeft + (farRight - farLeft) * (end + 1) / tool.rpWidth) * 0.1);
        }

        private bool IsOutOfHeadland(vec2 point, double ahead)
        {
            double heading = mf.toolPivotPos.heading;
            return mf.bnd.IsPointInsideHeadArea(new vec2(point.easting + Math.Sin(heading) * ahead, point.northing + Math.Cos(heading) * ahead));
        }

        #endregion

        #region Its messages

        /// <summary>Every 125 ms: the task controller must know which implement is the tank before a field is open.</summary>
        public void Tick()
        {
            if (!mf.isJobStarted) state.Stop();
            if (++ticks % 4 != 0) return;
            if (IsSent && !mf.isJobStarted) mf.SendPgnToLoop(state.Pack());
            //another tool was taken: RateController's section widths are the rows' again, or no longer
            bool isOwnList = Mode == Command.RateController;
            if (isOwnList == wasOwnList) return;
            wasOwnList = isOwnList;
            SendWidths();
        }

        //the task controller takes the implement with one section for the tank: not when that is the tool itself
        private bool IsSent => Mode == Command.Isobus && mf.tool.numOfSections > 1;

        /// <summary>With the section states of each position.</summary>
        public void SendState()
        {
            if (IsSent) mf.SendPgnToLoop(state.Pack());
        }

        public void Heard(byte[] data) => state.Heard(data, Now);

        /// <summary>A message with sections: RateController gets the one section, the others the rows.</summary>
        public void SendSections(byte[] pgn)
        {
            byte[] own = Mode == Command.RateController ? AssociatedSection.ForOneSection(pgn, IsOn, mf.tool.width) : null;
            if (own == null)
            {
                mf.SendPgnToLoop(pgn);
                return;
            }
            mf.SendPgnToLoop(pgn, agIO);
            mf.SendPgnToLoop(own, rateController);
        }

        /// <summary>RateController asks its operator to accept them when they aren't the ones it has.</summary>
        public void SendWidths()
        {
            wasOwnList = Mode == Command.RateController;
            mf.FillSectionWidths();
            SendSections(mf.p_235.pgn);
        }

        /// <summary>RateController's switches (its messages have no source) are for the fertiliser alone, which it switches
        /// itself: the rows don't follow them.</summary>
        public bool IsOwnSwitch(byte[] data) => Mode == Command.RateController && data[2] == 0;

        #endregion
    }
}
