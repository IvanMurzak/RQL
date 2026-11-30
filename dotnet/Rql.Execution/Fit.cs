using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Rql.Execution
{
    /// <summary>
    /// Shortens an encoded value to a size (spec §6 "Size of a value"). Lists keep their first elements, objects and maps share the
    /// room among their members so a large one hides no other, text keeps its beginning; what is left out is counted. The value itself
    /// is not changed (an adapter may keep it). TypeScript (<c>fit.ts</c>) and C++ (<c>encoder.cpp</c>) do the same: the fit-* cases of
    /// fixtures/execution.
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

        private HashSet<string>? _seen;

        private Dictionary<JsonNode, int>? _unread;

        /// <summary>A text of which only the beginning was read: as many units of it are missing already.</summary>
        public void Unread(JsonNode text, int units) => (_unread ??= new Dictionary<JsonNode, int>())[text] = units;

        private void Note(string place)
        {
            if ((_seen ??= new HashSet<string>(StringComparer.Ordinal)).Add(place)) Places.Add(place);
        }

        /// <summary>The places shortened so far beyond the first <paramref name="count"/> are not part of the result.</summary>
        public void Forget(int count)
        {
            for (int i = Places.Count - 1; i >= count; i--)
            {
                _seen!.Remove(Places[i]);
                Places.RemoveAt(i);
            }
        }

        // ------------------------------------------------------------ size

        /// <summary>UTF-8 bytes of the compact JSON (spec §12), escapes only where JSON requires them.</summary>
        public static long Size(JsonNode? n)
        {
            try { return Measure(n); }
            catch (ArgumentException) { return TextLength(n!); } // an adapter's JSON that repeats a key
        }

        private static long TextLength(JsonNode n)
        {
            var json = n.ToJsonString();
            return System.Text.Encoding.UTF8.GetByteCount(json);
        }

        private static long Measure(JsonNode? n)
        {
            switch (n)
            {
                case null: return 4;
                case JsonArray a:
                {
                    long size = 2 + Math.Max(0, a.Count - 1);
                    foreach (var e in a) size += Measure(e);
                    return size;
                }
                case JsonObject o:
                {
                    long size = 2 + Math.Max(0, o.Count - 1);
                    foreach (var kv in o) size += TextSize(kv.Key) + 1 + Measure(kv.Value);
                    return size;
                }
                case JsonValue v when v.TryGetValue<string>(out var s): return TextSize(s);
                case JsonValue v when v.TryGetValue<bool>(out var b): return b ? 4 : 5;
                case JsonValue v when v.TryGetValue<long>(out var i):
                {
                    long size = i < 0 ? 2 : 1;
                    while ((i /= 10) != 0) size++;
                    return size;
                }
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

        /// <summary>What is left of a node that is longer than <paramref name="room"/>.</summary>
        public JsonNode Shorten(JsonNode n, long room, string place)
        {
            try
            {
                switch (n)
                {
                    case JsonArray a: return List(a, room, place);
                    case JsonObject o: return Members(o, room, place);
                    case JsonValue v when v.TryGetValue<string>(out var s):
                        Note(place);
                        return JsonValue.Create(Text(s, room, _unread != null && _unread.TryGetValue(n, out int unread) ? unread : 0))!;
                }
            }
            catch (ArgumentException) { } // an adapter's JSON that repeats a key
            Note(place);
            return JsonValue.Create("…")!; // a part of a number is another number
        }

        /// <summary>What each of several parts may be long: the small ones are whole, the others share what remains.</summary>
        public static long Level(IEnumerable<long> sizes, long room)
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

        private static string Text(string s, long room, int unread)
        {
            long used = 2 + Marker;
            int end = 0;
            for (int i = 0; i < s.Length; i++)
            {
                used += CharSize(s, ref i);
                if (used > room) break;
                end = i + 1;
            }
            return end == 0 ? "…" : s.Substring(0, end) + "…+" + (s.Length - end + (long)unread).ToString(CultureInfo.InvariantCulture);
        }

        // What a marker of earlier limits counts ("…+5": 5, "…+?": -1); null: the node is none.
        private static long? Marked(JsonNode? n, string prefix)
        {
            if (!(n is JsonValue v) || !v.TryGetValue<string>(out var s) || !s.StartsWith(prefix, StringComparison.Ordinal)) return null;
            return s == prefix + "?" ? -1 : long.TryParse(s.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var more) ? more : (long?)null;
        }

        private static JsonNode Mark(string prefix, long marked, long leftOut) =>
            JsonValue.Create(prefix + (marked < 0 ? "?" : (marked + leftOut).ToString(CultureInfo.InvariantCulture)))!;

        // What ends a collection whose enumeration failed (§6).
        private static bool IsError(JsonNode? n) => n is JsonObject { Count: 1 } o && o["$error"] is JsonValue v && v.TryGetValue<string>(out var code) && code == "getter-threw";

        private JsonNode List(JsonArray a, long room, string place)
        {
            int count = a.Count;
            long left = room - 2 - Marker, marked = 0;
            // A list the limits had shortened says so in its last element; one that failed ends with its error and has no known length.
            var error = count > 0 && IsError(a[count - 1]) ? a[count - 1] : null;
            if (error != null)
            {
                left -= Size(error) + 1;
                marked = -1;
                count--;
            }
            else if (count > 0 && Marked(a[count - 1], "…+") is long more)
            {
                marked = more;
                count--;
            }
            var kept = new JsonArray();
            for (int i = 0; i < count; i++)
            {
                var item = a[i];
                long size = Size(item) + 1;
                if (size > left)
                {
                    // The first that does not fit has what is left, where that says something.
                    if (left >= 8 * Floor) kept.Add(Shorten(item!, left - 1, place + "[" + i.ToString(CultureInfo.InvariantCulture) + "]"));
                    break;
                }
                kept.Add(item?.DeepClone());
                left -= size;
            }
            int leftOut = count - kept.Count;
            if (leftOut > 0) Note(place);
            if (leftOut > 0 || (marked != 0 && error == null)) kept.Add(Mark("…+", marked, leftOut));
            if (error != null) kept.Add(error.DeepClone());
            return kept;
        }

        private JsonNode Members(JsonObject o, long room, string place)
        {
            int count = o.Count;
            long left = room - 2 - Marker, marked = 0;
            var entries = o.ToList();
            var last = entries[count - 1];
            var error = last.Key == "…" && IsError(last.Value) ? last.Value : null;
            if (error != null)
            {
                left -= Size(error) + 6;
                count--;
            }
            else if (last.Key == "…" && Marked(last.Value, "+") is long more)
            {
                marked = more;
                count--;
            }
            var kept = new List<(string key, JsonNode? node, long size, bool whole)>();
            long given = 0;
            for (int i = 0; i < count; i++)
            {
                var (key, node) = (entries[i].Key, entries[i].Value);
                long size = Size(node), name = TextSize(key) + 2;
                bool whole = key == "$ref"; // a part of a reference is none
                long least = whole ? size : Math.Min(size, Floor);
                if (name + least > left || key == "…") continue; // the marker's own key
                left -= name + least;
                if (!whole) given += least;
                kept.Add((key, node, size, whole));
            }
            long level = Level(kept.Where(k => !k.whole).Select(k => k.size), left + given);
            var result = new JsonObject();
            foreach (var k in kept) result[k.key] = k.whole || k.size <= level ? k.node?.DeepClone() : Shorten(k.node!, level, Path(place, k.key));
            int leftOut = count - kept.Count;
            if (leftOut > 0) Note(place);
            if (error != null) result["…"] = error.DeepClone();
            else if (leftOut > 0 || marked != 0) result["…"] = Mark("+", marked, leftOut);
            return result;
        }

        /// <summary>A path that reads the member, also one named like a keyword.</summary>
        private static string Path(string place, string key)
        {
            var name = IsPlain(key) ? key : key.Length > 0 && key.IndexOfAny(NoBackticks) < 0 ? "`" + key + "`" : null;
            return name == null ? (place.Length == 0 ? "$" : place) + "[" + AgentFormat.Quote(key) + "]" : place.Length == 0 ? name : place + "." + name;
        }

        private static readonly char[] NoBackticks = { '`', '\n', '\r' };

        private static bool IsPlain(string key)
        {
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (!(c == '_' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (i > 0 && c >= '0' && c <= '9'))) return false;
            }
            return key.Length > 0 && Array.IndexOf(Keywords, key.ToLowerInvariant()) < 0;
        }

        private static readonly string[] Keywords = { "and", "or", "not", "in", "is", "null", "true", "false" };
    }
}
