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
        private const int OffsetX = 134, OffsetY = 135, Width = 67, OnTime = 205, OffTime = 206;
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
                if (ddi != OffsetX && ddi != OffsetY && ddi != Width && ddi != OnTime && ddi != OffTime) return false;
                int value = BitConverter.ToInt32(data, at + 4);
                // Some send a negative offset as 16 bits without the sign (as the task controller reads it).
                if ((ddi == OffsetX || ddi == OffsetY) && value >= 0x8000 && value <= 0xFFFF) value = (short)value;
                var key = new Key { Address = from, Element = data[at] >> 4 | data[at + 1] << 4, Ddi = ddi };
                lock (_lock)
                {
                    if (_values.TryGetValue(key, out int had) && had == value) return false;
                    _values[key] = value;
                    _changed = _now();
                    return true;
                }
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

        public void Clear() { lock (_lock) { _addresses.Clear(); _values.Clear(); } }

        /// <summary>All it holds, as frames in messages of at most <see cref="MaxPacked"/>: 4 bytes of identifier, 8 of data.
        /// Only addresses that said something of their sections.</summary>
        public List<byte[]> Pack()
        {
            var frames = new List<byte[]>();
            lock (_lock)
            {
                var speak = new HashSet<byte>(_values.Keys.Select(k => k.Address));
                foreach (var a in _addresses.Where(a => speak.Contains(a.Value)))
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
