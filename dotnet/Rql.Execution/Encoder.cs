using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rql.Execution
{
    /// <summary>Live value → JSON per spec §6. Only what survived filtering/projection is encoded.</summary>
    internal sealed class Encoder
    {
        private readonly Exec _x;

        private readonly Func<object?, int, JsonNode?> _encode;
        private readonly Func<object, JsonObject> _summary;

        /// <summary>
        /// Levels of nested lists / maps / plain objects written out in full instead of as summaries ("List&lt;T&gt;[3]").
        /// 0 = query output (compact); <see cref="RqlEngine.Present"/> raises it for whole values such as tool results.
        /// </summary>
        private readonly int _expand;

        public Encoder(Exec x, int expand = 0)
        {
            _x = x;
            _expand = expand;
            _encode = Encode;
            _summary = o => Summary(o, _x.Types.Info(o.GetType()));
        }

        /// <param name="receipt">For a set / call receipt (spec §8), what its rows are ("changes" / "calls"): when the byte budget
        /// shortens it, the hint says that every one was made (or, on a dry run, checked) instead of suggesting paging, which would
        /// repeat the mutation. Null for query rows.</param>
        public QueryResult Rows(string[] columns, List<object?[]> rows, string? receipt = null)
        {
            var r = new QueryResult { Ok = true, Kind = ResultKind.Rows, Columns = columns.ToList(), Rows = new List<JsonNode?[]>(), Receipt = receipt != null };
            long bytes = 0;
            foreach (var row in rows)
            {
                var enc = row.Select(v => Encode(v)).ToArray();
                bytes += enc.Sum(n => (long)(n?.ToJsonString().Length ?? 4)) + columns.Length;
                if (bytes > _x.MaxOutputBytes && r.Rows.Count > 0)
                {
                    r.Truncated = true;
                    r.Diagnostics.Add(Diagnostic.Warning("output-truncated", $"output limited to {_x.MaxOutputBytes} bytes; {r.Rows.Count} of {rows.Count} rows returned",
                        receipt != null
                            ? $"the receipt is shortened, not the change: all {rows.Count} {(_x.Options.DryRun ? $"planned {receipt} were checked (dry run)" : receipt + " were made")}; do not repeat it"
                            : "select fewer/smaller columns or page with skip/first"));
                    break;
                }
                r.Rows.Add(enc);
            }
            r.Total = rows.Count;
            return r;
        }

        public QueryResult Items(List<object?> items)
        {
            var r = new QueryResult { Ok = true, Kind = ResultKind.Items, Items = new List<JsonNode?>() };
            long bytes = 0;
            foreach (var it in items)
            {
                if (Fits(r, it, ref bytes)) continue;
                ItemsTruncated(r, items.Count.ToString(CultureInfo.InvariantCulture));
                break;
            }
            return r;
        }

        /// <summary>Encodes an item into the result unless it passes the byte budget (the first one always fits).</summary>
        private bool Fits(QueryResult r, object? item, ref long bytes)
        {
            var n = Encode(item);
            bytes += n?.ToJsonString().Length ?? 4;
            if (bytes > _x.MaxOutputBytes && r.Items!.Count > 0) return false;
            r.Items!.Add(n);
            return true;
        }

        private void ItemsTruncated(QueryResult r, string total)
        {
            r.Truncated = true;
            r.Diagnostics.Add(Diagnostic.Warning("output-truncated", $"output limited to {_x.MaxOutputBytes} bytes; {r.Items!.Count} of {total} items returned", "use select to project fewer members"));
        }

        /// <summary>
        /// The elements of a list as items, up to the byte budget. The total is the list's own count or, for a sequence without
        /// one, counted within the budgets; when it cannot be (endless, too slow, it throws) the result has none and is truncated.
        /// </summary>
        public QueryResult Sequence(object list)
        {
            var r = new QueryResult { Ok = true, Kind = ResultKind.Items, Items = new List<JsonNode?>() };
            _x.BeginOutput();
            long bytes = 0, read = 0;
            bool cut = false;
            int? known = V.KnownCount(list);
            // A stored list is copied, so a getter that changes it while it is encoded does not matter.
            var elements = TypeModel.Get(list.GetType()).IsStored ? V.Iterate(list).ToList() : V.Iterate(list);
            try
            {
                foreach (var it in elements)
                {
                    read++;
                    if (cut || Fits(r, it, ref bytes)) continue;
                    cut = true;
                    if (known > read) { read = known.Value; break; }
                }
                r.Total = read;
                if (cut) ItemsTruncated(r, read.ToString(CultureInfo.InvariantCulture));
            }
            catch (RqlException ex)
            {
                r.Truncated = true;
                if (cut) ItemsTruncated(r, "an unknown number of");
                r.Diagnostics.Add(Diagnostic.Warning(ex.Code == "getter-threw" ? ex.Code : "output-truncated",
                    ex.Code == "getter-threw" ? $"{ex.Message}; {r.Items.Count} item(s) returned" : $"the sequence was not read to its end ({ex.Message}); {r.Items.Count} item(s) returned"));
            }
            return r;
        }

        /// <summary>The size of a collection as text: its own count or counted within the budgets, "?" when neither gives one.</summary>
        internal static string CountText(object v)
        {
            try { return (V.Count(v) ?? 0).ToString(CultureInfo.InvariantCulture); }
            catch (RqlException) { return "?"; }
        }

        /// <summary>
        /// Elements of sequences without a count that this result may still read only to count them: one endless sequence uses it
        /// up, so many of them do not add up.
        /// </summary>
        private long _counting;

        /// <summary>Whether one more element may be read only to count it.</summary>
        private bool Countable() => ++_counting <= _x.MaxVisited && ((_counting & 15) != 0 || !_x.ReadTimeUp);

        /// <summary>
        /// Collections, structs and objects written out for one item. Nested lists of fresh lists multiply per level (the byte
        /// budget only drops whole items), so past this the rest of the item is "…".
        /// </summary>
        private const int MaxValues = 100_000;

        private int _values;

        /// <summary>
        /// Reads a nested collection for the output: <paramref name="add"/> takes each element while there is room and says whether
        /// it took it. Returns the number of elements it did not take as text, null: none; "?": not known (spec §6).
        /// </summary>
        private string? Read(object v, IEnumerable<object?> elements, Func<object?, bool> add, out RqlException? failed)
        {
            failed = null;
            int? known = V.KnownCount(v);
            long total = 0;
            int taken = 0;
            using var e = elements.GetEnumerator();
            while (true)
            {
                try { if (!e.MoveNext()) break; }
                // Encoding an element may run a getter that changes the collection.
                catch (Exception ex) when (V.Host(ex)) { failed = V.ReadFailed(v, ex); return null; }
                catch (RqlException ex)
                {
                    if (ex.Code == "getter-threw") failed = ex;
                    return failed != null ? null : "?";
                }
                total++;
                if (taken < _x.MaxListItems)
                {
                    if (add(e.Current)) taken++;
                    else if (!Countable()) return "?";
                }
                else if (known >= total) { total = known.Value; break; }
                else if (!Countable()) return "?";
            }
            return total > taken ? (total - taken).ToString(CultureInfo.InvariantCulture) : null;
        }

        /// <summary>The lists and maps being encoded (by identity): one nested in itself, or nested deeper than
        /// <see cref="Compiler.MaxCompareDepth"/>, encodes as "…" instead of recursing forever (spec §6).</summary>
        private readonly HashSet<object> _open = new HashSet<object>(RefEq.Instance);

        private bool Open(object collection) => _open.Count < Compiler.MaxCompareDepth && _open.Add(collection);

        public JsonNode? Encode(object? v, int depth = 0)
        {
            if (depth == 0)
            {
                _x.BeginOutput();
                _values = _whole = 0;
            }
            if (v != null && _x.Types.IsDead(v)) return null; // final guard: destroyed objects encode as null
            if (v != null && (_x.Types.Caps & AdapterCaps.Encode) != 0)
            {
                var adapters = _x.Types.Info(v.GetType()).EncodeAdapters;
                if (adapters.Length > 0)
                {
                    var ctx = new EncodeContext(_encode, _summary, depth);
                    foreach (var a in adapters)
                    {
                        var n = a.Encode(v, ctx);
                        if (n != null) return n;
                    }
                }
            }
            switch (v)
            {
                case null:
                case Missing _:
                case Unknown _:
                    return null;
                case RqlError e:
                    if (e.Detail != null && _x.CellErrors.Count < 3)
                    {
                        var text = e.Code + ": " + e.Detail;
                        if (!_x.CellErrors.Contains(text)) _x.CellErrors.Add(text);
                    }
                    return new JsonObject { ["$error"] = e.Code };
                case bool b:
                    return JsonValue.Create(b);
                case string s:
                    return JsonValue.Create(s);
                case char c:
                    return JsonValue.Create(c.ToString());
                case float f:
                    return Number(double.Parse(V.FormatNumber(f), CultureInfo.InvariantCulture));
                case double d:
                    return Number(d);
                case decimal m:
                    return JsonValue.Create(m);
                case Enum en:
                    if (_x.Types.Info(en.GetType()).WriteConversion is JsonConversion named) return Converted(named, en, depth);
                    return JsonValue.Create(en.ToString());
                case RowValue row:
                {
                    var o = new JsonObject();
                    for (int i = 0; i < row.Columns.Length; i++) o[row.Columns[i]] = Encode(row.Values[i], depth + 1);
                    return o;
                }
                case MapEntry me:
                    return new JsonObject { ["key"] = Encode(me.Key, depth + 1), ["value"] = Encode(me.Value, depth + 1) };
            }
            if (V.Exact(v) is BigInteger exact) return JsonNode.Parse(exact.ToString(CultureInfo.InvariantCulture))!;
            if (V.TryNumber(v, out var num)) return Number(num);
            var info = _x.Types.Info(v.GetType());
            if (info.WriteConversion != null) return Converted(info.WriteConversion, v, depth);
            if (info.IsContent && ContentOf(v, depth, out var content)) return content;
            if (info.IsReflection) return JsonValue.Create(v is Type type ? type.FullName ?? type.Name : v.ToString());
            if (info.Kind != TypeKind.Scalar && info.Kind != TypeKind.Enum && ++_values > MaxValues) return JsonValue.Create("…");
            switch (info.Kind)
            {
                case TypeKind.List:
                {
                    if (!Open(v)) return JsonValue.Create("…");
                    try
                    {
                        var arr = new JsonArray();
                        var rest = Read(v, V.Iterate(v), el => { arr.Add(Encode(el, depth + 1)); return true; }, out var failed);
                        if (failed != null)
                        {
                            var error = Encode(new RqlError(failed.Code, failed.Message), depth + 1);
                            if (arr.Count == 0) return error;
                            arr.Add(error);
                        }
                        else if (rest != null) arr.Add(JsonValue.Create("…+" + rest));
                        return arr;
                    }
                    finally { _open.Remove(v); }
                }
                case TypeKind.Map:
                {
                    if (!Open(v)) return JsonValue.Create("…");
                    try
                    {
                        var obj = new JsonObject();
                        var rest = Read(v, V.EnumerateMap(v, info), e =>
                        {
                            var me = (MapEntry)e!;
                            var key = KeyText(me.Key);
                            if (obj.ContainsKey(key)) return false;
                            obj[key] = Encode(me.Value, depth + 1);
                            return true;
                        }, out var failed);
                        if (failed != null)
                        {
                            var error = Encode(new RqlError(failed.Code, failed.Message), depth + 1);
                            if (obj.Count == 0) return error;
                            obj["…"] = error;
                        }
                        else if (rest != null) obj["…"] = JsonValue.Create("+" + rest);
                        return obj;
                    }
                    finally { _open.Remove(v); }
                }
                case TypeKind.Struct:
                {
                    if (depth > 2) return JsonValue.Create("…");
                    var obj = new JsonObject();
                    foreach (var m in info.ImplicitMembers)
                    {
                        object? mv;
                        try { mv = m.Getter(v); } catch (Exception ex) { mv = new RqlError("getter-threw", ex.Message); }
                        obj[m.Name] = EncodeMember(m, mv, depth + 1);
                    }
                    return obj;
                }
                case TypeKind.Object:
                    return Whole(v, info, depth);
                default:
                    return JsonValue.Create(V.ScalarText(v) ?? Convert.ToString(v, CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// Identity-less, nameless objects (settings blocks, inventory slots) are value-like: encode their
        /// members inline; nested objects become summaries and collections only report their size.
        /// </summary>
        private JsonObject Whole(object o, TypeInfo info, int depth)
        {
            // A display member only shapes summaries; whole values (expand > 0) write plain objects out in full.
            if (info.IdMember != null || (info.DisplayMember != null && _expand == 0) || depth > Math.Max(1, _expand)) return Summary(o, info);
            if (_expand == 0) return Members(o, info, depth); // one level below the item: nothing multiplies
            // Objects that refer to each other multiply per level: one inside itself, and any past the limit, is a summary.
            if (_whole >= MaxWhole || !_inside.Add(o)) return Summary(o, info);
            _whole++;
            try { return Members(o, info, depth); }
            finally { _inside.Remove(o); }
        }

        /// <summary>Objects written out in full for one presented item (spec §6).</summary>
        private const int MaxWhole = 2_000;

        private int _whole;

        /// <summary>The objects being written out, by identity.</summary>
        private readonly HashSet<object> _inside = new HashSet<object>(RefEq.Instance);

        private JsonObject Members(object o, TypeInfo info, int depth)
        {
            var obj = new JsonObject();
            foreach (var m in info.ImplicitMembers)
            {
                object? mv;
                try { mv = m.Getter(o); } catch (Exception ex) { mv = new RqlError("getter-threw", ex.Message); }
                if (mv != null && !(mv is string) && !(mv is RqlError) && !(mv is Missing) && m.Conversion == null
                    && _x.Types.Info(mv.GetType()) is var mi && mi.WriteConversion == null && (!mi.IsContent || mi.IsList || mi.IsMap))
                {
                    if ((mi.IsList || mi.IsMap) && depth < _expand)
                    {
                        obj[m.Name] = Encode(mv, depth + 1);
                        continue;
                    }
                    if (mi.IsList || mi.IsMap)
                    {
                        obj[m.Name] = JsonValue.Create(TypeModel.FriendlyName(mv.GetType()) + "[" + SizeText(mv) + "]");
                        continue;
                    }
                    if (mi.IsObject && !mi.IsReflection) { obj[m.Name] = Whole(mv, mi, depth + 1); continue; }
                }
                obj[m.Name] = EncodeMember(m, mv, depth + 1);
            }
            return obj;
        }

        // ------------------------------------------------------------ converters and content (spec §6, §13)

        /// <summary>A member of a value shown in full: by the member's own converter, unless an adapter answers for its value.</summary>
        private JsonNode? EncodeMember(MemberAccessor m, object? v, int depth)
        {
            if (m.Conversion == null || v == null || V.IsAbsent(v) || _x.Types.IsDead(v)) return Encode(v, depth);
            var info = _x.Types.Info(v.GetType());
            if (info.IdentityAdapters.Length > 0 || info.LivenessAdapters.Length > 0) return Encode(v, depth);
            foreach (var a in info.EncodeAdapters)
                if (a.Encode(v, new EncodeContext(_encode, _summary, depth)) is JsonNode n) return n;
            return Converted(m.Conversion, v, depth);
        }

        private JsonNode? Converted(JsonConversion conversion, object v, int depth)
        {
            try { return Json(conversion.Write(_x.Types, v), depth, cutMaps: false); }
            // An entry's name is never wrong.
            catch (RqlException ex) { return v is Enum ? JsonValue.Create(v.ToString()) : Encode(new RqlError(ex.Code, ex.Message), depth + 1); }
        }

        /// <summary>The content of a value (<see cref="Content"/>); false: a JSON list or map, encoded as such.</summary>
        private bool ContentOf(object v, int depth, out JsonNode? content)
        {
            content = null;
            try
            {
                if (Content.TextOf(v, _x.MaxOutputBytes) is string text) content = JsonValue.Create(text);
                else if (Content.TryJson(v, out var json)) content = Json(json, depth, cutMaps: true);
                else if (Content.Elements(v, _x.MaxListItems, out int length) is Array part)
                {
                    var list = new JsonArray();
                    foreach (var e in part) list.Add(Encode(e, depth + 1));
                    if (length > part.Length) list.Add(JsonValue.Create("…+" + (length - part.Length).ToString(CultureInfo.InvariantCulture)));
                    content = list;
                }
                else return false;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { content = Encode(new RqlError("getter-threw", ex.Message), depth + 1); } // a disposed document
            return true;
        }

        /// <summary>JSON within the limits of an encoded value.</summary>
        private JsonNode? Json(JsonElement e, int depth, bool cutMaps, int nested = 0)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    if (nested >= Compiler.MaxCompareDepth || ++_values > MaxValues) return JsonValue.Create("…");
                    var obj = new JsonObject();
                    int rest = 0;
                    foreach (var p in e.EnumerateObject())
                    {
                        if (cutMaps && obj.Count >= _x.MaxListItems && !obj.ContainsKey(p.Name)) { rest++; continue; }
                        obj[p.Name] = Json(p.Value, depth, cutMaps, nested + 1);
                    }
                    if (rest > 0) obj["…"] = JsonValue.Create("+" + rest.ToString(CultureInfo.InvariantCulture));
                    return obj;
                }
                case JsonValueKind.Array:
                {
                    if (nested >= Compiler.MaxCompareDepth || ++_values > MaxValues) return JsonValue.Create("…");
                    var list = new JsonArray();
                    int length = e.GetArrayLength();
                    foreach (var item in e.EnumerateArray())
                    {
                        if (list.Count >= _x.MaxListItems) break;
                        list.Add(Json(item, depth, cutMaps, nested + 1));
                    }
                    if (length > list.Count) list.Add(JsonValue.Create("…+" + (length - list.Count).ToString(CultureInfo.InvariantCulture)));
                    return list;
                }
                case JsonValueKind.String: return JsonValue.Create(e.GetString());
                case JsonValueKind.Number:
                    // A number no double holds ("1e999") is shown as its text.
                    return e.TryGetDouble(out var d) && !double.IsInfinity(d) ? JsonNode.Parse(e.GetRawText()) : JsonValue.Create(e.GetRawText());
                case JsonValueKind.True: return JsonValue.Create(true);
                case JsonValueKind.False: return JsonValue.Create(false);
                default: return null;
            }
        }

        /// <summary>
        /// A presented value written by its converter or shown as its content: a list by its elements, anything else as one value;
        /// null: not such a value (an adapter encodes it, a JSON list).
        /// </summary>
        public QueryResult? Presented(object v, TypeInfo info)
        {
            foreach (var a in info.EncodeAdapters)
                if (a.Encode(v, new EncodeContext(_encode, _summary, 0)) != null) return null;
            _x.BeginOutput();
            if (info.WriteConversion != null) return Scalar(v is Enum ? Encode(v) : Json(info.WriteConversion.Write(_x.Types, v), 0, cutMaps: false));
            if (Content.TryJson(v, out var json))
                return json.ValueKind == JsonValueKind.Array ? Sequence(json.EnumerateArray().Select(e => (object)e).ToList()) : Scalar(Json(json, 0, cutMaps: true));
            if (Content.Elements(v, int.MaxValue, out _) is Array all && !info.IsTextBuffer) return Sequence(all);
            return info.IsTextBuffer ? Scalar(Encode(v)) : null;
        }

        private static QueryResult Scalar(JsonNode? value) => new QueryResult { Ok = true, Kind = ResultKind.Scalar, HasValue = true, Value = value };

        /// <summary>The size of a collection that is not written out: its own count, else counted as far as this result may.</summary>
        private string SizeText(object v)
        {
            if (V.KnownCount(v) is int known) return known.ToString(CultureInfo.InvariantCulture);
            return Read(v, V.Enumerate(v), _ => false, out var failed) ?? (failed != null ? "?" : "0");
        }

        private string KeyText(object? key)
        {
            try
            {
                // As the key's own converter writes it, where that is a text or a number.
                if (key != null && !(key is string) && _x.Types.Info(key.GetType()).WriteConversion is JsonConversion c)
                {
                    var json = Converted(c, key, 1);
                    if (json is JsonValue v && v.GetValueKind() == JsonValueKind.String) return v.GetValue<string>();
                    if (json is JsonValue n && n.GetValueKind() == JsonValueKind.Number) return n.ToJsonString();
                    if (json != null && !(key is Enum)) return TypeModel.FriendlyName(key.GetType()); // no text: never its own members'
                }
                return Compiler.ToText(key);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return TypeModel.FriendlyName(key!.GetType()); }
        }

        public JsonObject Summary(object o, TypeInfo info)
        {
            var obj = new JsonObject { ["$ref"] = _x.Engine.RefOf(o) };
            if (info.DisplayMember != null)
            {
                try
                {
                    if (info.DisplayMember.Getter(o) is string name) obj["name"] = name;
                }
                catch { /* summaries never fail */ }
            }
            return obj;
        }

        internal static JsonNode Number(double d)
        {
            if (Math.Abs(d) < 9007199254740992d && Math.Floor(d) == d) return JsonValue.Create((long)d);
            if (double.IsNaN(d) || double.IsInfinity(d)) return JsonValue.Create(V.FormatNumber(d));
            // Raw number text, so the output does not depend on the runtime's double formatting (Mono prints 17 digits).
            return JsonNode.Parse(V.FormatNumber(d))!;
        }
    }
}
