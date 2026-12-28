using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AgLibrary.VirtualTerminal
{
    /// <summary>
    /// The joystick assignments the operator made, for each implement and joystick, given back each time both are there and
    /// the implement hasn't asked for its own. By the standard an implement remembers them itself; not all do.
    /// </summary>
    public sealed class AuxMemory
    {
        private const int WaitMs = 3000, RetryMs = 10000;

        public sealed class Item
        {
            public ulong Implement, Unit;
            public ushort Function, Input;
            internal long Since = -1, Tried = long.MinValue / 2;
        }

        private readonly string _file;
        private readonly List<Item> _items = new List<Item>();

        public AuxMemory(string file)
        {
            _file = file;
            try
            {
                if (!File.Exists(file)) return;
                foreach (string[] p in File.ReadAllLines(file).Select(l => l.Split('\t')).Where(p => p.Length == 4))
                {
                    if (TryName(p[0], out ulong implement) && ushort.TryParse(p[1], out ushort function) && TryName(p[2], out ulong unit) && ushort.TryParse(p[3], out ushort input))
                        _items.Add(new Item { Implement = implement, Function = function, Unit = unit, Input = input });
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        public IReadOnlyList<Item> Items => _items;

        public static bool TryName(string hex, out ulong name) => ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out name);
        public static ulong Name(JToken hex) => TryName((string)hex, out ulong name) ? name : 0;

        /// <summary>The operator's choice; unit 0: none for this function. False: not written to disk.</summary>
        public bool Set(ulong implement, ushort function, ulong unit, ushort input)
        {
            _items.RemoveAll(i => i.Implement == implement && i.Function == function);
            if (unit != 0) _items.Add(new Item { Implement = implement, Function = function, Unit = unit, Input = input });
            try
            {
                File.WriteAllLines(_file, _items.Select(i => string.Join("\t", i.Implement.ToString("X16"), i.Function, i.Unit.ToString("X16"), i.Input)));
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        /// <summary>What to assign now, from the terminal's last "aux" message. Twice a second.</summary>
        public List<Item> Due(JObject aux, long now)
        {
            var due = new List<Item>();
            if (aux == null || (bool?)aux["learn"] == true) return due;
            foreach (Item item in _items)
            {
                bool there = aux["units"].Any(u => (bool)u["ready"] && Name(u["name"]) == item.Unit && u["inputs"].Any(i => (int)i["o"] == item.Input))
                    && aux["functions"].Any(f => Name(f["ws"]) == item.Implement && (int)f["o"] == item.Function);
                // Assigned already, by the implement's own memory or by this one: whatever it is, it stays.
                bool assigned = aux["assigned"].Any(a => Name(a["ws"]) == item.Implement && (int)a["o"] == item.Function && (string)a["state"] != "refused");
                if (!there) { item.Since = -1; continue; }
                if (item.Since < 0) item.Since = now;
                if (assigned || now - item.Since < WaitMs || now - item.Tried < RetryMs) continue;
                item.Tried = now;
                due.Add(item);
            }
            return due;
        }
    }
}
