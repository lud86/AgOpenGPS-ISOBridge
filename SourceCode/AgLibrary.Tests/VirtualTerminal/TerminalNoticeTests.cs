using AgLibrary.VirtualTerminal;
using NUnit.Framework;

namespace AgLibrary.Tests.VirtualTerminal
{
    [TestFixture]
    public class TerminalNoticeTests
    {
        [Test]
        public void ARefusedScreenSaysWhyAndWhich()
        {
            Assert.That(TerminalNotice.Text("rejected", "Pulvé", 1, 10, 6594), Does.StartWith("Pulvé : écran refusé, il lui manque un élément (objet 6594)."));
            Assert.That(TerminalNotice.Text("rejected", "Pulvé", 1, 1, 12), Does.Contain("ne connaît pas"));
            Assert.That(TerminalNotice.Text("rejected", "Pulvé", 1, 12, 65535), Does.StartWith("Pulvé : écran refusé, il contient une erreur."));
            Assert.That(TerminalNotice.Text("rejected", "Pulvé", 2, 8, 65535), Does.Contain("mémoire"));
        }

        [Test]
        public void TheOthersAreToldApart()
        {
            Assert.That(TerminalNotice.Text("stopped", "Pulvé", 0, 0, 65535), Does.Contain("chargement"));
            Assert.That(TerminalNotice.Text("lost", "Pulvé", 0, 0, 65535), Does.Contain("ne répond plus"));
            Assert.That(TerminalNotice.Text("later", "Pulvé", 0, 0, 65535), Is.Empty);
        }
    }
}
