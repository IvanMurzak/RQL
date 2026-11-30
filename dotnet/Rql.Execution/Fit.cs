using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Rql.Execution
{
    /// <summary>
    /// Shortens an encoded value to a size (spec §6 "Size of a value"). Lists keep their first elements, objects and maps share the
    /// room among their members so a large one hides no other, text keeps its beginning; what is left out is counted. TypeScript
    /// (<c>fit.ts</c>) and C++ (<c>encoder.cpp</c>) do the same: the fit-* cases of fixtures/execution.
    /// </summary>
    internal sealed class Fit
    {
        /// <summary>A value may always be this long, whatever a request asks for.</summary>
        public const int Least = 1024;

        /// <summary>Room for the marker that counts what is left out.</summary>
        private const int Marker = 20;

        /// <summary>The least room a member, or the cell of a row, is shortened to.</summary>
        private const int Floor = 32;

        /// <summary>The places shortened, in order, each once.</summary>
        public List<string> Places { get; } = new List<string>();

        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);

        private void Note(string place)
        {
            if (_seen.Add(place)) Places.Add(place);
        }

        /// <summary>The places shortened so far beyond the first <paramref name="count"/> are not part of the result.</summary>
        public void Forget(int count)
        {
            for (int i = Places.Count - 1; i >= count; i--)
            {
                _seen.Remove(Places[i]);
                Places.RemoveAt(i);
            }
        }

        // ------------------------------------------------------------ size

        /// <summary>UTF-8 bytes of the compact JSON (spec §12), escapes only where JSON requires them.</summary>
        public static long Size(JsonNode? n)
        {
            switch (n)
            {
                case null: return 4;
                case JsonArray a:
                {
                    long size = 2 + Math.Max(0, a.Count - 1);
                    foreach (var e in a) size += Size(e);
                    return size;
                }
                case JsonObject o:
                {
                    long size = 2 + Math.Max(0, o.Count - 1);
                    foreach (var kv in o) size += TextSize(kv.Key) + 1 + Size(kv.Value);
                    return size;
                }
                case JsonValue v when v.TryGetValue<string>(out var s): return TextSize(s);
                default: return n.ToJsonString().Length;
            }
        }

        private static long TextSize(string s)
        {
            long size = 2;
            for (int i = 0; i < s.Length; i++) size += CharSize(s, ref i);
            return size;
        }

        // The size of the character at i, which is moved to its last unit.
        private static int CharSize(string s, ref int i)
        {
            char c = s[i];
            if (c < 0x80) return c == '"' || c == '\\' || c == '\n' || c == '\r' || c == '\t' || c == '\b' || c == '\f' ? 2 : c < ' ' ? 6 : 1;
            if (c < 0x800) return 2;
            if (!char.IsHighSurrogate(c) || i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return 3;
            i++;
            return 4;
        }

        // ------------------------------------------------------------ shortening

        /// <summary>The node, shortened when it is longer than <paramref name="room"/>; it may be changed.</summary>
        public JsonNode? To(JsonNode? n, long room, string place)
        {
            if (Size(n) <= room) return n;
            switch (n)
            {
                case JsonArray a: return List(a, room, place);
                case JsonObject o: return Members(o, room, place);
                case JsonValue v when v.TryGetValue<string>(out var s):
                    Note(place);
                    return JsonValue.Create(Text(s, room));
                default: // a part of a number is another number
                    Note(place);
                    return JsonValue.Create("…");
            }
        }

        /// <summary>The cells of a row, which share its room.</summary>
        public void Row(JsonNode?[] cells, long room, IReadOnlyList<string> columns)
        {
            var sizes = cells.Select(Size).ToArray();
            if (sizes.Sum() <= room) return;
            long level = Level(sizes, room);
            for (int i = 0; i < cells.Length; i++)
                if (sizes[i] > level) cells[i] = To(cells[i], level, columns[i]);
        }

        /// <summary>What each of several parts may be long: the small ones are whole, the others share what remains.</summary>
        private static long Level(IEnumerable<long> sizes, long room)
        {
            var sorted = sizes.OrderBy(s => s).ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                long share = room / (sorted.Count - i);
                if (sorted[i] > share) return Math.Max(share, Floor);
                room -= sorted[i];
            }
            return long.MaxValue;
        }

        private static string Text(string s, long room)
        {
            long used = 2 + Marker;
            int end = 0;
            for (int i = 0; i < s.Length; i++)
            {
                used += CharSize(s, ref i);
                if (used > room) break;
                end = i + 1;
            }
            return end == 0 ? "…" : s.Substring(0, end) + "…+" + (s.Length - end).ToString(CultureInfo.InvariantCulture);
        }

        private JsonNode List(JsonArray a, long room, string place)
        {
            var items = a.ToList();
            a.Clear();
            // A list the limits had shortened says so in its last element.
            long more = 0;
            bool unknown = false;
            if (items[items.Count - 1] is JsonValue last && last.TryGetValue<string>(out var mark) && mark.StartsWith("…+", StringComparison.Ordinal))
            {
                unknown = !long.TryParse(mark.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out more);
                items.RemoveAt(items.Count - 1);
            }
            var kept = new JsonArray();
            long left = room - 2 - Marker;
            foreach (var item in items)
            {
                long size = Size(item) + 1;
                if (size > left)
                {
                    // The first that does not fit has what is left, where that says something.
                    if (left >= 8 * Floor) kept.Add(To(item, left - 1, place + "[" + kept.Count.ToString(CultureInfo.InvariantCulture) + "]"));
                    break;
                }
                kept.Add(item);
                left -= size;
            }
            more += items.Count - kept.Count;
            if (more > 0 || unknown)
            {
                if (kept.Count < items.Count) Note(place);
                kept.Add(JsonValue.Create("…+" + (unknown ? "?" : more.ToString(CultureInfo.InvariantCulture))));
            }
            return kept;
        }

        // A path that reads the member.
        private static string Member(string place, string key)
        {
            bool plain = key.Length > 0 && (char.IsLetter(key[0]) || key[0] == '_' || key[0] == '$') && key.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '$');
            return plain ? (place.Length == 0 ? key : place + "." + key) : (place.Length == 0 ? "$" : place) + "[" + AgentFormat.Quote(key) + "]";
        }

        private JsonNode Members(JsonObject o, long room, string place)
        {
            var all = o.ToList();
            o.Clear();
            long more = 0;
            bool unknown = false;
            int last = all.Count - 1;
            if (all[last].Key == "…" && all[last].Value is JsonValue m && m.TryGetValue<string>(out var mark) && mark.StartsWith("+", StringComparison.Ordinal))
            {
                unknown = !long.TryParse(mark.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out more);
                all.RemoveAt(last);
            }
            long left = room - 2 - Marker;
            var kept = new List<(string key, JsonNode? node, long size, bool whole)>();
            foreach (var kv in all)
            {
                long size = Size(kv.Value), name = TextSize(kv.Key) + 2;
                bool whole = kv.Key == "$ref"; // a part of a reference is none
                long least = whole ? size : Math.Min(size, Floor);
                if (name + least > left) continue;
                left -= name + least;
                kept.Add((kv.Key, kv.Value, size, whole));
            }
            left += kept.Where(k => !k.whole).Sum(k => Math.Min(k.size, Floor));
            long level = Level(kept.Where(k => !k.whole).Select(k => k.size), left);
            var result = new JsonObject();
            foreach (var k in kept) result[k.key] = k.whole || k.size <= level ? k.node : To(k.node, level, Member(place, k.key));
            if (kept.Count < all.Count) Note(place);
            more += all.Count - kept.Count;
            if (more > 0 || unknown) result["…"] = JsonValue.Create("+" + (unknown ? "?" : more.ToString(CultureInfo.InvariantCulture)));
            return result;
        }
    }
}
