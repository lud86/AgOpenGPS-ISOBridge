// ISOBUS implement support ported from Ludovic's AgOpenWeb fork (lud86/AgOpenWeb, Apache-2.0).

using System;
using System.Collections.Generic;
using System.Linq;

namespace AgLibrary.Isobus
{
    /// <summary>
    /// What an implement says of its sections while it is connected, overheard on the bus: ISO 11783-10 process data
    /// (PGN 0xCB00, command 3 "value") for the offsets ahead (DDI 134) and to the side (135), the width (67) and the
    /// opening and closing times (205, 206) of its elements. A spreader has none of them in its description: they come
    /// with the fertiliser chosen in it, and change with it. Who an address is comes from its address claim.
    /// <para>AgIO fills one from the ISOBridge and passes on what it holds (<see cref="Pack"/>); AgOpenGPS fills its own
    /// from that (<see cref="Unpack"/>).</para>
    /// </summary>
    public sealed class LiveGeometry
    {
        private const int OffsetX = 134, OffsetY = 135, Width = 67, OnTime = 205, OffTime = 206, Length = 226;
        // An Amazone spreader's switching points on its terminal page, kept like process data of an element that can't exist.
        private const int OnPoint = 347, OffPoint = 348, ScreenElement = 0xFFF;
        private const int EntrySize = 12;

        /// <summary>The most frames one message to AgOpenGPS holds (its length is one byte).</summary>
        public const int MaxPacked = 20;

        private struct Key : IEquatable<Key>
        {
            public byte Address; public int Element, Ddi;
            public bool Equals(Key o) => Address == o.Address && Element == o.Element && Ddi == o.Ddi;
            public override bool Equals(object o) => o is Key k && Equals(k);
            public override int GetHashCode() => Address | Element << 8 | Ddi << 20;
        }

        private readonly Func<long> _now;
        private readonly object _lock = new object();
        private readonly Dictionary<ulong, byte> _addresses = new Dictionary<ulong, byte>();
        private readonly Dictionary<Key, int> _values = new Dictionary<Key, int>();
        private long _changed = long.MinValue / 2;

        public LiveGeometry(Func<long> now = null) { _now = now ?? (() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond); }

        /// <summary>Nothing changed for a moment: an implement says its sections one by one, 0.2 s for sixteen.</summary>
        public bool Quiet => QuietFor(300);
        public bool QuietFor(int ms) { lock (_lock) return _now() - _changed > ms; }

        /// <summary>A frame that came from the bus. True when it says something new.</summary>
        public bool Heard(uint id, byte[] data, int at = 0)
        {
            if (data.Length < at + 8) return false;
            int pf = (int)(id >> 16) & 0xFF;
            byte from = (byte)id;
            if (pf == 0xCB)
            {
                if ((data[at] & 0x0F) != 3) return false;
                int ddi = data[at + 2] | data[at + 3] << 8;
                if (ddi != OffsetX && ddi != OffsetY && ddi != Width && ddi != OnTime && ddi != OffTime && ddi != Length
                    && !((ddi == OnPoint || ddi == OffPoint) && (data[at] >> 4 | data[at + 1] << 4) == ScreenElement)) return false;
                int value = BitConverter.ToInt32(data, at + 4);
                // Some send a negative offset as 16 bits without the sign (as the task controller reads it).
                if ((ddi == OffsetX || ddi == OffsetY) && value >= 0x8000 && value <= 0xFFFF) value = (short)value;
                var key = new Key { Address = from, Element = data[at] >> 4 | data[at + 1] << 4, Ddi = ddi };
                return Keep(key, value);
            }
            // The implement changes a number on its terminal page (ISO 11783-6, change numeric value).
            if (pf == 0xE7 && data[at] == 0xA8)
            {
                int number = data[at + 1] | data[at + 2] << 8;
                return (number == OnPoint || number == OffPoint)
                    && Keep(new Key { Address = from, Element = ScreenElement, Ddi = number }, BitConverter.ToInt32(data, at + 4));
            }
            if (pf == 0xEE && from < 254)
            {
                ulong name = ImplementPool.U64(data, at);
                lock (_lock)
                {
                    if (_addresses.TryGetValue(name, out byte had) && had == from) return false;
                    // Another implement at this address: what was said from it is no longer true.
                    foreach (var other in _addresses.Where(a => a.Value == from).Select(a => a.Key).ToList()) _addresses.Remove(other);
                    foreach (var k in _values.Keys.Where(k => k.Address == from).ToList()) _values.Remove(k);
                    _addresses[name] = from;
                    return true;
                }
            }
            return false;
        }

        private bool Keep(Key key, int value)
        {
            lock (_lock)
            {
                if (_values.TryGetValue(key, out int had) && had == value) return false;
                _values[key] = value;
                _changed = _now();
                return true;
            }
        }

        /// <summary>The implement with this ISOBUS NAME claimed an address.</summary>
        public bool IsThere(ulong name) { lock (_lock) return _addresses.ContainsKey(name); }

        public byte? AddressOf(ImplementPool pool) { lock (_lock) return Address(pool); }

        public void Clear() { lock (_lock) { _addresses.Clear(); _values.Clear(); } }

        /// <summary>All it holds, as frames in messages of at most <see cref="MaxPacked"/>: 4 bytes of identifier, 8 of data.
        /// The address claims first: they alone tell which implement is there, long before it says anything of itself.</summary>
        public List<byte[]> Pack()
        {
            var frames = new List<byte[]>();
            lock (_lock)
            {
                foreach (var a in _addresses)
                    frames.Add(BitConverter.GetBytes(0x18EEFF00u | a.Value).Concat(BitConverter.GetBytes(a.Key)).ToArray());
                foreach (var v in _values)
                {
                    var f = new byte[EntrySize];
                    BitConverter.GetBytes(0x0CCBFF00u | v.Key.Address).CopyTo(f, 0);
                    f[4] = (byte)(v.Key.Element << 4 | 3); f[5] = (byte)(v.Key.Element >> 4);
                    f[6] = (byte)v.Key.Ddi; f[7] = (byte)(v.Key.Ddi >> 8);
                    BitConverter.GetBytes(v.Value).CopyTo(f, 8);
                    frames.Add(f);
                }
            }
            var messages = new List<byte[]>();
            for (int i = 0; i < frames.Count; i += MaxPacked) messages.Add(frames.Skip(i).Take(MaxPacked).SelectMany(f => f).ToArray());
            return messages;
        }

        public void Unpack(byte[] data, int at, int length)
        {
            for (int i = at; i + EntrySize <= at + length && i + EntrySize <= data.Length; i += EntrySize) Heard(BitConverter.ToUInt32(data, i), data, i + 4);
        }

        public struct Times { public double On, Off; }

        /// <summary>Where a spreader opens and closes, m behind the coupling.</summary>
        public struct Lines { public double On, Off; }

        // m from the lower links to an Amazone ZA-TS's discs.
        private const double Discs = 0.75;

        /// <summary>The line furthest behind (m behind the coupling) and the distance between both lines, as the implement
        /// says them to the task controller. It doesn't say there which one opens. Null: not said.</summary>
        public void Said(ImplementPool pool, out double? furthest, out double? between)
        {
            furthest = between = null;
            lock (_lock)
            {
                byte? at = Address(pool);
                if (at == null) return;
                var sections = new HashSet<int>(pool.AllSections.Select(s => s.Number)) { pool.ConnectorNumber };
                var booms = _values.Where(v => v.Key.Address == at && v.Key.Ddi == OffsetX && !sections.Contains(v.Key.Element)).Select(v => v.Value).ToList();
                if (booms.Count > 0 && booms.All(b => b == booms[0])) furthest = -booms[0] / 1000.0;
                var lengths = _values.Where(v => v.Key.Address == at && v.Key.Ddi == Length).Select(v => v.Value).ToList();
                if (lengths.Count > 0 && lengths.All(l => l == lengths[0])) between = lengths[0] / 1000.0;
            }
        }

        /// <summary>The opening and closing lines of an Amazone spreader, from the switching points of its fertiliser: these
        /// are counted from the edge of the ground already spread, half a working width from the middle of that pass. Null
        /// while it hasn't said them, or when they don't give the line that it says to the task controller.</summary>
        public Lines? SwitchLines(ImplementPool pool, double width)
        {
            Said(pool, out double? furthest, out double? between);
            lock (_lock)
            {
                byte? at = Address(pool);
                if (at == null || furthest == null) return null;
                if (!_values.TryGetValue(new Key { Address = at.Value, Element = ScreenElement, Ddi = OnPoint }, out int on)
                    || !_values.TryGetValue(new Key { Address = at.Value, Element = ScreenElement, Ddi = OffPoint }, out int off)) return null;
                var lines = new Lines { On = Math.Round(on / 10.0 - width / 2 + Discs, 3), Off = Math.Round(width / 2 - (off - 1000) / 10.0 + Discs, 3) };
                return Agree(lines, furthest, between) ? lines : (Lines?)null;
            }
        }

        /// <summary>The same two lines from what it says to the task controller alone: the line furthest behind, the distance
        /// between them, and the times. For a terminal that works with one line it lengthens the time of the line further
        /// ahead by what it takes to drive that distance (at 12 km/h on a ZA-TS): that tells which one it is.</summary>
        public Lines? TimedLines(ImplementPool pool)
        {
            Said(pool, out double? furthest, out double? between);
            Times? times = Delays(pool);
            if (furthest == null || times == null) return null;
            double longer = Math.Round(times.Value.On - times.Value.Off, 3);
            // No distance between its lines said (DDI 226): it made that distance a time at 12 km/h for a terminal with one
            // line, so the two times give it back. At 12 km/h this is exactly what its two times do, and right at any speed.
            if (between == null) between = Math.Round(Math.Abs(longer) * TimesSpeed, 3);
            if (between.Value < 0.06) return Math.Abs(longer) < 0.06 ? new Lines { On = furthest.Value, Off = furthest.Value } : (Lines?)null;
            // Times that don't belong to this distance: said before the fertiliser changed.
            double speed = between.Value / Math.Max(Math.Abs(longer), 0.001);
            if (speed < 2.5 || speed > 4.5) return null;
            double ahead = Math.Round(furthest.Value - between.Value, 3);
            return longer > 0 ? new Lines { On = ahead, Off = furthest.Value } : new Lines { On = furthest.Value, Off = ahead };
        }

        /// <summary>m/s at which a spreader turns the distance between its lines into time (12 km/h).</summary>
        public const double TimesSpeed = 12 / 3.6;

        public static bool Agree(Lines lines, double? furthest, double? between) =>
            furthest != null && Math.Abs(Math.Max(lines.On, lines.Off) - furthest.Value) < 0.06
            && (between == null || Math.Abs(Math.Abs(lines.On - lines.Off) - between.Value) < 0.06);

        /// <summary>The time in s its sections take to open and to close, as it says; null while it hasn't.</summary>
        public Times? Delays(ImplementPool pool)
        {
            lock (_lock)
            {
                byte? at = Address(pool);
                if (at == null) return null;
                int Of(int ddi) => _values.Where(v => v.Key.Address == at && v.Key.Ddi == ddi).Select(v => (int?)v.Value).FirstOrDefault() ?? -1;
                int on = Of(OnTime), off = Of(OffTime);
                return on >= 0 && on < 20000 && off >= 0 && off < 20000 ? new Times { On = on / 1000.0, Off = off / 1000.0 } : (Times?)null;
            }
        }

        // Its claim came before AgIO listened: then the one address that speaks of its first section.
        private byte? Address(ImplementPool pool)
        {
            if (_addresses.TryGetValue(pool.Name, out byte at)) return at;
            var first = pool.AllSections.FirstOrDefault();
            if (first == null) return null;
            var speak = _values.Keys.Where(k => k.Element == first.Number && k.Ddi == OffsetX).Select(k => k.Address).Distinct().ToList();
            return speak.Count == 1 ? speak[0] : (byte?)null;
        }

        /// <summary>The implement's sections with what it said since; null while it hasn't said every section's place ahead.</summary>
        public ImplementPool Of(ImplementPool pool)
        {
            lock (_lock)
            {
                byte? at = Address(pool);
                if (at == null || pool.SectionCount == 0) return null;
                int? Value(int element, int ddi) => _values.TryGetValue(new Key { Address = at.Value, Element = element, Ddi = ddi }, out int v) ? v : (int?)null;
                var booms = pool.Booms.Select(b => b.With(b.Sections.Select(s =>
                {
                    int? width = Value(s.Number, Width);
                    return new PoolSection(Value(s.Number, OffsetX), Value(s.Number, OffsetY) ?? s.Y, width > 0 ? width : s.Width, s.Number);
                }).ToList())).ToList();
                if (booms.Any(b => b.Sections.Any(s => s.X == null || s.X < -60000 || s.X > 60000))) return null;
                return pool.With(booms, Value(pool.ConnectorNumber, OffsetX) ?? pool.ConnectorX);
            }
        }
    }
}
