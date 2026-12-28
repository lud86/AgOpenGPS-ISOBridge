using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AgLibrary.VirtualTerminal
{
    public enum KeyState { Released = 0, Pressed = 1, Held = 2, Aborted = 3 }

    /// <summary>
    /// An ISOBUS virtual terminal (ISO 11783-6): the native engine in VirtualTerminal/Native, on a thread of its own. The
    /// implement's screens leave as JSON messages with draw lists (VirtualTerminal/Native/README.md); the operator's touches
    /// go in by the methods here. CAN frames are carried by the caller.
    /// Threads: every event and <c>send</c> come on the engine's thread; the methods may be called from any. One engine at a
    /// time in a process.
    /// </summary>
    public sealed class TerminalEngine : IDisposable
    {
        private const string Library = "isoshim";
        private const int StepMs = 5, HeldMs = 200;

        public delegate void Sender(uint id, byte[] data, int length);

        /// <summary>JSON, "type" first.</summary>
        public event Action<string> Message;
        /// <summary>A picture, once, before the first screen that uses it: id, width, height, RGBA rows.</summary>
        public event Action<uint, int, int, byte[]> Image;
        /// <summary>The terminal has its address on the bus, or another than before.</summary>
        public event Action<byte> Claimed;
        /// <summary>The engine's warnings and errors.</summary>
        public event Action<string> Log;

        private struct Key { public bool Button; public ushort Id; }

        private readonly Sender _send;
        private readonly string _poolFolder;
        private readonly ConcurrentQueue<Action> _work = new ConcurrentQueue<Action>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Dictionary<Key, long> _held = new Dictionary<Key, long>();
        private readonly HashSet<Key> _owed = new HashSet<Key>(); // down when the link went: an abort is due
        private Thread _thread;
        private volatile bool _stopping;
        private bool _linkDown = true;

        /// <param name="poolFolder">Where the implements' screens are kept, so they needn't be sent each time.</param>
        public TerminalEngine(string poolFolder, Sender send)
        {
            _poolFolder = poolFolder;
            _send = send;
        }

        public bool IsRunning => _thread != null;

        /// <summary>The square that the implements are told they have for their screens, in pixels; set before Start. The
        /// screens kept for one size don't fit another: each needs a folder of its own.</summary>
        public ushort MaskSize { get; set; } = 480;

        /// <param name="instance">The terminal's number on the bus less one: 0 is terminal 1, the only one that assigns joysticks.</param>
        /// <param name="address">The one it had last time, which is tried first (ISO 11783-5 4.5.1); 0: the usual 38.</param>
        /// <exception cref="InvalidOperationException">With the reason: the library is missing, or refuses.</exception>
        public void Start(byte instance, byte address = 0)
        {
            if (_thread != null) return;
            Do(ForgetOtherLanguage);
            _stopping = false;
            Exception failed = null;
            using (var started = new ManualResetEventSlim())
            {
                var thread = new Thread(() => Run(instance, address, e => { failed = e; started.Set(); })) { IsBackground = true, Name = "VirtualTerminal" };
                _thread = thread;
                thread.Start();
                started.Wait();
                if (failed == null) return;
                thread.Join();
                _thread = null;
            }
            throw new InvalidOperationException(failed.Message, failed);
        }

        /// <summary>Takes the terminal off the bus. Not from the engine's own thread.</summary>
        public void Dispose()
        {
            Thread thread = _thread;
            if (thread == null) return;
            _stopping = true;
            _wake.Set();
            thread.Join();
            _thread = null;
        }

        private void Run(byte instance, byte address, Action<Exception> started)
        {
            // The native side keeps these pointers until it is stopped.
            var host = new Host
            {
                Send = OnSend, Event = OnEvent, Message = OnMessage, Image = OnImage,
                Save = OnSave, Load = OnLoad, List = OnList, Remove = OnRemove,
            };
            LogFn log = OnLog;
            try
            {
                isoshim_set_log(log, 2);
                // Its own identity number, so an implement can tell it from AgISOVirtualTerminal and AgOpenWeb.
                var config = new Config { Identity = 686, Instance = instance, PreferredAddress = address, PhysicalKeys = 12, PacketsPerCts = 16,
                    MaskWidth = MaskSize, MaskHeight = MaskSize, KeyWidth = (byte)(MaskSize / 6), KeyHeight = (byte)(MaskSize / 6) };
                int result = isoshim_vt_start(ref config, 1, ref host);
                if (result != 0) throw new InvalidOperationException("The terminal didn't start (" + result + ")");
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is BadImageFormatException || e is InvalidOperationException)
            {
                started(e);
                return;
            }
            started(null);
            while (!_stopping)
            {
                while (_work.TryDequeue(out Action call)) Do(call);
                RepeatHeld();
                isoshim_step();
                _wake.WaitOne(StepMs);
            }
            isoshim_stop();
            isoshim_set_log(null, 0);
            GC.KeepAlive(host);
            GC.KeepAlive(log);
        }

        private const int ServerAddress = 1; // of isoshim.h's events

        private void OnEvent(int terminal, int kind, int a, int b)
        {
            if (kind == ServerAddress) Do(() => Claimed?.Invoke((byte)a));
        }

        private void Do(Action call)
        {
            // Nothing may be thrown through the native code, nor end this thread.
            try { call(); }
            catch (Exception e) { try { Log?.Invoke(e.Message); } catch { } }
        }

        private void Later(Action call)
        {
            _work.Enqueue(call);
            _wake.Set();
        }

        #region The bus

        public void Receive(uint id, byte[] packet, int at, int length)
        {
            if (_thread == null || _stopping) return;
            var data = new byte[8];
            Array.Copy(packet, at, data, 0, length);
            isoshim_receive(0, id, data, length, 1);
            _wake.Set();
        }

        /// <summary>The link to the bus came or went. What was held when it went is ended as aborted.</summary>
        public void Link(bool up)
        {
            Later(() =>
            {
                if (up != _linkDown) return;
                _linkDown = !up;
                if (!up) { _owed.UnionWith(_held.Keys); return; }
                foreach (Key k in _owed)
                {
                    SendKey(k, KeyState.Aborted);
                    _held.Remove(k);
                }
                _owed.Clear();
                isoshim_link_up();
            });
        }

        #endregion

        #region The operator

        /// <summary>A press must end in Released or Aborted; the engine itself repeats Held.</summary>
        public void Press(bool button, ushort id, KeyState state)
        {
            Later(() =>
            {
                var k = new Key { Button = button, Id = id };
                bool sent = SendKey(k, state);
                if (state == KeyState.Pressed && sent)
                {
                    _held[k] = Now + HeldMs;
                    if (_linkDown) _owed.Add(k);
                }
                else if (state != KeyState.Pressed) _held.Remove(k);
            });
        }

        /// <summary>Opens a field for entry; an "edit" message describes it.</summary>
        public void Select(ushort id) => Later(() => isoshim_select(0, id, 1));
        public void Escape() => Later(() => isoshim_escape(0));
        public void Activate(ulong implement) => Later(() => isoshim_activate(0, implement));

        /// <summary>1 entered, -1 not a valid value, 0 no such field on the screen.</summary>
        public void SetNumber(ushort id, uint value, Action<int> done) => Later(() => done(isoshim_set_number(0, id, value)));
        public void SetString(ushort id, string text, Action<int> done)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            Later(() => done(isoshim_set_string(0, id, utf8, utf8.Length)));
        }

        /// <summary>A joystick's input to a function of an implement; unit 0 removes. 1 sent, else why not (isoshim.h).</summary>
        /// <param name="keep">The implement is asked to remember it as well.</param>
        public void Assign(ulong implement, ushort function, ulong unit, ushort input, bool keep, Action<int> done) =>
            Later(() => done(isoshim_aux_assign(0, implement, function, unit, unit == 0 ? (ushort)0xFFFF : input, keep ? 1 : 0)));

        /// <summary>Joysticks say what is moved ("auxInput"), and act on nothing.</summary>
        public void Learn(bool on) => Later(() => isoshim_aux_learn(0, on ? 1 : 0));

        private static bool SendKey(Key k, KeyState state) => (k.Button ? isoshim_button(0, k.Id, (int)state) : isoshim_soft_key(0, k.Id, (int)state)) == 1;

        // One that has left the screen is no longer sent.
        private void RepeatHeld()
        {
            if (_held.Count == 0 || _linkDown) return;
            long now = Now;
            foreach (Key k in _held.Where(h => h.Value <= now).Select(h => h.Key).ToList())
            {
                if (SendKey(k, KeyState.Held)) _held[k] = now + HeldMs; else _held.Remove(k);
            }
        }

        private static long Now => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        #endregion

        #region From the native code

        private void OnSend(int channel, uint id, IntPtr data, int length, int extended)
        {
            var b = new byte[length];
            Marshal.Copy(data, b, 0, length);
            Do(() => _send(id, b, length));
        }

        private void OnMessage(int terminal, IntPtr json, int length)
        {
            var b = new byte[length];
            Marshal.Copy(json, b, 0, length);
            Do(() => Message?.Invoke(Encoding.UTF8.GetString(b)));
        }

        private void OnImage(int terminal, uint id, int width, int height, IntPtr rgba)
        {
            var b = new byte[width * height * 4];
            Marshal.Copy(rgba, b, 0, b.Length);
            Do(() => Image?.Invoke(id, width, height, b));
        }

        private void OnLog(int level, IntPtr text)
        {
            string s = Marshal.PtrToStringAnsi(text);
            Do(() => Log?.Invoke(s));
        }

        // The implements' screens: FOLDER/NAME/LABEL.iop, both in hex. An implement whose store is refused starts over for ever.
        private string FolderOf(ulong name) => Path.Combine(_poolFolder, name.ToString("X16"));

        // Screens kept from before the terminal said its language may be in another one: they are asked for again, once.
        private void ForgetOtherLanguage()
        {
            const string language = "fr";
            string mark = Path.Combine(_poolFolder, "language.txt");
            if (File.Exists(mark) && File.ReadAllText(mark).Trim() == language) return;
            Directory.CreateDirectory(_poolFolder);
            foreach (string file in Directory.GetFiles(_poolFolder, "*.iop", SearchOption.AllDirectories)) File.Delete(file);
            File.WriteAllText(mark, language);
        }

        private string FileOf(ulong name, IntPtr label, int length)
        {
            var b = new byte[length];
            Marshal.Copy(label, b, 0, length);
            return Path.Combine(FolderOf(name), Hex(b) + ".iop");
        }

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("X2")));

        private int OnSave(ulong name, IntPtr label, int labelLength, IntPtr data, int length, int append)
        {
            int saved = 0;
            Do(() =>
            {
                var b = new byte[length];
                Marshal.Copy(data, b, 0, length);
                Directory.CreateDirectory(FolderOf(name));
                using (var f = new FileStream(FileOf(name, label, labelLength), append != 0 ? FileMode.Append : FileMode.Create)) f.Write(b, 0, length);
                saved = 1;
            });
            return saved;
        }

        private int OnLoad(ulong name, IntPtr label, int labelLength)
        {
            int loaded = 0;
            Do(() =>
            {
                string file = FileOf(name, label, labelLength);
                if (!File.Exists(file)) return;
                byte[] b = File.ReadAllBytes(file);
                isoshim_reply(b, b.Length);
                loaded = 1;
            });
            return loaded;
        }

        private IEnumerable<string> FilesOf(ulong name, int labelLength) => !Directory.Exists(FolderOf(name)) ? new string[0]
            : Directory.GetFiles(FolderOf(name), "*.iop").Where(f => Path.GetFileNameWithoutExtension(f).Length == 2 * labelLength).ToArray();

        private void OnList(ulong name, int labelLength)
        {
            Do(() =>
            {
                foreach (string file in FilesOf(name, labelLength))
                {
                    string hex = Path.GetFileNameWithoutExtension(file);
                    byte[] b = Enumerable.Range(0, labelLength).Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();
                    isoshim_reply(b, b.Length);
                }
            });
        }

        private int OnRemove(ulong name, IntPtr label, int labelLength)
        {
            int removed = 0;
            Do(() =>
            {
                foreach (string file in label == IntPtr.Zero ? FilesOf(name, labelLength) : new[] { FileOf(name, label, labelLength) })
                {
                    if (!File.Exists(file)) continue;
                    File.Delete(file);
                    removed = 1;
                }
            });
            return removed;
        }

        #endregion

        #region isoshim.h

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SendFn(int channel, uint id, IntPtr data, int length, int extended);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EventFn(int terminal, int kind, int a, int b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void MessageFn(int terminal, IntPtr json, int length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ImageFn(int terminal, uint id, int width, int height, IntPtr rgba);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SaveFn(ulong name, IntPtr label, int labelLength, IntPtr data, int length, int append);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int LoadFn(ulong name, IntPtr label, int labelLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ListFn(ulong name, int labelLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RemoveFn(ulong name, IntPtr label, int labelLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void LogFn(int level, IntPtr text);

        [StructLayout(LayoutKind.Sequential)]
        private struct Host
        {
            public SendFn Send; public EventFn Event; public MessageFn Message; public ImageFn Image;
            public SaveFn Save; public LoadFn Load; public ListFn List; public RemoveFn Remove;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Config
        {
            public uint Identity;
            public ushort Manufacturer, MaskWidth, MaskHeight;
            public byte Instance, PreferredAddress, KeyWidth, KeyHeight, PhysicalKeys, VirtualKeys, NavigationKeys, Version, SmallFonts, LargeFonts, PacketsPerCts;
            public byte Reserved1, Reserved2, Reserved3;
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_vt_start(ref Config config, int count, ref Host host);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isoshim_step();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isoshim_stop();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isoshim_set_log(LogFn log, int level);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isoshim_receive(int channel, uint id, byte[] data, int length, int extended);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void isoshim_reply(byte[] data, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_soft_key(int terminal, ushort id, int state);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_button(int terminal, ushort id, int state);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_activate(int terminal, ulong name);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_select(int terminal, ushort id, int open);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_set_number(int terminal, ushort id, uint value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_set_string(int terminal, ushort id, byte[] utf8, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_escape(int terminal);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_aux_assign(int terminal, ulong implement, ushort function, ulong unit, ushort input, int store);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_aux_learn(int terminal, int on);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int isoshim_link_up();

        #endregion
    }
}
