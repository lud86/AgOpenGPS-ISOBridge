using System.Linq;
using System.Net;
using System.Net.Sockets;
using AgLibrary.Isobus;
using NUnit.Framework;

namespace AgLibrary.Tests.Isobus
{
    /// <summary>A tank that feeds a planter's rows: on with the first, off with the last, and never without the planter.</summary>
    [TestFixture]
    public class AssociatedSectionTests
    {
        private AssociatedSection _tank;
        private long _now;

        [SetUp]
        public void SetUp() { _tank = new AssociatedSection(); _now = 100000; }

        private static AssociatedSection.Planter Isobus(bool open, bool connected = true, bool automatic = true) =>
            new AssociatedSection.Planter { IsIsobus = true, IsConnected = connected, IsAutomatic = automatic, IsAnyRowOpen = open };

        // Every 100 ms, as the positions come; the last answer.
        private bool Run(int ms, bool asked, AssociatedSection.Planter planter, double ahead = 1)
        {
            bool isOn = false;
            for (int i = 0; i < ms / 100; i++) { _now += 100; isOn = _tank.Update(asked, ahead, planter, _now); }
            return isOn;
        }

        [Test]
        public void FollowsWhatIsAskedWithoutAnIsobusPlanter()
        {
            var planter = new AssociatedSection.Planter();
            Assert.That(Run(500, false, planter), Is.False);
            Assert.That(Run(100, true, planter), Is.True);
            Assert.That(Run(60000, true, planter), Is.True);
            Assert.That(Run(100, false, planter), Is.False);
            Assert.That(_tank.Why, Is.EqualTo(AssociatedSection.Reason.NotAsked));
        }

        [Test]
        public void OpensBeforeTheRowsAndStaysWithThem()
        {
            Run(1000, false, Isobus(false));
            Assert.That(Run(100, true, Isobus(false)), Is.True, "at once, the rows are still closed");
            Assert.That(Run(2000, true, Isobus(false)), Is.True, "1 s ahead, and the time to report");
            Assert.That(Run(30000, true, Isobus(true)), Is.True);
            Assert.That(Run(100, false, Isobus(true)), Is.False, "ahead of the last row that closes");
        }

        [Test]
        public void ClosesWhenThePlanterDoesNotOpen()
        {
            Run(1000, false, Isobus(false));
            Assert.That(Run(3000, true, Isobus(false)), Is.False, "lifted");
            Assert.That(_tank.Why, Is.EqualTo(AssociatedSection.Reason.PlanterOff));
            Assert.That(Run(100, true, Isobus(true)), Is.True, "lowered");
        }

        [Test]
        public void ClosesWhenAllRowsAreCutOnThePlanter()
        {
            Run(10000, true, Isobus(true));
            Assert.That(Run(1000, true, Isobus(false)), Is.True);
            Assert.That(Run(100, true, Isobus(false)), Is.False);
            Assert.That(Run(100, true, Isobus(true)), Is.True);
        }

        [Test]
        public void ClosesWhenThePlanterIsGone()
        {
            Run(5000, true, Isobus(true));
            Assert.That(Run(1000, true, Isobus(false, connected: false)), Is.True, "a moment without news");
            Assert.That(Run(600, true, Isobus(false, connected: false)), Is.False);
            Assert.That(_tank.Why, Is.EqualTo(AssociatedSection.Reason.PlanterGone));
            Assert.That(Run(60000, true, Isobus(false, connected: false)), Is.False);
            Assert.That(new AssociatedSection().Update(true, 1, Isobus(false, connected: false), _now), Is.False, "never seen");
        }

        [Test]
        public void FollowsTheRowsOfAPlanterInManual()
        {
            Assert.That(Run(1000, true, Isobus(false, automatic: false)), Is.False);
            Assert.That(Run(100, false, Isobus(true, automatic: false)), Is.True);
        }

        [Test]
        public void SaysItsStateAndHearsTheTank()
        {
            Assert.That(_tank.Pack(), Is.EqualTo(new byte[] { 0x80, 0x81, 0x7F, 0xE1, 1, 1, 0 }));
            Run(100, true, Isobus(true));
            Assert.That(_tank.Pack()[5], Is.EqualTo(3));

            Assert.That(_tank.IsAnswered(_now), Is.False);
            _tank.Heard(new byte[] { 0x80, 0x81, 0x7F, 0xE1, 1, 7, 0 }, _now);
            Assert.That(_tank.IsAnswered(_now), Is.False, "its own message");
            _tank.Heard(new byte[] { 0x80, 0x81, 0x80, 0xE1, 1, 5, 0 }, _now);
            Assert.That(_tank.IsTankConnected(_now) && _tank.IsTankWorking(_now) && !_tank.IsTankAutomatic(_now));
            Assert.That(_tank.IsAnswered(_now + 3000), Is.False);
        }

        [Test]
        public void GivesRateControllerOneSection()
        {
            var sections = new byte[] { 0x80, 0x81, 0x7F, 0xE5, 10, 0x0C, 0x80, 0, 0, 0, 0, 0, 0, 21, 22, 0 };
            Assert.That(AssociatedSection.ForOneSection(sections, true, 6), Is.EqualTo(new byte[] { 0x80, 0x81, 0x7F, 0xE5, 10, 1, 0, 0, 0, 0, 0, 0, 0, 21, 22, 0 }));
            Assert.That(AssociatedSection.ForOneSection(sections, false, 6)[5], Is.EqualTo(0));
            Assert.That(sections[5], Is.EqualTo(0x0C), "the rows' message stays");

            var steer = new byte[] { 0x80, 0x81, 0x7F, 0xFE, 8, 80, 0, 1, 2, 3, 4, 0xF0, 0x0F, 0 };
            Assert.That(AssociatedSection.ForOneSection(steer, true, 6), Is.EqualTo(new byte[] { 0x80, 0x81, 0x7F, 0xFE, 8, 80, 0, 1, 2, 3, 4, 1, 0, 0 }));

            var widths = new byte[39];
            widths[3] = 0xEB; widths[4] = 33; widths[37] = 8;
            for (int i = 0; i < 8; i++) widths[5 + 2 * i] = 75;
            byte[] own = AssociatedSection.ForOneSection(widths, false, 6);
            Assert.That(own[5] + 256 * own[6], Is.EqualTo(600));
            Assert.That(own.Skip(7).Take(30).All(b => b == 0) && own[37] == 1 && own.Length == 39);

            Assert.That(AssociatedSection.ForOneSection(new byte[] { 0x80, 0x81, 0x7F, 0xEF, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true, 6), Is.Null);
        }

        // RateController isn't running: Windows answers the message with an error at the next receive, which ended
        // AgOpenGPS's reception (no position any more).
        [Test]
        public void AMissingProgramDoesNotEndTheReception()
        {
            Assert.That(ReceivesAfterMissingProgram(true), Is.True);
            if (System.Environment.OSVersion.Platform == System.PlatformID.Win32NT) Assert.That(ReceivesAfterMissingProgram(false), Is.False, "the cause");
        }

        private static bool ReceivesAfterMissingProgram(bool isIgnored)
        {
            using (var closed = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var own = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var agIO = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                closed.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                int port = ((IPEndPoint)closed.LocalEndPoint).Port;
                closed.Close();
                if (isIgnored) LoopbackSocket.IgnoreMissingPrograms(own);
                own.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                own.ReceiveTimeout = 2000;
                own.SendTo(new byte[] { 1 }, new IPEndPoint(IPAddress.Parse("127.0.0.2"), port));
                System.Threading.Thread.Sleep(200);
                agIO.SendTo(new byte[] { 2 }, own.LocalEndPoint);
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                try { return own.ReceiveFrom(new byte[10], ref from) == 1; }
                catch (SocketException) { return false; }
            }
        }

        // What CAssociatedTool counts on: AgIO's socket is on 127.0.0.1, RateController's on every address with the same port.
        [Test]
        public void TheTwoProgramsAreReachedApart()
        {
            using (var agIO = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var rate = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var from = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                if (System.Type.GetType("Mono.Runtime") != null) agIO.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                agIO.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                int port = ((IPEndPoint)agIO.LocalEndPoint).Port;
                rate.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                rate.Bind(new IPEndPoint(IPAddress.Any, port));
                from.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                agIO.ReceiveTimeout = rate.ReceiveTimeout = 2000;

                var buffer = new byte[10];
                from.SendTo(new byte[] { 1 }, new IPEndPoint(IPAddress.Loopback, port));
                Assert.That(agIO.Receive(buffer), Is.EqualTo(1));
                Assert.That(buffer[0], Is.EqualTo(1));
                from.SendTo(new byte[] { 2 }, new IPEndPoint(IPAddress.Parse("127.0.0.2"), port));
                Assert.That(rate.Receive(buffer), Is.EqualTo(1));
                Assert.That(buffer[0], Is.EqualTo(2), "RateController must not have got AgIO's");
                System.Threading.Thread.Sleep(200);
                Assert.That(agIO.Available + rate.Available, Is.EqualTo(0));
            }
        }
    }
}
