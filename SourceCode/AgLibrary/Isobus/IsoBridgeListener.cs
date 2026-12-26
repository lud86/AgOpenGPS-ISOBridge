using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AgLibrary.Isobus
{
    /// <summary>
    /// Listens to the implement bus through the ISOBridge of the ECU (UDP 9200, "AC" protocol version 1), next to
    /// AOG-TaskController: a client of its own that never puts a frame on the bus. The bridge takes four clients.
    /// Threads: a reader of its own, which calls <c>heard</c>.
    /// </summary>
    public sealed class IsoBridgeListener : IDisposable
    {
        public const int Port = 9200;
        private const int Header = 8, FrameSize = 16, AckBody = 28, GoneMs = 5000;
        private const byte Data = 1, Hello = 2, HelloAck = 3, Bye = 5, Full = 0xFF;
        private const string ClientName = "AgIO-epandeur"; // 16 bytes at most, shown on the ECU's page

        public delegate void FrameHandler(uint id, byte[] packet, int dataAt);

        private readonly Socket _socket;
        private readonly IPEndPoint _bridge;
        private readonly FrameHandler _heard;
        private readonly Timer _hello;
        private ushort _sequence;
        private volatile bool _closed;
        private long _lastAck = long.MinValue / 2;

        /// <summary>The bridge has no place left for this client.</summary>
        public bool IsFull { get; private set; }
        public bool IsConnected => !_closed && Now - Interlocked.Read(ref _lastAck) < GoneMs;

        public IsoBridgeListener(IPAddress bridge, FrameHandler heard, int port = Port)
        {
            _bridge = new IPEndPoint(bridge, port);
            _heard = heard;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 20 };
            _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            new Thread(Read) { IsBackground = true, Name = "IsoBridgeListener" }.Start();
            // The keepalive is also how the bridge learns this client again after it restarts.
            _hello = new Timer(_ => SayHello(), null, 0, 1000);
        }

        private static long Now => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        private void SayHello()
        {
            var body = new byte[20];
            body[0] = 1; // a program on the PC; no echo
            Encoding.ASCII.GetBytes(ClientName).CopyTo(body, 4);
            Send(Hello, body);
        }

        private void Send(byte type, byte[] body)
        {
            var b = new byte[Header + body.Length];
            b[0] = (byte)'A'; b[1] = (byte)'C'; b[2] = 1; b[3] = type;
            b[4] = (byte)_sequence; b[5] = (byte)(_sequence >> 8);
            _sequence++;
            body.CopyTo(b, Header);
            try { _socket.SendTo(b, _bridge); }
            catch (SocketException) { }          // no network yet: next second
            catch (ObjectDisposedException) { }
        }

        private void Read()
        {
            var b = new byte[2048];
            while (!_closed)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = _socket.ReceiveFrom(b, ref from); }
                catch (ObjectDisposedException) { return; }
                // Windows says here that the ECU's port was closed (it restarts): nothing wrong with this socket.
                catch (SocketException) { if (_closed) return; Thread.Sleep(5); continue; }
                if (!from.Equals(_bridge) || n < Header || b[0] != 'A' || b[1] != 'C' || b[2] != 1) continue;
                if (b[3] == HelloAck && n >= Header + AckBody)
                {
                    IsFull = b[Header] == Full;
                    if (!IsFull) Interlocked.Exchange(ref _lastAck, Now);
                }
                else if (b[3] == Data && n == Header + b[6] * FrameSize)
                {
                    for (int i = 0; i < b[6]; i++)
                    {
                        int at = Header + i * FrameSize;
                        uint id = BitConverter.ToUInt32(b, at);
                        if ((id & 0x80000000) != 0 && b[at + 4] == 8) _heard(id & 0x1FFFFFFF, b, at + 8);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _hello.Dispose();
            Send(Bye, new byte[0]);
            _closed = true;
            _socket.Close();
        }
    }
}
