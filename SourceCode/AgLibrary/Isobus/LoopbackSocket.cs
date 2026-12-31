using System;
using System.Net.Sockets;

namespace AgLibrary.Isobus
{
    /// <summary>
    /// Windows: a UDP message to a program that isn't running makes the sender's next receive fail ("connection reset").
    /// The programs on this computer come and go, so that must never end the reception.
    /// </summary>
    public static class LoopbackSocket
    {
        private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

        public static void IgnoreMissingPrograms(Socket socket)
        {
            try
            {
                socket.IOControl(SIO_UDP_CONNRESET, new byte[4], null);
            }
            catch (Exception)
            {
                //only Windows has it, and needs it
            }
        }
    }
}
