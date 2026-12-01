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
        /// Levels of nested lists / maps / plain objects / structs a result writes out (<see cref="RqlEngine.Present"/>) while it
        /// is within its budget; 0 = query output (compact).
        /// </summary>
        private readonly int _expand;

        /// <summary>The levels of a result past its budget (spec §6 "Results").</summary>
        private const int TightExpand = 3;

        /// <summary>The struct levels of query output and of a result past its budget.</summary>
        private const int TightStructs = 2;

        private bool IsResult => _expand > 0;

        /// <summary>Whether the result still fits its budget: past it (and in queries) depth and lists are limited.</summary>
        private bool _full;

        /// <summary>The text written for the result so far, roughly, and where its current item began.</summary>
        private long _size, _itemStart;

        /// <summary>What becomes of the containers written only because the result was within its budget, once it is not.</summary>
        private readonly Dictionary<JsonNode, Func<JsonNode?>> _cuts = new Dictionary<JsonNode, Func<JsonNode?>>();

        private int Levels => _full ? _expand : Math.Min(_expand, TightExpand);

        public Encoder(Exec x, int expand = 0, bool forKeys = false)
        {
            _x = x;
            _forKeys = forKeys;
            _expand = expand;
            _full = expand > 0;
            // An adapter may write out a collection itself, whose elements may be new wrappers of it on every read: no identity ends that.
            _encode = (v, depth) => depth > Compiler.MaxCompareDepth || Spent() ? Cut() : Encode(v, depth);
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
                int places = _fit.Places.Count;
                var enc = new JsonNode?[row.Length];
                var sizes = new long[row.Length];
                long size = columns.Length, limit = ValueBytes;
                for (int i = 0; i < row.Length; i++)
                {
                    sizes[i] = Fit.Size(enc[i] = Encode(row[i]));
                    size += Math.Min(sizes[i], limit);
                }
                if (size > _x.MaxOutputBytes && r.Rows.Count == 0 && row.Length > 1)
                {
                    // The first row, which is always shown: its cells share the output.
                    limit = Math.Min(limit, Fit.Level(sizes.Select(s => Math.Min(s, ValueBytes)), Math.Max(Fit.Least, _x.MaxOutputBytes)));
                    _shared = true;
                }
                for (int i = 0; i < row.Length; i++) bytes += Bounded(enc[i], sizes[i], limit, columns[i], out enc[i]);
                bytes += columns.Length;
                if (bytes > _x.MaxOutputBytes && r.Rows.Count > 0)
                {
                    _fit.Forget(places);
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
            return Shortened(r, receipt);
        }

        public QueryResult Items(List<object?> items, Type? declared = null)
        {
            var r = new QueryResult { Ok = true, Kind = ResultKind.Items, Items = new List<JsonNode?>() };
            long bytes = 0;
            foreach (var it in items)
            {
                if (Fits(r, it, ref bytes, declared)) continue;
                ItemsTruncated(r, items.Count.ToString(CultureInfo.InvariantCulture));
                break;
            }
            return Shortened(r);
        }

        /// <summary>What shortened the result's values.</summary>
        private readonly Fit _fit = new Fit();

        /// <summary>The cells of the first row had less than a value may have.</summary>
        private bool _shared;

        private long ValueBytes => IsResult ? Math.Max(_x.MaxValueBytes, _x.Engine.Defaults.MaxFullResultBytes) : _x.MaxValueBytes;

        /// <summary>The value within its size (spec §6 "Size of a value"), which is returned.</summary>
        private long Bounded(JsonNode? n, string place, out JsonNode? bounded) => Bounded(n, Fit.Size(n), ValueBytes, place, out bounded);

        private long Bounded(JsonNode? n, long size, long limit, string place, out JsonNode? bounded)
        {
            bounded = n;
            if (size <= limit) return size;
            bounded = _fit.Shorten(n!, limit, place);
            return Fit.Size(bounded);
        }

        /// <summary>Says where values of the result were shortened.</summary>
        private QueryResult Shortened(QueryResult r, string? receipt = null)
        {
            if (_fit.Places.Count == 0) return r;
            const int longest = 80; // of a place: names may be long
            var at = string.Join(", ", _fit.Places.Take(3).Select(p => p.Length == 0 ? "the value itself" : p.Length > longest ? p.Substring(0, longest - (char.IsHighSurrogate(p[longest - 1]) ? 1 : 0)) + "…" : p))
                     + (_fit.Places.Count > 3 ? $" and {_fit.Places.Count - 3} more" : "");
            var first = _fit.Places[0].Length > longest ? "" : _fit.Places[0];
            string hint;
            if (receipt != null) hint = "the receipt is shortened, not the change: do not repeat it; query the value to read it whole";
            else
            {
                var reference = IsResult && r.Items is { Count: 1 } one && one[0] is JsonObject o && o["$ref"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
                var parts = (first.Length == 0 ? "" : $" | get {first}") + " | skip N | first M";
                hint = (IsResult && reference == null ? "read the rest by path with a query where the value can be reached" : $"read the rest in parts: {(reference == null ? "…" : $"ref({AgentFormat.Quote(reference)})")}{parts}")
                    + ", a text by substring(text, start, length)"
                    + (!IsResult && _x.Engine.Defaults.BudgetsAdjustable ? "; or raise budgets.maxOutputBytes" : "");
            }
            r.Diagnostics.Add(Diagnostic.Warning("output-truncated", $"a value is limited to {ValueBytes} bytes{(_shared ? $" and the cells of a row to {_x.MaxOutputBytes} together" : "")}; what is left out is counted (…+N) at {at}", hint));
            return r;
        }

        /// <summary>A scalar result.</summary>
        public QueryResult Scalar(object? value) => Scalar(Encode(value));

        /// <summary>Encodes an item into the result unless it passes the byte budget (the first one always fits).</summary>
        private bool Fits(QueryResult r, object? item, ref long bytes, Type? declared)
        {
            int places = _fit.Places.Count;
            var n = Encode(item, 0, declared);
            if (!_full && _cuts.Count > 0)
            {
                // Past the budget: what was written beyond the limits is taken back, once, everywhere.
                bytes = 0;
                for (int i = 0; i < r.Items!.Count; i++) bytes += Fit.Size(r.Items[i] = Tighten(r.Items[i]));
                n = Tighten(n);
                _cuts.Clear();
            }
            bytes += Bounded(n, "", out n);
            if (bytes > _x.MaxOutputBytes && r.Items!.Count > 0)
            {
                _fit.Forget(places);
                return false;
            }
            r.Items!.Add(n);
            return true;
        }

        /// <summary>The node within the limits of a result past its budget.</summary>
        private JsonNode? Tighten(JsonNode? n)
        {
            if (n == null || n is JsonValue) return n;
            if (_cuts.TryGetValue(n, out var cut))
            {
                var replaced = cut();
                if (!ReferenceEquals(replaced, n)) return replaced;
            }
            if (n is JsonArray a)
            {
                for (int i = 0; i < a.Count; i++)
                {
                    var kept = Tighten(a[i]);
                    if (!ReferenceEquals(kept, a[i])) a[i] = kept;
                }
            }
            else if (n is JsonObject o)
            {
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    var kept = Tighten(o[key]);
                    if (!ReferenceEquals(kept, o[key])) o[key] = kept;
                }
            }
            return n;
        }

        /// <summary>Counts text the result gains.</summary>
        private void Charge(long size)
        {
            if (!IsResult) return;
            _size += size;
            if (_full && _size > _x.Engine.Defaults.MaxFullResultBytes) _full = false;
        }

        private JsonNode? Charged(JsonNode? n)
        {
            if (IsResult)
                Charge(n == null ? 5 : n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s.Length + 3 : 8) : n.ToJsonString().Length + 1);
            return n;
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
        public QueryResult Sequence(object list, Type? declared = null)
        {
            var r = new QueryResult { Ok = true, Kind = ResultKind.Items, Items = new List<JsonNode?>() };
            _x.BeginOutput();
            long bytes = 0, read = 0;
            bool cut = false;
            int? known = V.KnownCount(list);
            var element = ElementOf(_x.Types.Info(list.GetType()), declared);
            // A stored list is copied, so a getter that changes it while it is encoded does not matter.
            var elements = TypeModel.Get(list.GetType()).IsStored ? V.Iterate(list).ToList() : V.Iterate(list);
            try
            {
                foreach (var it in elements)
                {
                    read++;
                    if (cut || Fits(r, it, ref bytes, element)) continue;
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
            return Shortened(r);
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

        /// <summary>The text of JSON written for one item, which names and texts may make long without any of its lists being.</summary>
        private long _json;

        private bool Spent() => ++_values > MaxValues || PastItem;

        private JsonNode? Cut() => Charged(JsonValue.Create("…"));

        /// <summary>Whether a collection of which so many are written takes one more.</summary>
        private bool Room(int taken) => taken < _x.MaxListItems || _full;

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
                if (Room(taken))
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

        /// <param name="declared">The type of the place the value is in (a member, an element, what a method returns); null: not known.</param>
        public JsonNode? Encode(object? v, int depth = 0, Type? declared = null)
        {
            if (depth == 0)
            {
                _x.BeginOutput();
                _values = _whole = 0;
                _json = 0;
                _itemStart = _size;
            }
            // A type nested in itself (N<T> whose Next is an N<(T, T)>) has names that double per level.
            if ((v != null && Describe.TooLong(v.GetType())) || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) return Charged(JsonValue.Create("…"));
            if (v != null && _x.Types.IsDead(v)) return Charged(null); // final guard: destroyed objects encode as null
            if (v != null && (_x.Types.Caps & AdapterCaps.Encode) != 0 && Adapted(v, _x.Types.Info(v.GetType()), depth) is JsonNode adapted) return Charged(adapted);
            return TryScalar(v, out var scalar) ? Charged(scalar) : Composite(v!, depth, declared);
        }

        /// <summary>The JSON of a value without parts.</summary>
        private bool TryScalar(object? v, out JsonNode? node)
        {
            node = null;
            switch (v)
            {
                case null:
                case Missing _:
                case Unknown _:
                    return true;
                case RqlError e:
                    if (e.Detail != null && _x.CellErrors.Count < 3)
                    {
                        var text = e.Code + ": " + e.Detail;
                        if (!_x.CellErrors.Contains(text)) _x.CellErrors.Add(text);
                    }
                    node = new JsonObject { ["$error"] = e.Code };
                    return true;
                case bool b:
                    node = JsonValue.Create(b);
                    return true;
                case string s:
                    node = JsonValue.Create(s);
                    return true;
                case char c:
                    node = JsonValue.Create(c.ToString());
                    return true;
                case double d:
                    node = Number(d);
                    return true;
                case Enum en:
                    if (_x.Types.Info(en.GetType()).WriteConversion != null) return false;
                    node = JsonValue.Create(EnumNames.Text(en));
                    return true;
            }
            node = NumberNode(v);
            return node != null;
        }

        /// <summary>A number as it is shown (spec §6), an integer beyond 2^53 by its own value; null for other values.</summary>
        internal static JsonNode? NumberNode(object v) => v switch
        {
            decimal m => JsonValue.Create(m),
            float f => Number(double.Parse(V.FormatNumber(f), CultureInfo.InvariantCulture)),
            _ when V.Exact(v) is BigInteger exact => JsonNode.Parse(exact.ToString(CultureInfo.InvariantCulture)),
            _ => V.TryNumber(v, out var d) ? Number(d) : null,
        };

        private JsonNode? Composite(object v, int depth, Type? declared)
        {
            switch (v)
            {
                case RowValue row:
                {
                    var o = new JsonObject();
                    for (int i = 0; i < row.Columns.Length; i++) o[row.Columns[i]] = Encode(row.Values[i], depth + 1);
                    return o;
                }
                case MapEntry me:
                    return new JsonObject { ["key"] = Encode(me.Key, depth + 1), ["value"] = Encode(me.Value, depth + 1) };
            }
            var info = _x.Types.Info(v.GetType());
            if (info.WriteConversion != null) return Converted(info.WriteConversion, v, depth);
            if (info.IsContent && ContentOf(v, depth, out var content)) return content;
            if (info.IsReflection) return Charged(JsonValue.Create(v is Type type ? type.FullName ?? type.Name : v is Delegate d ? Delegates.Text(d) : v.ToString()));
            if (info.Kind != TypeKind.Scalar && info.Kind != TypeKind.Enum && Spent()) return Cut();
            switch (info.Kind)
            {
                case TypeKind.List:
                {
                    if (!Open(v)) return Charged(JsonValue.Create("…"));
                    try
                    {
                        Charge(2);
                        var arr = new JsonArray();
                        var element = ElementOf(info, declared);
                        var rest = Read(v, V.Iterate(v), el => { arr.Add(Encode(el, depth + 1, element)); return true; }, out var failed);
                        if (failed != null)
                        {
                            var error = Encode(new RqlError(failed.Code, failed.Message), depth + 1);
                            if (arr.Count == 0) return error;
                            arr.Add(error);
                        }
                        else if (rest != null) arr.Add(Charged(JsonValue.Create("…+" + rest)));
                        return Long(arr, failed != null || rest != null ? arr.Count - 1 : arr.Count, rest, failed != null);
                    }
                    finally { _open.Remove(v); }
                }
                case TypeKind.Map:
                {
                    if (!Open(v)) return Charged(JsonValue.Create("…"));
                    try
                    {
                        Charge(2);
                        var obj = new JsonObject();
                        var element = ElementOf(info, declared);
                        var rest = Read(v, V.EnumerateMap(v, info), e =>
                        {
                            var me = (MapEntry)e!;
                            var key = KeyText(me.Key);
                            if (obj.ContainsKey(key)) return false;
                            Charge(key.Length + 3);
                            obj[key] = Encode(me.Value, depth + 1, element);
                            return true;
                        }, out var failed);
                        if (failed != null)
                        {
                            var error = Encode(new RqlError(failed.Code, failed.Message), depth + 1);
                            if (obj.Count == 0) return error;
                            obj["…"] = error;
                        }
                        else if (rest != null) obj["…"] = Charged(JsonValue.Create("+" + rest));
                        return Long(obj, failed != null || rest != null ? obj.Count - 1 : obj.Count, rest, failed != null);
                    }
                    finally { _open.Remove(v); }
                }
                case TypeKind.Struct:
                {
                    if (info.InlineLength > 0) return Charged(JsonValue.Create(info.FriendlyName)); // a list this runtime cannot read
                    if (depth > (_full ? _expand : TightStructs)) return Charged(JsonValue.Create("…"));
                    Charge(2);
                    var obj = new JsonObject();
                    if (depth > TightStructs) _cuts[obj] = () => JsonValue.Create("…");
                    AddType(obj, info, declared);
                    foreach (var m in info.ImplicitMembers)
                    {
                        object? mv;
                        try { mv = m.Getter(v); } catch (Exception ex) { mv = new RqlError("getter-threw", ex.Message); }
                        Charge(m.Name.Length + 3);
                        obj[m.Name] = EncodeMember(m, mv, depth + 1);
                    }
                    return obj;
                }
                case TypeKind.Object:
                    return Whole(v, info, depth, declared);
                default:
                    return Charged(JsonValue.Create(V.ScalarText(v) ?? Convert.ToString(v, CultureInfo.InvariantCulture)));
            }
        }

        /// <summary>A result's item that is far past every budget: what it has left is "…" (strings are never cut).</summary>
        private bool PastItem => IsResult && _size - _itemStart > 4L * (_forKeys ? _x.Engine.Defaults.MaxFullResultBytes : _x.MaxOutputBytes);

        /// <summary>A list or map written out, noted when it has more elements than it may have past the budget.</summary>
        private JsonNode Long(JsonNode list, int elements, string? rest = null, bool failed = false)
        {
            if (elements > _x.MaxListItems) _cuts[list] = () => Shorten(list, elements, rest, failed);
            return list;
        }

        /// <summary>A list or map written out beyond the limit of elements, cut to it.</summary>
        private JsonNode Shorten(JsonNode list, int elements, string? rest, bool failed)
        {
            var more = More(rest, elements - _x.MaxListItems);
            if (list is JsonArray a)
            {
                for (int i = elements - 1; i >= _x.MaxListItems; i--) a.RemoveAt(i);
                if (failed) return a; // ends with its error
                if (rest != null) a.RemoveAt(a.Count - 1);
                a.Add(JsonValue.Create("…+" + more));
                return a;
            }
            var map = (JsonObject)list;
            foreach (var key in map.Select(kv => kv.Key).Skip(_x.MaxListItems).Take(elements - _x.MaxListItems).ToList()) map.Remove(key);
            if (!failed) map["…"] = JsonValue.Create("+" + more);
            return map;
        }

        private static string More(string? rest, int removed) =>
            rest == null ? removed.ToString(CultureInfo.InvariantCulture)
            : long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? (n + removed).ToString(CultureInfo.InvariantCulture) : rest;

        /// <summary>
        /// Queries: identity-less, nameless objects (settings blocks, inventory slots) are value-like and encode their members inline,
        /// with nested objects as summaries and collections as their size. Results: spec §6.
        /// </summary>
        private JsonObject Whole(object o, TypeInfo info, int depth, Type? declared)
        {
            if (_forKeys) return Reference(o, info);
            if (!IsResult)
                return info.IdMember != null || info.DisplayMember != null || depth > 1 ? Summary(o, info) : Members(o, info, depth);
            // A result shows data: only the host's own objects, and nested ones that ref() gives back, are references (spec §6 "Results").
            bool host = info.HasHostIdentity;
            // Objects that refer to each other multiply per level: one inside itself, and any past the limit, is a summary.
            if (depth > (host ? Math.Min(_expand, TightExpand) : Levels) || _whole >= MaxWhole || PastItem || _inside.Contains(o)) return Reference(o, info);
            // One with nothing else to show, too.
            bool resolves = info.IdMember != null ? host || info.ImplicitMembers.Count == 0 || Resolves(o, info) : info.IdentityAdapters.Length > 0 && Resolves(o, info);
            // One whose identity only its adapter knows shows its members as well, where they are not parts of another value.
            if (resolves && (host && info.IdMember == null ? depth > 0 && _hosts == 0 : host || depth > 0 || info.ImplicitMembers.Count == 0)) return Reference(o, info);
            _inside.Add(o);
            _whole++;
            bool full = _full;
            // What the host's objects hold can be queried: the limits of a query apply inside them.
            if (host)
            {
                _full = false;
                _hosts++;
            }
            try
            {
                var obj = Members(o, info, depth, resolves ? _x.Engine.RefOf(o) : null, declared);
                if (depth > TightExpand) _cuts[obj] = () => Summary(o, info);
                return obj;
            }
            finally
            {
                _inside.Remove(o);
                if (host) _hosts--;
                _full = full && _size <= _x.Engine.Defaults.MaxFullResultBytes;
            }
        }

        private JsonObject Reference(object o, TypeInfo info)
        {
            var summary = Summary(o, info);
            if (IsResult) Charged(summary);
            return summary;
        }

        private SourceWalk? _walk;

        private bool Resolves(object o, TypeInfo info) => _x.Engine.Resolves(o, info, _walk ??= new SourceWalk(_x));

        /// <summary>Objects written out in full for one presented item (spec §6).</summary>
        private const int MaxWhole = 2_000;

        private int _whole;

        /// <summary>The host's objects being written out.</summary>
        private int _hosts;

        /// <summary>The objects being written out, by identity.</summary>
        private readonly HashSet<object> _inside = new HashSet<object>(RefEq.Instance);

        /// <param name="reference">The object's own reference, shown first; null: none.</param>
        private JsonObject Members(object o, TypeInfo info, int depth, string? reference = null, Type? declared = null)
        {
            var obj = new JsonObject();
            if (reference != null) obj["$ref"] = Charged(JsonValue.Create(reference));
            else AddType(obj, info, declared);
            Charge(2);
            foreach (var m in info.ImplicitMembers)
            {
                object? mv;
                try { mv = m.Getter(o); } catch (Exception ex) { mv = new RqlError("getter-threw", ex.Message); }
                Charge(m.Name.Length + 3);
                if (mv != null && !(mv is string) && !(mv is RqlError) && !(mv is Missing) && m.Conversion == null && !Describe.TooLong(mv.GetType())
                    && _x.Types.Info(mv.GetType()) is var mi && mi.WriteConversion == null && (!mi.IsContent || mi.IsList || mi.IsMap))
                {
                    // As everywhere, the adapters of the value's type come first.
                    if ((_x.Types.Caps & AdapterCaps.Encode) != 0 && (mi.IsList || mi.IsMap || mi.IsObject) && Adapted(mv, mi, depth + 1) is JsonNode adapted)
                    {
                        obj[m.Name] = Charged(adapted);
                        continue;
                    }
                    if ((mi.IsList || mi.IsMap) && depth < Levels)
                    {
                        var part = Encode(mv, depth + 1, m.Type);
                        if (depth >= TightExpand && part != null && !(part is JsonValue))
                            _cuts[part] = () => JsonValue.Create(TypeModel.FriendlyName(mv.GetType()) + "[" + (V.KnownCount(mv)?.ToString(CultureInfo.InvariantCulture) ?? "?") + "]");
                        obj[m.Name] = part;
                        continue;
                    }
                    if (mi.IsList || mi.IsMap)
                    {
                        obj[m.Name] = Charged(JsonValue.Create(TypeModel.FriendlyName(mv.GetType()) + "[" + SizeText(mv) + "]"));
                        continue;
                    }
                    if (mi.IsObject && !mi.IsReflection) { obj[m.Name] = Whole(mv, mi, depth + 1, m.Type); continue; }
                }
                obj[m.Name] = EncodeMember(m, mv, depth + 1);
            }
            return obj;
        }

        /// <summary>The name a literal gives the type by where the place says another one (spec §6 "Results"): an interface, a base class, any value.</summary>
        private void AddType(JsonObject obj, TypeInfo info, Type? declared)
        {
            if (!IsResult || _forKeys || declared == null || declared == info.Type || Nullable.GetUnderlyingType(declared) == info.Type || info.HasHostIdentity) return;
            _typeNames ??= new Dictionary<(Type, Type), string?>();
            if (!_typeNames.TryGetValue((info.Type, declared), out var name)) _typeNames[(info.Type, declared)] = name = Coerce.NameIn(_x.Kernel, info.Type, declared);
            if (name == null) return;
            obj["$type"] = Charged(JsonValue.Create(name));
            Charge(8);
        }

        private Dictionary<(Type, Type), string?>? _typeNames;

        /// <summary>
        /// What the place of a list or map says of its elements or values: a list of a base type may hold a list of another one, and where any
        /// value is taken nothing is said of them.
        /// </summary>
        private Type? ElementOf(TypeInfo list, Type? declared)
        {
            if (!IsResult) return null;
            if (declared == null || declared == list.Type || !declared.IsAssignableFrom(list.Type)) return list.ElementType ?? typeof(object);
            return _x.Types.Info(Nullable.GetUnderlyingType(declared) ?? declared) is { } place && (place.IsList || place.IsMap) ? place.ElementType ?? typeof(object) : typeof(object);
        }

        /// <summary>Whether <paramref name="literal"/> is what a result shows of a member (spec §8): the same parts as far as it names them.</summary>
        public bool Shows(MemberAccessor m, object? value, object? literal)
        {
            var shown = EncodeMember(m, value, 1);
            var given = EncodeLiteral(literal);
            return Same(shown, given);
        }

        // A literal's objects are references whatever the result around them would show.
        private JsonNode? EncodeLiteral(object? v)
        {
            switch (v)
            {
                case ObjectValue o:
                    var obj = new JsonObject();
                    foreach (var kv in o) obj[kv.Key] = EncodeLiteral(kv.Value);
                    return obj;
                case List<object?> list:
                    var arr = new JsonArray();
                    foreach (var e in list) arr.Add(EncodeLiteral(e));
                    return arr;
                default:
                    return v != null && _x.Types.Info(v.GetType()) is { IsObject: true, IsReflection: false } info ? Summary(v, info) : Encode(v, 1);
            }
        }

        private static bool Same(JsonNode? shown, JsonNode? given)
        {
            if (shown == null || given == null) return shown == null && given == null;
            if (shown is JsonObject s && given is JsonObject g)
            {
                // The same object, however much of it is shown.
                if (s["$ref"] is JsonValue a && g["$ref"] is JsonValue b) return a.ToString() == ReferenceOf(b.ToString());
                return s.Count == g.Count && g.All(kv => s.TryGetPropertyValue(kv.Key, out var part) && Same(part, kv.Value));
            }
            if (shown is JsonArray x && given is JsonArray y) return x.Count == y.Count && x.Zip(y, (p, q) => Same(p, q)).All(same => same);
            if (shown is JsonValue v && given is JsonValue w)
            {
                // Whole numbers by every digit; fractions as they are written.
                if (v.GetValueKind() == JsonValueKind.Number && w.GetValueKind() == JsonValueKind.Number)
                {
                    string one = v.ToJsonString(), other = w.ToJsonString();
                    return one == other || ((one.IndexOfAny(Fraction) >= 0 || other.IndexOfAny(Fraction) >= 0) && double.TryParse(one, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                        && double.TryParse(other, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) && d == e);
                }
                return v.GetValueKind() == w.GetValueKind() && v.ToString() == w.ToString();
            }
            return false;
        }

        private static readonly char[] Fraction = { '.', 'e', 'E' };

        private static string ReferenceOf(string text) => Parsing.ReferenceText.TryParse(text, out var reference, out _) ? reference : text;

        // ------------------------------------------------------------ converters and content (spec §6, §13)

        /// <summary>A member of a value shown in full: by the member's own converter, unless an adapter answers for its value.</summary>
        private JsonNode? EncodeMember(MemberAccessor m, object? v, int depth)
        {
            if (m.Conversion == null || v == null || V.IsAbsent(v) || _x.Types.IsDead(v)) return Encode(v, depth, m.Type);
            var info = _x.Types.Info(v.GetType());
            if (info.IdentityAdapters.Length > 0 || info.LivenessAdapters.Length > 0) return Encode(v, depth);
            return Adapted(v, info, depth) ?? Converted(m.Conversion, v, depth);
        }

        /// <summary>What the type's adapters show; null: they all defer. One that fails shows its error, as a getter does.</summary>
        private JsonNode? Adapted(object v, TypeInfo info, int depth)
        {
            if (info.EncodeAdapters.Length == 0) return null;
            try { return AdapterText(v, info, depth); }
            catch (Exception ex) when (V.Host(ex))
            {
                TryScalar(new RqlError("getter-threw", ex.GetType().Name + ": " + ex.Message), out var error);
                return error;
            }
        }

        private JsonNode? AdapterText(object v, TypeInfo info, int depth)
        {
            if (info.EncodeAdapters.Length == 0) return null;
            var ctx = new EncodeContext(_encode, _summary, depth);
            foreach (var a in info.EncodeAdapters)
                if (a.Encode(v, ctx) is JsonNode n) return Own(n, depth);
            return null;
        }

        /// <summary>Levels of an adapter's JSON: what it encodes by the context is limited already.</summary>
        private const int MaxAdapterDepth = 2 * Compiler.MaxCompareDepth;

        /// <summary>An adapter's JSON as a part of the output: not too deep to be written, its numbers and keys valid, not a part of something else.</summary>
        private JsonNode? Own(JsonNode n, int depth)
        {
            try { if (!Valid(n, 0)) return Copy(n, 0); } // the adapter's own is not changed
            catch (ArgumentException) // it repeats a key
            {
                using var document = JsonDocument.Parse(n.ToJsonString());
                return Json(document.RootElement, depth, cutMaps: false);
            }
            return n.Parent == null ? n : n.DeepClone();
        }

        private static bool Valid(JsonNode n, int level) => n switch
        {
            JsonArray a => level <= MaxAdapterDepth && a.All(part => part == null || Valid(part, level + 1)),
            JsonObject o => level <= MaxAdapterDepth && o.All(kv => kv.Value == null || Valid(kv.Value, level + 1)),
            _ => NotFinite((JsonValue)n) == null,
        };

        private static JsonNode? Copy(JsonNode? n, int level)
        {
            if (n == null) return null;
            if (n is JsonValue v) return NotFinite(v) is double d ? Number(d) : v.DeepClone();
            if (level > MaxAdapterDepth) return JsonValue.Create("…");
            if (n is JsonArray a) return new JsonArray(a.Select(part => Copy(part, level + 1)).ToArray());
            var copy = new JsonObject();
            foreach (var kv in (JsonObject)n) copy[kv.Key] = Copy(kv.Value, level + 1);
            return copy;
        }

        // Such a number cannot be written.
        private static double? NotFinite(JsonValue v) =>
            v.TryGetValue<JsonElement>(out _) ? null : v.TryGetValue<double>(out var d) && (double.IsNaN(d) || double.IsInfinity(d)) ? d
            : v.TryGetValue<float>(out var f) && (float.IsNaN(f) || float.IsInfinity(f)) ? f : (double?)null;

        private JsonNode? Converted(JsonConversion conversion, object v, int depth)
        {
            try { return Json(conversion.Write(_x.Types, v), depth, cutMaps: false); }
            // An entry's name is never wrong.
            catch (RqlException ex) { return v is Enum e ? JsonValue.Create(EnumNames.Text(e)) : Encode(new RqlError(ex.Code, ex.Message), depth + 1); }
        }

        /// <summary>The content of a value (<see cref="Content"/>); false: a JSON list or map, encoded as such.</summary>
        private bool ContentOf(object v, int depth, out JsonNode? content)
        {
            content = null;
            try
            {
                if (Content.TextOf(v, (int)Math.Min(int.MaxValue, ValueBytes), out int length) is string text)
                {
                    content = Charged(JsonValue.Create(text));
                    // As many characters are longer than a value may be, so what is shown of them counts the others.
                    if (text.Length < length) _fit.Unread(content!, length - text.Length);
                }
                else if (Content.TryJson(v, out var json)) content = Json(json, depth, cutMaps: true);
                else if (Content.Elements(v, _full ? Math.Max(_x.MaxListItems, _x.Engine.Defaults.MaxFullResultBytes) : _x.MaxListItems, out length) is Array part)
                {
                    Charge(2);
                    var list = new JsonArray();
                    foreach (var e in part)
                    {
                        if (!Room(list.Count)) break;
                        list.Add(Encode(e, depth + 1));
                    }
                    content = Rest(list, length - list.Count);
                }
                else return false;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { content = Encode(new RqlError("getter-threw", ex.Message), depth + 1); } // a disposed document
            return true;
        }

        /// <summary>A list whose elements not written are known by their number.</summary>
        private JsonNode Rest(JsonArray list, int rest)
        {
            var more = rest > 0 ? rest.ToString(CultureInfo.InvariantCulture) : null;
            if (more != null) list.Add(Charged(JsonValue.Create("…+" + more)));
            return Long(list, more != null ? list.Count - 1 : list.Count, more);
        }

        /// <summary>JSON within the limits of an encoded value.</summary>
        private JsonNode? Json(JsonElement e, int depth, bool cutMaps, int nested = 0)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    if (nested >= Compiler.MaxCompareDepth || Spent()) return Cut();
                    Charge(2);
                    var obj = new JsonObject();
                    int rest = 0;
                    foreach (var p in e.EnumerateObject())
                    {
                        // What a converter writes is shown whole, as long as it is not longer than a whole result may be (spec §6).
                        if (!obj.ContainsKey(p.Name) && (cutMaps ? !Room(obj.Count) : _json > _x.MaxOutputBytes)) { rest++; continue; }
                        _json += p.Name.Length + 4;
                        Charge(p.Name.Length + 3);
                        obj[p.Name] = Json(p.Value, depth, cutMaps, nested + 1);
                    }
                    var more = rest > 0 ? rest.ToString(CultureInfo.InvariantCulture) : null;
                    if (more != null) obj["…"] = Charged(JsonValue.Create("+" + more));
                    return cutMaps ? Long(obj, more != null ? obj.Count - 1 : obj.Count, more) : obj;
                }
                case JsonValueKind.Array:
                {
                    if (nested >= Compiler.MaxCompareDepth || Spent()) return Cut();
                    Charge(2);
                    var list = new JsonArray();
                    int length = e.GetArrayLength();
                    foreach (var item in e.EnumerateArray())
                    {
                        if (!Room(list.Count)) break;
                        list.Add(Json(item, depth, cutMaps, nested + 1));
                    }
                    return Rest(list, length - list.Count);
                }
                case JsonValueKind.String:
                    var text = e.GetString()!;
                    _json += text.Length;
                    return Charged(JsonValue.Create(text));
                case JsonValueKind.Number:
                    // A number no double holds ("1e999") is shown as its text.
                    return Charged(e.TryGetDouble(out var d) && !double.IsInfinity(d) ? JsonNode.Parse(e.GetRawText()) : JsonValue.Create(e.GetRawText()));
                case JsonValueKind.True: return Charged(JsonValue.Create(true));
                case JsonValueKind.False: return Charged(JsonValue.Create(false));
                default: return Charged(null);
            }
        }

        /// <summary>
        /// A presented value written by its converter or shown as its content: a list by its elements, anything else as one value;
        /// null: not such a value (an adapter encodes it, a JSON list).
        /// </summary>
        public QueryResult? Presented(object v, TypeInfo info)
        {
            if (Adapted(v, info, 0) != null) return null;
            _x.BeginOutput();
            if (info.WriteConversion != null) return Scalar(v is Enum ? Encode(v) : Json(info.WriteConversion.Write(_x.Types, v), 0, cutMaps: false));
            if (Content.TryJson(v, out var json))
                return json.ValueKind == JsonValueKind.Array ? Sequence(json.EnumerateArray().Select(e => (object)e).ToList()) : Scalar(Json(json, 0, cutMaps: true));
            if (Content.Elements(v, int.MaxValue, out _) is Array all && !info.IsTextBuffer) return Sequence(all);
            return info.IsTextBuffer ? Scalar(Encode(v)) : null;
        }

        private QueryResult Scalar(JsonNode? value)
        {
            Bounded(_full || _cuts.Count == 0 ? value : Tighten(value), "", out value);
            return Shortened(new QueryResult { Ok = true, Kind = ResultKind.Scalar, HasValue = true, Value = value });
        }

        /// <summary>The size of a collection that is not written out: its own count, else counted as far as this result may.</summary>
        private string SizeText(object v)
        {
            if (V.KnownCount(v) is int known) return known.ToString(CultureInfo.InvariantCulture);
            return Read(v, V.Enumerate(v), _ => false, out var failed) ?? (failed != null ? "?" : "0");
        }

        internal string KeyText(object? key)
        {
            try
            {
                if (key != null && _x.Types.IsDead(key)) return "null"; // as it reads
                // As the key's own converter writes it, where that is a text or a number.
                if (key != null && !(key is string) && _x.Types.Info(key.GetType()).WriteConversion is JsonConversion c)
                {
                    var json = Converted(c, key, 1);
                    if (json is JsonValue v && v.GetValueKind() == JsonValueKind.String) return v.GetValue<string>();
                    if (json is JsonValue n && n.GetValueKind() == JsonValueKind.Number) return n.ToJsonString();
                    if (json != null && !(key is Enum)) return TypeModel.FriendlyName(key.GetType()); // no text: never its own members'
                }
                return key == null || TypeModel.IsScalarType(key.GetType()) ? Compiler.ToText(key) : CompositeKey(key);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return TypeModel.FriendlyName(key!.GetType()); }
        }

        /// <summary>
        /// A key that is no scalar, as a key of a literal names it (<see cref="Coerce.TryKey"/>): the text its adapter shows, an object's
        /// <c>$ref</c> (unless its own text says what it is), a struct's members as JSON.
        /// </summary>
        private string CompositeKey(object key)
        {
            var info = _x.Types.Info(key.GetType());
            var shown = AdapterText(key, info, 1);
            if (shown is JsonValue v) return v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
            if (shown != null) return (shown as JsonObject)?["$ref"] is JsonValue r ? r.ToString() : shown.ToJsonString(KeyJson);
            if (info.IsContent && Content.TextOf(key, _x.MaxOutputBytes, out int length) is string text) return text.Length < length ? text + "…" : text;
            if (info.IsObject && !info.IsReflection)
                return info.HasHostIdentity || info.IdMember != null || !HasOwnText(key.GetType()) ? _x.Engine.RefOf(key) : Compiler.ToText(key);
            if (info.IsStruct && (info.ImplicitMembers.Count > 0 || !HasOwnText(key.GetType()))) return _x.Keys.WholeKey(key);
            return Compiler.ToText(key);
        }

        // A record's is the compiler's: every member, those that are ignored too.
        private static bool HasOwnText(Type t) =>
            t.GetMethod("ToString", Type.EmptyTypes) is { } text && text.DeclaringType != typeof(object) && text.DeclaringType != typeof(ValueType)
            && !LoadedAttributes.Has<System.Runtime.CompilerServices.CompilerGeneratedAttribute>(text, inherit: false);

        /// <summary>
        /// Encodes keys (<see cref="Exec.Keys"/>): structs and lists whole, whatever the result around them has room for, so a key always
        /// has the same text; objects as references, so a key never reads into the graph.
        /// </summary>
        private readonly bool _forKeys;

        internal static Encoder ForKeys(Exec x) => new Encoder(x, RqlEngine.MaxPresentLevels, forKeys: true);

        private bool _inKey;

        private const int MaxKeysInKey = 3;

        private int _keysInKey;

        /// <summary>The JSON of a struct's members. One longer than a whole result is shortened to the limits of a query.</summary>
        private string WholeKey(object key)
        {
            // A key inside a key is a part of it: lists and maps that hold themselves are seen by one encoder.
            if (_inKey)
            {
                // Its quotes are escaped again at every level.
                if (_keysInKey == MaxKeysInKey) return "…";
                _keysInKey++;
                try
                {
                    var part = Encode(key, 1)!.ToJsonString(KeyJson);
                    return part.Length > _x.Engine.Defaults.MaxFullResultBytes ? "…" : part;
                }
                finally { _keysInKey--; }
            }
            _inKey = true;
            try
            {
                _size = _itemStart = _json = 0;
                _values = _whole = 0;
                _full = true;
                _cuts.Clear();
                var json = Encode(key, 1);
                return (_full ? json : Tighten(json))!.ToJsonString(KeyJson);
            }
            finally { _inKey = false; }
        }

        // Keys are read, not embedded in HTML.
        private static readonly JsonSerializerOptions KeyJson = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>The text of a map's key where no encoder is at hand.</summary>
        internal static string KeyOf(TypeModel model, object? key) =>
            key == null || TypeModel.IsScalarType(key.GetType()) || !(Exec.Running is Exec x) || !ReferenceEquals(x.Types, model) ? Compiler.ToText(key) : new Encoder(x).KeyText(key);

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
            if (Math.Abs(d) < V.MaxExactInteger && Math.Floor(d) == d) return JsonValue.Create((long)d);
            if (double.IsNaN(d) || double.IsInfinity(d)) return JsonValue.Create(V.FormatNumber(d));
            // Raw number text, so the output does not depend on the runtime's double formatting (Mono prints 17 digits).
            return JsonNode.Parse(V.FormatNumber(d))!;
        }
    }
}
