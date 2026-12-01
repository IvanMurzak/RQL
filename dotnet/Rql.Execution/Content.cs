using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rql.Execution
{
    /// <summary>
    /// Values that hold text, JSON or memory: shown as that content, which their members do not show, and written as it (spec §6, §8).
    /// </summary>
    internal static class Content
    {
        public static bool Is(Type t) => IsJson(t) || IsText(t) || IsMemory(t);

        public static bool IsJson(Type t) => t == typeof(JsonElement) || t == typeof(JsonDocument) || typeof(JsonNode).IsAssignableFrom(t);

        public static bool IsText(Type t) => t == typeof(StringBuilder) || t == typeof(Memory<char>) || t == typeof(ReadOnlyMemory<char>);

        private static bool IsMemory(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() is Type g && (g == typeof(Memory<>) || g == typeof(ReadOnlyMemory<>));

        /// <summary>The JSON of a JSON value other than a JsonArray / JsonObject (those are a list and a map already); false for every other value.</summary>
        public static bool TryJson(object v, out JsonElement json)
        {
            switch (v)
            {
                case JsonElement e: json = e; return true;
                case JsonDocument d: json = d.RootElement; return true;
                case JsonValue n:
                    using (var copy = JsonDocument.Parse(n.ToJsonString())) json = copy.RootElement.Clone();
                    return true;
                default: json = default; return false;
            }
        }

        /// <summary>A JSON value of System.Text.Json, other than its list and map (JsonArray, JsonObject).</summary>
        public static bool IsJsonValue(object? v) => v is JsonElement || v is JsonDocument || v is JsonValue;

        /// <summary>A JSON text, number, bool or null as that value; false for other JSON and every other value.</summary>
        public static bool TryPlain(object? v, out object? plain)
        {
            plain = null;
            try
            {
                if (v == null || !TryJson(v, out var json) || json.ValueKind == JsonValueKind.Object || json.ValueKind == JsonValueKind.Array) return false;
                plain = json.ValueKind == JsonValueKind.Undefined ? null : JsonForm.Literal(json); // shown as null
                return true;
            }
            catch (Exception ex) when (V.Host(ex)) { return false; } // a disposed document
        }

        /// <summary>Whether two JSON values are the same JSON; null: one cannot be read.</summary>
        public static bool? Same(object a, object b)
        {
            Exec.Running?.CheckTime(); // long documents, compared once per item
            try { return TryJson(a, out var x) && TryJson(b, out var y) && Same(JsonNode.Parse(x.GetRawText()), JsonNode.Parse(y.GetRawText())); }
            catch (Exception ex) when (V.Host(ex)) { return null; }
        }

        // Not JsonNode.DeepEquals: before System.Text.Json 9 it compares numbers as text and {"a":null} with {"b":null} as equal.
        private static bool Same(JsonNode? a, JsonNode? b)
        {
            switch (a)
            {
                case null: return b == null;
                case JsonObject x:
                    if (!(b is JsonObject y) || x.Count != y.Count) return false;
                    foreach (var p in x)
                        if (!y.TryGetPropertyValue(p.Key, out var other) || !Same(p.Value, other)) return false;
                    return true;
                case JsonArray x:
                    if (!(b is JsonArray z) || x.Count != z.Count) return false;
                    for (int i = 0; i < x.Count; i++)
                        if (!Same(x[i], z[i])) return false;
                    return true;
                default: return b is JsonValue && Same(a.GetValue<JsonElement>(), b.GetValue<JsonElement>());
            }
        }

        private static bool Same(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind && a.ValueKind switch
        {
            JsonValueKind.String => a.GetString() == b.GetString(),
            JsonValueKind.Number => a.GetRawText() is var x && b.GetRawText() is var y && (x == y || Exact(x) == Exact(y)),
            _ => true,
        };

        /// <summary>A JSON number by its exact value: its sign, its digits without the zeros around them, the power of ten of the last one.</summary>
        private static (bool Minus, string Digits, long Power) Exact(string number)
        {
            int e = number.IndexOfAny(new[] { 'e', 'E' });
            long power = e < 0 ? 0 : int.Parse(number.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var digits = e < 0 ? number : number.Substring(0, e);
            int dot = digits.IndexOf('.');
            if (dot >= 0)
            {
                power -= digits.Length - dot - 1;
                digits = digits.Remove(dot, 1);
            }
            var bare = digits.TrimEnd('0');
            power += digits.Length - bare.Length;
            bare = bare.TrimStart('-', '0');
            return bare.Length == 0 ? (false, "", 0) : (number[0] == '-', bare, power);
        }

        /// <summary>A hash of a JSON list or object: equal content has the same, whatever the order of its members and however its numbers are written.</summary>
        public static int Hash(object v)
        {
            int left = 64;
            try { return TryJson(v, out var e) ? Hash(e, 0, ref left) : 5; }
            catch (Exception ex) when (V.Host(ex)) { return 5; }
        }

        private static int Hash(JsonElement e, int depth, ref int left)
        {
            if (--left < 0 || depth > 8) return 5;
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    int sum = 17; // the order of members says nothing; their own parts are not looked into, so what is left does not depend on it
                    foreach (var p in e.EnumerateObject()) sum = unchecked(sum + p.Name.GetHashCode() * 31 + Leaf(p.Value));
                    return sum;
                case JsonValueKind.Array:
                    int h = 19;
                    foreach (var part in e.EnumerateArray()) { if (left <= 0) break; h = unchecked(h * 31 + Hash(part, depth + 1, ref left)); }
                    return h;
                default: return Leaf(e);
            }
        }

        private static int Leaf(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => e.GetString()!.GetHashCode(),
            JsonValueKind.Number => Exact(e.GetRawText()).GetHashCode(), // a double of it depends on how it is written
            _ => (int)e.ValueKind,
        };

        /// <summary>At most <paramref name="max"/> characters of a text buffer, which has <paramref name="length"/>; null for every other value.</summary>
        public static string? TextOf(object v, int max, out int length)
        {
            length = 0;
            string text;
            switch (v)
            {
                case StringBuilder b: length = b.Length; text = b.ToString(0, Cut(length, max)); break;
                case Memory<char> m: length = m.Length; text = m.Slice(0, Cut(length, max)).ToString(); break;
                case ReadOnlyMemory<char> r: length = r.Length; text = r.Slice(0, Cut(length, max)).ToString(); break;
                default: return null;
            }
            return text;
        }

        private static int Cut(int length, int max) => Math.Min(length, Math.Max(0, max));

        /// <summary>At most <paramref name="max"/> elements of a memory and how many it has; null for every other value.</summary>
        public static Array? Elements(object v, int max, out int length)
        {
            length = 0;
            var t = v.GetType();
            if (!IsMemory(t)) return null;
            try
            {
                length = (int)t.GetProperty("Length")!.GetValue(v)!;
                var part = t.GetMethod("Slice", new[] { typeof(int), typeof(int) })!.Invoke(v, new object[] { 0, Math.Min(length, max) });
                return (Array)t.GetMethod("ToArray")!.Invoke(part, null)!;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { throw V.ReadFailed(v, ex); } // also members a linker removed
        }

        /// <summary>The array type a memory is filled from.</summary>
        public static Type ArrayOf(Type memory) => memory.GetGenericArguments()[0].MakeArrayType();

        /// <summary>Null: the runtime has no constructor for it (a linker removed it).</summary>
        public static object? FromArray(Type memory, Array items)
        {
            try { return Activator.CreateInstance(memory, items); }
            catch (Exception ex) when (ex is MissingMethodException || ex is MemberAccessException || ex is NotSupportedException) { return null; }
        }

        public static object FromText(Type t, string text) =>
            t == typeof(StringBuilder) ? new StringBuilder(text) : t == typeof(ReadOnlyMemory<char>) ? (object)text.AsMemory() : new Memory<char>(text.ToCharArray());

        /// <summary>A JSON value of type <paramref name="t"/>; null when it is of another kind (a list for a JsonObject).</summary>
        public static object? FromJson(Type t, JsonNode? json)
        {
            if (typeof(JsonNode).IsAssignableFrom(t)) return t.IsInstanceOfType(json) ? json : null;
            var document = JsonDocument.Parse(json?.ToJsonString() ?? "null");
            if (t == typeof(JsonDocument)) return document;
            using (document) return document.RootElement.Clone();
        }

        /// <summary>What a literal of the type is, as a JSON Schema.</summary>
        public static JsonObject Literal(Type t)
        {
            if (IsText(t)) return new JsonObject { ["type"] = "string" };
            if (IsMemory(t) || t == typeof(JsonArray)) return new JsonObject { ["type"] = "array" };
            return t == typeof(JsonObject) ? new JsonObject { ["type"] = "object" } : new JsonObject { ["description"] = "any JSON" };
        }
    }
}
