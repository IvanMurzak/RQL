using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Rql.Execution
{
    internal delegate object? Eval(Exec x);

    /// <summary>Compiles plan expressions into closures over <see cref="Exec"/> (spec §3–4).</summary>
    internal sealed class Compiler
    {
        private readonly Exec _x;

        public Compiler(Exec x) { _x = x; }

        /// <summary>Depth of has() arguments being compiled: their member sites are guards (spec §8).</summary>
        private int _guarded;

        /// <summary>Compiling set values / call arguments, where $count is defined (spec §3, §8).</summary>
        public bool MutationValues { get; set; }

        public static readonly string[] CoreFunctions =
        {
            "has", "is-null", "len", "lower", "upper", "abs", "round", "floor", "ceil", "sqrt", "pow", "min", "max", "coalesce", "if", "ref",
            "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "pi", "deg", "rad",
            "append", "insert", "remove-at", "without", "range",
            "replace", "replace-regex", "substring", "split", "trim", "pad",
            "contains", "starts-with", "ends-with", "matches",
            "length", "magnitude", "normalize", "distance", "dot", "lerp",
        };

        public static readonly string[] CoreMethods =
        {
            "any", "all", "count", "sum", "min", "max", "avg", "first", "keys", "values",
            "contains", "starts-with", "ends-with", "matches", "lower", "upper", "len",
            "replace", "replace-regex", "substring", "split", "trim", "pad",
            "length", "magnitude", "normalize", "distance", "dot", "lerp",
        };

        public Eval Compile(Expr e)
        {
            // Evaluation nests as deep as compilation, with smaller frames.
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new RqlException("invalid-plan", "the expression is nested too deep for the stack of this thread", e.Span);
            switch (e)
            {
                case LitExpr l:
                {
                    var v = l.Value;
                    return _ => v;
                }
                case ObjectExpr o:
                {
                    var keys = o.Entries.Select(kv => kv.Key).ToArray();
                    var values = o.Entries.Select(kv => Compile(kv.Value)).ToArray();
                    return x =>
                    {
                        var obj = new ObjectValue();
                        for (int i = 0; i < keys.Length; i++) obj[keys[i]] = Part(x, values[i](x));
                        return obj;
                    };
                }
                case ListExpr l:
                {
                    var items = l.Items.Select(Compile).ToArray();
                    return x =>
                    {
                        var list = new List<object?>(items.Length);
                        foreach (var i in items) list.Add(Part(x, i(x)));
                        return list;
                    };
                }
                case PathExpr p: return CompilePath(p);
                case OpExpr o: return CompileOp(o);
                case CallExpr c: return CompileCall(c);
                default: throw new RqlException("invalid-plan", "unknown expression node " + e.GetType().Name);
            }
        }

        // What a literal given to a host names, whatever the literal becomes.
        private static object? Part(Exec x, object? v) =>
            x.RefusesDead && v != null && x.Types.IsDead(v) ? throw new RqlException("stale-ref", x.DeadText(v)) : v;

        // ------------------------------------------------------------ paths

        private Eval CompilePath(PathExpr p)
        {
            Eval baseEval = p.On != null ? Compile(p.On) : (x => x.Current);
            bool relativeToItem = p.On == null;
            Eval cur = baseEval;
            for (int i = 0; i < p.Segments.Count; i++)
            {
                var seg = p.Segments[i];
                var prev = cur;
                bool first = i == 0 && relativeToItem;
                switch (seg.Kind)
                {
                    case SegmentKind.Member:
                    {
                        var site = new MemberSite(seg.Name!, p.Span) { Bare = first, Guarded = _guarded > 0 };
                        _x.Sites.Add(site);
                        if (first)
                        {
                            // Lexical scope chain: inside method arguments a bare name missing on the element
                            // resolves against the enclosing item(s) (spec §3).
                            cur = x =>
                            {
                                if (x.Outer.Count == 0) return Member(x, x.Current, site);
                                // An absent map key counts as missing here, so the name can still resolve on an enclosing item
                                // (spec §3); when no item has it, the element's own answer stands (null for an absent key).
                                x.KeyProbe++;
                                try
                                {
                                    var r = Member(x, x.Current, site);
                                    if (!(r is Missing)) return r;
                                    for (int k = x.Outer.Count - 1; k >= 0; k--)
                                    {
                                        var o = Member(x, x.Outer[k], site);
                                        if (!(o is Missing)) return o;
                                    }
                                }
                                finally { x.KeyProbe--; }
                                return x.KeyProbe > 0 ? Missing.Value : Member(x, x.Current, site);
                            };
                        }
                        else cur = x => Member(x, prev(x), site);
                        break;
                    }
                    case SegmentKind.Index:
                    {
                        long idx = seg.Index;
                        object key = (double)idx;
                        cur = x =>
                        {
                            var v = prev(x);
                            if (v != null && !V.IsAbsent(v) && !(v is string))
                            {
                                var info = x.Types.Info(v.GetType());
                                if (info.IsMap) return MapLookup(x, v, info, key, null);
                            }
                            return IndexAt(x, v, idx);
                        };
                        break;
                    }
                    case SegmentKind.Key:
                    {
                        var key = seg.Key;
                        var site = new MemberSite(key as string ?? "", p.Span);
                        cur = x => KeyAt(x, prev(x), key, site);
                        break;
                    }
                    case SegmentKind.Meta:
                        cur = CompileMeta(seg.Name!, prev, first);
                        break;
                }
            }
            if (relativeToItem && p.Segments.Count > 1 && p.Segments.All(s => s.Kind == SegmentKind.Member))
            {
                // After `select Owner.Label`, the path Owner.Label names that column (spec §3), not Owner on the row.
                var column = string.Join(".", p.Segments.Select(s => s.Name));
                var navigate = cur;
                string[]? seenColumns = null; // the rows of one stage share their column array: look the name up once
                int at = -1;
                return x =>
                {
                    if (x.Current is RowValue row)
                    {
                        if (!ReferenceEquals(row.Columns, seenColumns)) { seenColumns = row.Columns; at = row.IndexOf(column); }
                        if (at >= 0) return row.Values[at];
                    }
                    return navigate(x);
                };
            }
            return cur;
        }

        private Eval CompileMeta(string name, Eval prev, bool ofCurrentItem)
        {
            var inner = CompileMetaCore(name, prev, ofCurrentItem);
            if (!ofCurrentItem) return inner;
            // After `select`, a column literally named "$name" (e.g. select $path) shadows the meta member.
            var column = "$" + name;
            return x =>
            {
                if (x.Current is RowValue row)
                {
                    int i = row.IndexOf(column);
                    if (i >= 0) return row.Values[i];
                }
                return inner(x);
            };
        }

        private Eval CompileMetaCore(string name, Eval prev, bool ofCurrentItem)
        {
            switch (name)
            {
                case "type":
                    return x =>
                    {
                        var v = prev(x);
                        if (v == null) return null;
                        if (V.IsAbsent(v)) return v;
                        if (!ofCurrentItem && V.IsList(v)) return MapMeta(v, e => e == null ? null : x.Types.Info(e.GetType()).ShortName);
                        return x.Types.Info(v.GetType()).ShortName;
                    };
                case "ref":
                    return x =>
                    {
                        var v = prev(x);
                        if (v == null) return null;
                        if (V.IsAbsent(v)) return v;
                        if (v is RowValue rv) return rv.Columns.Length == 1 && rv.Values[0] != null && !V.IsAbsent(rv.Values[0]) && x.Types.Info(rv.Values[0]!.GetType()).IsObject ? x.Engine.RefOf(rv.Values[0]!) : (object)Missing.Value;
                        if (!ofCurrentItem && V.IsList(v)) return MapMeta(v, e => e != null && x.Types.Info(e.GetType()).IsObject ? x.Engine.RefOf(e) : (object)Missing.Value);
                        var info = x.Types.Info(v.GetType());
                        return info.IsObject ? x.Engine.RefOf(v) : (object)Missing.Value;
                    };
                case "path":
                    _x.TrackPaths = true;
                    if (!ofCurrentItem) return _ => Missing.Value;
                    return x => x.CurrentPath?.ToString() ?? (object)Missing.Value;
                case "index":
                    if (!ofCurrentItem) return _ => Missing.Value;
                    return x => (double)x.Index;
                case "count":
                    if (!ofCurrentItem) return _ => Missing.Value;
                    if (!MutationValues)
                        _x.Diagnostics.Add(Diagnostic.Warning("unknown-meta", "'$count' is only defined in a set value or call argument",
                            "it is the number of items entering the set / call stage, so $index / $count runs from 0 towards 1 there"));
                    return x => x.Count >= 0 ? (double)x.Count : (object)Missing.Value;
                case "depth":
                    if (!ofCurrentItem) return _ => Missing.Value;
                    return x => x.CurrentDepth >= 0 ? (double)x.CurrentDepth : (object)Missing.Value;
                default:
                    _x.Diagnostics.Add(Diagnostic.Warning("unknown-meta", $"unknown meta member '${name}'", "meta members: $type $ref $path $index $count $depth"));
                    return _ => Missing.Value;
            }
        }

        /// <summary>Meta members applied to a navigated list map over its elements (spec §3), skipping missing.</summary>
        private static object MapMeta(object list, Func<object?, object?> f)
        {
            var r = new List<object?>();
            foreach (var e in V.Iterate(list))
            {
                var v = f(e);
                if (!(v is Missing)) r.Add(v);
            }
            return r;
        }

        internal static object? Member(Exec x, object? v, MemberSite site)
        {
            if (v == null) return Missing.Value;
            if (V.IsAbsent(v)) return v;
            var type = v.GetType();
            var info = ReferenceEquals(type, site.CachedType) ? site.CachedInfo! : x.Types.Info(type);
            if (x.Types.LivenessOn && x.Types.IsDead(v, info)) return Missing.Value; // members of a destroyed object read like members of null
            MemberAccessor? m;
            if (ReferenceEquals(type, site.CachedType))
            {
                m = site.CachedMember;
            }
            else
            {
                if (info.IsList)
                {
                    if (string.Equals(site.Name, "Count", StringComparison.OrdinalIgnoreCase) || string.Equals(site.Name, "Length", StringComparison.OrdinalIgnoreCase))
                    {
                        site.Hits++;
                        return (double)(V.Count(v) ?? 0);
                    }
                    // Implicit map over elements, flattening one level (spec §3).
                    if (x.MapDepth >= MaxCompareDepth) return Missing.Value; // a list that holds itself
                    var list = new List<object?>();
                    x.MapDepth++;
                    try
                    {
                        foreach (var raw in V.Iterate(v))
                        {
                            x.Visit();
                            var r = Member(x, x.Types.Live(raw), site);
                            if (r is Missing) continue;
                            if (r != null && !(r is string) && V.IsList(r))
                            {
                                foreach (var inner in V.Iterate(r)) list.Add(inner);
                            }
                            else list.Add(r);
                        }
                    }
                    finally { x.MapDepth--; }
                    return list;
                }
                if (info.IsMap)
                {
                    if (string.Equals(site.Name, "Count", StringComparison.OrdinalIgnoreCase))
                    {
                        site.Hits++;
                        return (double)(V.Count(v) ?? 0);
                    }
                    return MapLookup(x, v, info, site.Name, site);
                }
                if (v is RowValue row)
                {
                    int ci = row.IndexOf(site.Name);
                    if (ci >= 0) { site.Hits++; return row.Values[ci]; }
                    // A group row's items (spec §5): a column of that name takes precedence.
                    if (row.Items != null && string.Equals(site.Name, Pipeline.GroupItems, StringComparison.OrdinalIgnoreCase)) { site.Hits++; return row.Items; }
                    // A single-column row stands for its value (`select A.B | get Item` style navigation).
                    if (row.Columns.Length == 1) return Member(x, row.Values[0], site);
                    site.Misses++;
                    site.RowColumns ??= row.Columns;
                    if (row.Group) site.GroupRows = true;
                    return Missing.Value;
                }
                m = info.Find(site.Name);
                if (m == null && v is MapEntry entry)
                {
                    // Entries expose key/value; any other member is looked up on the value (spec §4.4).
                    return Member(x, entry.Value, site);
                }
                if (m == null)
                {
                    site.Misses++;
                    if (site.MissTypes.Count < 8) site.MissTypes.Add(info);
                    return Missing.Value;
                }
                if (!m.CanRead) return WriteOnly(x, type, m, site);
                site.CachedType = type;
                site.CachedInfo = info;
                site.CachedMember = m;
            }
            site.Hits++;
            x.MembersRead++;
            try
            {
                return m!.Getter(v);
            }
            catch (Exception ex)
            {
                x.GetterThrew(m!.Name, ex);
                return new RqlError("getter-threw", ex.Message) { Thrown = V.Host(ex) ? ex : null };
            }
        }

        /// <summary>The value of a write-only member that is read by name (spec §3): an error, with one warning.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static RqlError WriteOnly(Exec x, Type type, MemberAccessor m, MemberSite site)
        {
            var text = $"member '{m.Name}' of {x.Types.NameOf(type)} is write-only: it can be set, never read";
            if (site.Refused?.Detail == text) return site.Refused;
            if (!site.Guarded) x.WarnOnce("writeonly-member", text, site.Span);
            return site.Refused = new RqlError("writeonly-member", text);
        }

        private static object? MapLookup(Exec x, object map, TypeInfo info, object? key, MemberSite? site) =>
            x.Types.Live(MapLookupRaw(x, map, info, key, site));

        private static object? MapLookupRaw(Exec x, object map, TypeInfo info, object? key, MemberSite? site)
        {
            if (!Coerce.FindKey(x, map, info, key, out var k))
            {
                if (site != null) site.Misses++;
                return Missing.Value;
            }
            x.MembersRead++;
            if (map is IDictionary d)
            {
                try { if (k != null && d.Contains(k)) { if (site != null) site.Hits++; return d[k]; } }
                catch (Exception ex) when (V.Host(ex)) { throw V.ReadFailed(map, ex); }
                // case-insensitive fallback for string keys
                if (k is string ks)
                {
                    foreach (var e in V.Entries(d))
                    {
                        if (e.Key is string s && string.Equals(s, ks, StringComparison.OrdinalIgnoreCase)) { if (site != null) site.Hits++; return e.Value; }
                    }
                }
                return AbsentKey(x);
            }
            foreach (var e in V.EnumerateMap(map, info))
            {
                var me = (MapEntry)e!;
                if (Equals(me.Key, k) || (me.Key is string s && k is string ks2 && string.Equals(s, ks2, StringComparison.OrdinalIgnoreCase)))
                {
                    if (site != null) site.Hits++;
                    return me.Value;
                }
            }
            return AbsentKey(x);
        }

        /// <summary>An absent map key reads as null (spec §3); inside has() it is missing, so has(M["k"]) tests the key.</summary>
        private static object? AbsentKey(Exec x) => x.KeyProbe > 0 ? Missing.Value : null;

        internal static bool TryCoerceKey(object? key, Type? keyType, out object? result, TypeModel model, bool convert = true)
        {
            result = key;
            if (keyType == null || key == null || keyType.IsInstanceOfType(key)) return true;
            keyType = Nullable.GetUnderlyingType(keyType) ?? keyType;
            // An integer by its own value (spec §1.1), from a number or the digits a map's keys are shown as.
            if (!keyType.IsEnum && (V.IsNumericType(keyType) || V.IsWideNumber(keyType)) && !V.IsHalf(keyType)
                && ((key as string ?? PlanCodec.DigitsOf(key)) is string digits ? V.TryDigits(digits, NumberStyles.AllowLeadingSign, out var parsed) ? parsed : (BigInteger?)null : V.Integer(key)) is BigInteger whole)
                return V.TryInteger(whole, keyType, out result);
            if (keyType.IsEnum && V.IsNumber(key))
            {
                if (model.Info(keyType).EntriesByText is { } shown && shown.TryGetValue(ToText(key), out result)) return true;
                return V.Integer(key) is BigInteger value && V.TryInteger(value, keyType, out result);
            }
            if (keyType == typeof(decimal) && PlanCodec.DigitsOf(key) is string written) return Coerce.FromDigits(written, keyType, out result, out _) == true;
            if (key is double d)
            {
                if (V.IsIntegral(keyType)) return false; // 1.5 is no key of an integer
                try { result = V.IsHalf(keyType) ? V.ToHalf(d) : Convert.ChangeType(d, keyType, CultureInfo.InvariantCulture); return true; }
                catch { return false; }
            }
            if (key is string s)
            {
                if (V.TextExample(keyType) != null) return V.TryText(s, keyType, out result);
                if (keyType == typeof(bool)) { result = s == "true"; return s == "true" || s == "false"; }
                if (keyType == typeof(char)) { result = s.Length == 1 ? s[0] : (object?)null; return s.Length == 1; }
                if (keyType.IsEnum && convert && model.Info(keyType).EntriesByText is { } entries && entries.TryGetValue(s, out result)) return true;
                if (keyType.IsEnum && EnumNames.Resolve(keyType, s, model.AliasesOf(keyType), out result, out _) == EnumNames.Outcome.Found) return true;
                if (keyType == typeof(decimal) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var money)) { result = money; return true; }
                if ((V.IsNumericType(keyType) || V.IsHalf(keyType)) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) && (Math.Floor(dv) == dv || !V.IsIntegral(keyType)))
                {
                    try { result = V.IsHalf(keyType) ? V.ToHalf(dv) : Convert.ChangeType(dv, keyType, CultureInfo.InvariantCulture); return true; } catch { return false; }
                }
                // The text a converter writes the key as.
                if (convert && model.Info(keyType).ReadConversion is JsonConversion c && !model.Info(keyType).IsExcluded) return c.TryRead(model, s, keyType, nullable: false, out result, out _) && result != null;
            }
            return false;
        }

        internal static object? IndexAt(Exec x, object? v, long idx) => x.Types.Live(IndexAtRaw(v, idx));

        private static object? IndexAtRaw(object? v, long idx)
        {
            if (v == null) return Missing.Value;
            if (V.IsAbsent(v)) return v;
            if (v is string) return Missing.Value;
            var info = TypeModel.Get(v.GetType());
            if (info.IsMap) return Missing.Value;
            if (!info.IsList) return Missing.Value;
            if (v is IList list)
            {
                try
                {
                    if (v is Array grid && !V.IsPlain(grid))
                    {
                        long row = idx < 0 ? grid.GetLength(0) + idx : idx;
                        return row >= 0 && row < grid.GetLength(0) ? V.RowAt(grid, (int)row) : Missing.Value;
                    }
                    long i = idx < 0 ? list.Count + idx : idx;
                    return i >= 0 && i < list.Count ? list[(int)i] : Missing.Value;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { throw V.ReadFailed(v, ex); }
            }
            if (idx < 0)
            {
                // From the end: it has to be read to its end, once (it may not be readable twice), keeping the last ones.
                var tail = new Queue<object?>();
                foreach (var e in V.Iterate(v))
                {
                    tail.Enqueue(e);
                    if (tail.Count > -idx) tail.Dequeue();
                }
                return tail.Count == -idx ? tail.Peek() : Missing.Value;
            }
            foreach (var e in V.Iterate(v)) if (idx-- == 0) return e;
            return Missing.Value;
        }

        private static object? KeyAt(Exec x, object? v, object? key, MemberSite site)
        {
            if (v == null) return Missing.Value;
            if (V.IsAbsent(v)) return v;
            var info = x.Types.Info(v.GetType());
            if (info.IsMap) return MapLookup(x, v, info, key, null);
            if (key is string s && !info.IsList)
            {
                var ms = new MemberSite(s, site.Span);
                return Member(x, v, ms);
            }
            if (key is double d && Math.Floor(d) == d) return IndexAt(x, v, (long)d);
            return Missing.Value;
        }

        // ------------------------------------------------------------ operators

        /// <summary>
        /// An expression in a predicate position (spec §1.2: where, and / or / not, the condition of if / ?:, method predicates):
        /// a boolean, null or an absent value (missing, unknown, error) passes through; any other value fails the query, because
        /// there is no implicit truthiness (`where sharedMaterial` would otherwise silently drop every item).
        /// </summary>
        public Eval CompileCondition(Expr e)
        {
            var ev = Compile(e);
            return x =>
            {
                var v = ev(x);
                if (v is bool) return v;
                if (v is RowValue row && row.Columns.Length == 1) v = row.Values[0]; // a one-column row stands for its value (spec §3)
                if (v == null || v is bool || V.IsAbsent(v)) return v;
                throw NotACondition(x, e, v);
            };
        }

        private static RqlException NotACondition(Exec x, Expr e, object v)
        {
            var text = PathText(e);
            var info = x.Types.Info(v.GetType());
            string what, example;
            if (V.IsString(v)) { what = "the string \"" + V.AsString(v) + "\""; example = (text ?? "Name") + " != \"\""; }
            else if (V.TryNumber(v, out var d)) { what = "the number " + V.FormatNumber(d); example = (text ?? "Count") + " != 0"; }
            else if (v is Enum entry) { var name = EnumNames.Text(entry); what = $"the {info.ShortName} value {name}"; example = (text ?? "Kind") + $" == \"{name}\""; }
            else if (info.IsList || info.IsMap) { what = info.IsList ? "a list" : "a map"; example = $"len({text ?? "Items"}) > 0"; }
            else { what = "a " + info.ShortName; example = (text ?? "Target") + " != null"; }
            var exists = text != null && !V.IsString(v) && !V.IsNumber(v) && !(v is Enum) ? $", or has({text}) to test that the member exists" : "";
            return new RqlException("type-mismatch", $"the condition {(text != null ? "'" + text + "' " : "")}is {what}, not a boolean", e.Span,
                $"a condition must be a boolean, e.g. {example}{exists}");
        }

        /// <summary>The text of a plain relative path (<c>Renderer.sharedMaterial</c>, <c>Tags[0]</c>), or null for other expressions.</summary>
        internal static string? PathText(Expr e)
        {
            if (!(e is PathExpr p) || p.On != null || p.Segments.Count == 0) return null;
            var sb = new System.Text.StringBuilder();
            foreach (var s in p.Segments)
            {
                if ((s.Kind == SegmentKind.Member || s.Kind == SegmentKind.Meta) && sb.Length > 0) sb.Append('.');
                sb.Append(s.ToString());
            }
            return sb.ToString();
        }

        private Eval CompileOp(OpExpr o)
        {
            Func<Expr, Eval> operand = o.Op == "and" || o.Op == "or" || o.Op == "not" ? CompileCondition : Compile;
            var a = operand(o.Args[0]);
            Eval? b = o.Args.Count > 1 ? operand(o.Args[1]) : null;
            switch (o.Op)
            {
                case "and":
                    return x =>
                    {
                        var l = Truth(a(x));
                        if (l == false) return V.False;
                        var r = Truth(b!(x));
                        if (r == false) return V.False;
                        return l == true && r == true ? V.True : Unknown.Value;
                    };
                case "or":
                    return x =>
                    {
                        var l = Truth(a(x));
                        if (l == true) return V.True;
                        var r = Truth(b!(x));
                        if (r == true) return V.True;
                        return l == false && r == false ? V.False : Unknown.Value;
                    };
                case "not":
                    return x =>
                    {
                        var t = Truth(a(x));
                        return t == null ? Unknown.Value : V.Bool(!t.Value);
                    };
                case "==": return x => Tri(Equal(x.Types, a(x), b!(x)));
                case "!=":
                    return x =>
                    {
                        var t = Equal(x.Types, a(x), b!(x));
                        return t == null ? Unknown.Value : V.Bool(!t.Value);
                    };
                case "<": return x => Ord(x.Types, a(x), b!(x), c => c < 0);
                case "<=": return x => Ord(x.Types, a(x), b!(x), c => c <= 0);
                case ">": return x => Ord(x.Types, a(x), b!(x), c => c > 0);
                case ">=": return x => Ord(x.Types, a(x), b!(x), c => c >= 0);
                case "contains": return x => Tri(Contains(x.Types, a(x), b!(x)));
                case "starts-with": return x => Tri(StringTest(a(x), b!(x), (s, t) => s.StartsWith(t, StringComparison.OrdinalIgnoreCase)));
                case "ends-with": return x => Tri(StringTest(a(x), b!(x), (s, t) => s.EndsWith(t, StringComparison.OrdinalIgnoreCase)));
                case "matches":
                    CheckLiteralRegex(o.Args[1]);
                    return x =>
                    {
                        var r = Tri(Matches(x, a(x), b!(x)));
                        x.CheckTime(); // the per-match regex timeout alone does not bound the whole query
                        return r;
                    };
                case "in": return x => Tri(In(x.Types, a(x), b!(x)));
                case "is":
                {
                    var site = o.Args[1] is LitExpr tl && tl.Value is string tn ? new IsSite(tn, o.Span) : null;
                    if (site != null) _x.IsSites.Add(site);
                    return x =>
                    {
                        var v = a(x);
                        var r = IsType(x, v, b!(x));
                        if (site != null && r != null)
                        {
                            site.Evaluated++;
                            if (r == true) site.Matched++;
                            else if (v != null && site.Seen.Count < 6) site.Seen.Add(x.Types.Info(v.GetType()));
                        }
                        return Tri(r);
                    };
                }
                case "neg": return x => Arith(x.Types, "neg", a(x), 0d);
                case "+":
                case "-":
                case "*":
                case "/":
                case "%":
                {
                    var op = o.Op;
                    return x => Arith(x.Types, op, a(x), b!(x));
                }
                case "index":
                    return x =>
                    {
                        var v = a(x);
                        var k = b!(x);
                        if (V.IsAbsent(k)) return k;
                        if (v == null) return Missing.Value;
                        if (V.IsAbsent(v)) return v;
                        var info = x.Types.Info(v.GetType());
                        if (info.IsMap) return MapLookup(x, v, info, k is double || k is string || info.KeyType?.IsInstanceOfType(k) == true ? k : ToText(k), null);
                        if (V.TryNumber(k, out var d) && Math.Floor(d) == d) return IndexAt(x, v, (long)d);
                        if (k is string s) return Member(x, v, new MemberSite(s, null));
                        return Missing.Value;
                    };
                default:
                    throw new RqlException("invalid-plan", $"unknown operator '{o.Op}'");
            }
        }

        internal static bool? Truth(object? v) => v switch
        {
            bool b => b,
            null => false,
            _ => null,
        };

        private static object Tri(bool? b) => b == null ? Unknown.Value : V.Bool(b.Value);

        /// <summary>Equality per spec §4.1 (adapters per §13); null = unknown.</summary>
        internal static bool? Equal(TypeModel? model, object? a, object? b) => Equal(model, model?.ReadKernel, a, b);

        internal static bool? Equal(RqlKernel kernel, object? a, object? b) => Equal(kernel.Types, kernel, a, b);

        /// <summary>Nesting of lists compared by value (spec §4.1): deeper (or self-containing) lists compare as unknown.</summary>
        internal const int MaxCompareDepth = 32;

        // JSON by its content (spec §6): a text, number, bool or null as that, objects and lists as JSON. Asked where two values are not comparable.
        private static bool? JsonEqual(TypeModel? model, RqlKernel? kernel, object? a, object? b, int depth, bool? otherwise)
        {
            if (!Content.IsJsonValue(a) && !Content.IsJsonValue(b)) return otherwise;
            bool pa = Content.TryPlain(a, out var x), pb = Content.TryPlain(b, out var y);
            if (pa || pb) return Equal(model, kernel, pa ? x : a, pb ? y : b, depth);
            return Content.IsJsonValue(a) && Content.IsJsonValue(b) ? Content.Same(a!, b!) : otherwise;
        }

        private static bool? Equal(TypeModel? model, RqlKernel? kernel, object? a, object? b, int depth = 0)
        {
            if (V.IsAbsent(a) || V.IsAbsent(b)) return null;
            if (a == null) return b == null || JsonEqual(model, kernel, a, b, depth, false) == true;
            if (b == null) return JsonEqual(model, kernel, a, b, depth, false) == true;
            if (model != null && (model.Caps & AdapterCaps.Equality) != 0 && AdapterEqual(model, kernel!, a, b) is bool adapted) return adapted;
            if (V.TryNumber(a, out var da, out var sa))
            {
                if (V.TryNumber(b, out var db, out var sb))
                {
                    if (sa || sb) return (float)da == (float)db;
                    return da == db && V.ExactOrder(a, b, da) == 0;
                }
                if (b is Enum eb) return EnumEqual(model, eb, a);
                return JsonEqual(model, kernel, a, b, depth, null);
            }
            if (a is Enum ea) return EnumEqual(model, ea, b) ?? JsonEqual(model, kernel, a, b, depth, null);
            if (b is Enum eb2) return EnumEqual(model, eb2, a) ?? JsonEqual(model, kernel, a, b, depth, null);
            if (V.IsString(a)) return V.IsString(b) ? string.Equals(V.AsString(a), V.AsString(b), StringComparison.Ordinal) : TextEqual(b, V.AsString(a)) ?? JsonEqual(model, kernel, a, b, depth, null);
            if (a is bool ba) return b is bool bb ? ba == bb : JsonEqual(model, kernel, a, b, depth, null);
            var ta = a.GetType();
            bool la = V.IsList(a), lb = V.IsList(b);
            if (la && lb) return ListEqual(model, kernel, a, b, depth);
            var tb = b.GetType();
            if (ta == tb && TypeModel.IsScalarType(ta)) return V.ScalarEquals(a, b); // also classes: Uri, Version
            if (Content.IsJsonValue(a) || Content.IsJsonValue(b)) return JsonEqual(model, kernel, a, b, depth, null);
            if (V.IsString(b)) return TextEqual(a, V.AsString(b));
            if (ta.IsValueType || tb.IsValueType)
            {
                // Structs of one type compare member by member (spec §4.1).
                if (ta != tb) return null;
                var info = model?.Info(ta);
                return info != null && info.IsStruct ? StructEqual(model!, kernel, info, a, b, depth) : null;
            }
            if (la || lb || TypeModel.Get(ta).IsMap || TypeModel.Get(tb).IsMap) return null;
            return ReferenceEquals(a, b) || (ta == tb && model?.Info(ta).WriteConversion != null && V.OwnEquals(a, b)); // its members say nothing (§13)
        }

        /// <summary>A text scalar equals the text that stands for its value (spec §4.1); unknown for other values.</summary>
        private static bool? TextEqual(object v, string text) =>
            V.TextExample(v.GetType()) == null ? (bool?)null : V.TryTextFor(text, v, out var other) && V.ScalarEquals(v, other!);

        /// <summary>
        /// Two structs of one type compare member by member, recursively (spec §4.1): the members their encoding shows, without
        /// members of the struct's own type (derived values); false as soon as one differs, unknown when none differs but one is
        /// unknown. A struct without visible members uses its own equality.
        /// </summary>
        private static bool? StructEqual(TypeModel model, RqlKernel? kernel, TypeInfo info, object a, object b, int depth)
        {
            if (depth >= MaxCompareDepth || _structDepth >= MaxStructCompareDepth) return null;
            bool unknown = false;
            int compared = 0;
            _structDepth++;
            try
            {
                foreach (var m in info.ImplicitMembers)
                {
                    if ((Nullable.GetUnderlyingType(m.Type) ?? m.Type) == info.Type) continue;
                    compared++;
                    object? va, vb;
                    try
                    {
                        va = model.Live(m.Getter(a));
                        vb = model.Live(m.Getter(b));
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
                    var r = Equal(model, kernel, va, vb, depth + 1);
                    if (r == false) return false;
                    if (r == null) unknown = true;
                }
            }
            finally { _structDepth--; }
            if (compared == 0) return V.OwnEquals(a, b); // nothing visible to compare: the struct's own equality
            return unknown ? (bool?)null : true;
        }

        /// <summary>Struct nesting `==` looks into (spec §4.1): derived members of other struct types cannot branch without end.</summary>
        private const int MaxStructCompareDepth = 8;

        [ThreadStatic] private static int _structDepth;

        private const int MaxListsCompared = 100_000;

        [ThreadStatic] private static int _listsCompared;

        /// <summary>
        /// Lists compare by value (spec §4.1): the same length and pairwise equal elements; false as soon as a pair differs,
        /// unknown when no pair differs but one is unknown.
        /// </summary>
        private static bool? ListEqual(TypeModel? model, RqlKernel? kernel, object a, object b, int depth)
        {
            if (ReferenceEquals(a, b)) return true;
            if (depth >= MaxCompareDepth) return null; // a list nested this deep (or containing itself) is not compared
            bool unknown = false;
            // A query has its time; a host's own comparison has this many lists (new wrappers on every read double per level).
            if (Exec.Running == null)
            {
                if (depth == 0) _listsCompared = 0;
                if (++_listsCompared > MaxListsCompared) return null;
            }
            foreach (var (ea, eb, pair) in V.Zip(a, b))
            {
                if (!pair) return false; // of different length
                var r = Equal(model, kernel, model != null ? model.Live(ea) : ea, model != null ? model.Live(eb) : eb, depth + 1);
                if (r == false) return false;
                if (r == null) unknown = true;
            }
            return unknown ? (bool?)null : true;
        }

        // First adapter answer for the left operand, then for the right operand (spec §13); ordering is mirrored. An adapter
        // already running this operation for the type (it asked the kernel about its own type) is skipped.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool? AdapterEqual(TypeModel model, RqlKernel kernel, object a, object b)
        {
            for (int side = 0; side < 2; side++)
            {
                var (x, y) = side == 0 ? (a, b) : (b, a);
                var type = x.GetType();
                foreach (var ad in model.Info(type).EqualityAdapters)
                {
                    if (!RqlKernel.Enter(ad, type, RqlKernel.OpEqual)) continue;
                    try { var r = ad.AreEqual(x, y, kernel); if (r.HasValue) return r; }
                    finally { RqlKernel.Exit(); }
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int? AdapterCompare(TypeModel model, RqlKernel kernel, object a, object b)
        {
            for (int side = 0; side < 2; side++)
            {
                var (x, y) = side == 0 ? (a, b) : (b, a);
                var type = x.GetType();
                foreach (var ad in model.Info(type).OrderingAdapters)
                {
                    if (!RqlKernel.Enter(ad, type, RqlKernel.OpCompare)) continue;
                    try { var r = ad.Compare(x, y, kernel); if (r.HasValue) return side == 0 ? Math.Sign(r.Value) : -Math.Sign(r.Value); }
                    finally { RqlKernel.Exit(); }
                }
            }
            return null;
        }

        private static bool? EnumEqual(TypeModel? model, Enum e, object? other)
        {
            // The entry the string resolves to (spec §8 enum name resolution); unresolved or ambiguous is not equal.
            if (other is string s) return TryParseEnum(model, e.GetType(), s, out var ev) && e.Equals(ev);
            if (V.TryNumber(other, out var d))
            {
                // The number it is shown as (spec §13).
                if (model?.Info(e.GetType()).EntriesByText is { } entries && entries.TryGetValue(ToText(other), out var shown)) return e.Equals(shown);
                if (Convert.ToDouble(e, CultureInfo.InvariantCulture) != d) return false;
                return Math.Abs(d) < V.MaxExactInteger
                    || V.ExactOrder(NumberOf(e), other, d) == 0;
            }
            if (other is Enum o) return e.GetType() == o.GetType() && e.Equals(o);
            return null;
        }

        /// <summary>Ordering comparison; null = incomparable.</summary>
        internal static int? Compare(TypeModel? model, object? a, object? b) => Compare(model, model?.ReadKernel, a, b);

        internal static int? Compare(RqlKernel kernel, object? a, object? b) => Compare(kernel.Types, kernel, a, b);

        private static int? JsonCompare(TypeModel? model, RqlKernel? kernel, object? a, object? b)
        {
            bool pa = Content.TryPlain(a, out var x), pb = Content.TryPlain(b, out var y);
            return pa || pb ? Compare(model, kernel, pa ? x : a, pb ? y : b) : null;
        }

        private static int? Compare(TypeModel? model, RqlKernel? kernel, object? a, object? b)
        {
            if (a == null || b == null || V.IsAbsent(a) || V.IsAbsent(b)) return null;
            if (model != null && (model.Caps & AdapterCaps.Ordering) != 0 && AdapterCompare(model, kernel!, a, b) is int adapted) return adapted;
            if (V.TryNumber(a, out var da, out var sa))
            {
                if (V.TryNumber(b, out var db, out var sb))
                {
                    if (sa || sb) return ((float)da).CompareTo((float)db);
                    return da == db ? V.ExactOrder(a, b, da) : da.CompareTo(db);
                }
                if (b is Enum eb) return Compare(model, kernel, a, NumberOf(eb));
                return JsonCompare(model, kernel, a, b);
            }
            if (a is Enum ea)
            {
                if (b is Enum eb && eb.GetType() == ea.GetType()) return Compare(model, kernel, NumberOf(ea), NumberOf(eb));
                if (V.IsNumber(b)) return Compare(model, kernel, NumberOf(ea), b);
                if (b is string bs && TryParseEnum(model, ea.GetType(), bs, out var ev)) return Compare(model, kernel, NumberOf(ea), NumberOf((Enum)ev!));
                return JsonCompare(model, kernel, a, b);
            }
            if (b is Enum right)
            {
                if (a is string name && TryParseEnum(model, right.GetType(), name, out var left)) return Compare(model, kernel, left, right);
                return JsonCompare(model, kernel, a, b);
            }
            if (V.IsString(a) && V.IsString(b)) return Math.Sign(string.CompareOrdinal(V.AsString(a), V.AsString(b)));
            if (Content.IsJsonValue(a) || Content.IsJsonValue(b)) return JsonCompare(model, kernel, a, b);
            // A text scalar with the value a text stands for.
            if (V.IsString(b) && V.TextExample(a.GetType()) != null) { if (!V.TryTextFor(V.AsString(b), a, out b)) return null; }
            else if (V.IsString(a) && V.TextExample(b!.GetType()) != null && !V.TryTextFor(V.AsString(a), b, out a)) return null;
            if (a!.GetType() == b!.GetType() && a is IComparable c && TypeModel.IsScalarType(a.GetType())) return Math.Sign(c.CompareTo(b));
            return null;
        }

        private static object NumberOf(Enum e) => Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture);

        private static bool TryParseEnum(TypeModel? model, Type t, string s, out object? value)
        {
            if (model == null) return EnumNames.Resolve(t, s, null, out value, out _) == EnumNames.Outcome.Found;
            return (value = model.EnumText(t, s)) != null;
        }

        private static object Ord(TypeModel model, object? a, object? b, Func<int, bool> test)
        {
            var c = Compare(model, a, b);
            return c == null ? Unknown.Value : V.Bool(test(c.Value));
        }

        private static bool? Contains(TypeModel model, object? a, object? b)
        {
            if (V.IsAbsent(a) || V.IsAbsent(b) || a == null) return null;
            if (V.IsString(a)) return b != null && V.IsString(b) ? V.AsString(a).IndexOf(V.AsString(b), StringComparison.OrdinalIgnoreCase) >= 0 : (bool?)null;
            if (V.IsList(a))
            {
                var x = Exec.Running;
                foreach (var el in V.Iterate(a!))
                {
                    x?.ReadTick(); // long lists, searched once per item
                    if (Equal(model, model.Live(el), b) == true) return true;
                }
                return false;
            }
            var info = TypeModel.Get(a.GetType());
            if (info.IsMap)
            {
                var x = Exec.Running;
                foreach (var e in V.EnumerateMap(a, info))
                {
                    x?.ReadTick();
                    if (Equal(model, ((MapEntry)e!).Key, b) == true) return true;
                }
                return false;
            }
            return null;
        }

        private static bool? StringTest(object? a, object? b, Func<string, string, bool> test)
        {
            if (a == null || b == null || !V.IsString(a) || !V.IsString(b)) return null;
            return test(V.AsString(a), V.AsString(b));
        }

        // Compiled patterns, or the compile error message of an invalid one.
        private static readonly Dictionary<string, (Regex? re, string? error)> RegexCache = new Dictionary<string, (Regex?, string?)>();

        private static (Regex? re, string? error) GetRegex(string pattern)
        {
            lock (RegexCache)
            {
                if (RegexCache.TryGetValue(pattern, out var hit)) return hit;
                (Regex?, string?) made;
                try { made = (new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)), null); }
                catch (ArgumentException ex) { made = (null, ex.Message); }
                if (RegexCache.Count < 256) RegexCache[pattern] = made;
                return made;
            }
        }

        /// <summary>A literal pattern that does not compile fails the query before it runs (spec §4.1).</summary>
        private static void CheckLiteralRegex(Expr pattern)
        {
            if (pattern is LitExpr l && l.Value is string p && GetRegex(p).error is string error)
                throw new RqlException("invalid-regex", $"invalid regex \"{p}\": {error}", pattern.Span);
        }

        private static bool? Matches(Exec x, object? a, object? b)
        {
            if (a == null || b == null || !V.IsString(a) || !(b is string pattern)) return null;
            var (re, error) = GetRegex(pattern);
            if (re == null)
            {
                x.WarnOnce("invalid-regex", $"invalid regex \"{pattern}\": {error}; such values count as unknown", "invalid-regex");
                return null;
            }
            try { return re.IsMatch(V.AsString(a)); }
            catch (RegexMatchTimeoutException)
            {
                x.WarnOnce("timeout", $"regex \"{pattern}\" timed out on a value; such values count as unknown (simplify the pattern)", "regex-timeout");
                return null;
            }
        }

        private static bool? In(TypeModel model, object? a, object? b)
        {
            if (V.IsAbsent(a) || V.IsAbsent(b) || b == null) return null;
            if (!V.IsList(b)) return Equal(model, a, b);
            var x = Exec.Running;
            foreach (var el in V.Iterate(b))
            {
                x?.ReadTick();
                if (Equal(model, a, model.Live(el)) == true) return true;
            }
            return false;
        }

        private static bool? IsType(Exec x, object? a, object? b)
        {
            if (V.IsAbsent(a)) return null;
            if (a == null) return false;
            if (!(b is string name)) return null;
            return x.Types.Info(a.GetType()).IsA(name);
        }

        internal static object? Arith(TypeModel model, string op, object? a, object? b)
        {
            if (a is Missing || b is Missing) return Missing.Value;
            if (a is RqlError) return a;
            if (b is RqlError) return b;
            if (op == "+" && ((a != null && V.IsString(a)) || (b != null && V.IsString(b))))
                return ToText(a) + ToText(b);
            if (!V.TryNumber(a, out var x) || !V.TryNumber(b, out var y))
            {
                if ((model.Caps & AdapterCaps.Arithmetic) != 0 && StructArith(model, op, a, b) is object r) return r;
                if (!IsStruct(model, a) && !IsStruct(model, b) && ListArith(op, a, b) is object l) return l;
                return ArithMismatch(model, op, a, b, null);
            }
            switch (op)
            {
                case "neg": return -x;
                case "+": return x + y;
                case "-": return x - y;
                case "*": return x * y;
                case "/": return y == 0 ? new RqlError("div-by-zero") : (object)(x / y);
                case "%": return y == 0 ? new RqlError("div-by-zero") : (object)(x % y);
                default: return new RqlError("type-mismatch");
            }
        }

        private static RqlError ArithMismatch(TypeModel model, string op, object? a, object? b, string? why)
        {
            var message = $"cannot apply '{op}' to {V.Describe(a)} and {V.Describe(b)}";
            if (why == null)
            {
                // A struct without declared components: say why (spec §4.2), so `Scale * 1.5` is not a mystery.
                bool sa = IsStruct(model, a), sb = op != "neg" && IsStruct(model, b);
                if (sa && Components(model, a, out _) == null) why = $"{V.Describe(a)} has no component-wise arithmetic";
                else if (sb && Components(model, b, out _) == null) why = $"{V.Describe(b)} has no component-wise arithmetic";
            }
            return new RqlError("type-mismatch", why == null ? message : message + " (" + why + ")");
        }

        private static bool IsStruct(TypeModel model, object? v) => v != null && !V.IsAbsent(v) && model.Info(v.GetType()).IsStruct;

        /// <summary>The arithmetic components of a struct whose type adapter declares them (spec §4.2, §13), else null.</summary>
        internal static double[]? Components(TypeModel model, object? v, out RqlTypeAdapter? adapter)
        {
            adapter = null;
            if (!IsStruct(model, v)) return null;
            foreach (var ad in model.Info(v!.GetType()).ArithmeticAdapters)
            {
                var parts = ad.GetComponents(v);
                if (parts != null) { adapter = ad; return parts; }
            }
            return null;
        }

        /// <summary>A list of exactly <paramref name="width"/> numbers read as components (spec §4.2), else null.</summary>
        private static double[]? ListParts(object list, int width) => NumericList(list) is double[] parts && parts.Length == width ? parts : null;

        /// <summary>A value of <paramref name="like"/>'s struct type built from components through its adapter, or null (spec §4.2, §13).</summary>
        internal static object? BuildFromComponents(RqlTypeAdapter adapter, object like, double[] parts)
        {
            try { return adapter.MakeFromComponents(like.GetType(), parts); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        /// <summary>
        /// Component-wise arithmetic on structs whose adapter declares components (spec §4.2): v * n, n * v, v / n, v ± w,
        /// v * w, v / w (w of the same type, or a list of as many numbers), -v. Null when neither operand has components.
        /// </summary>
        private static object? StructArith(TypeModel model, string op, object? a, object? b)
        {
            var pa = Components(model, a, out var adA);
            RqlTypeAdapter? adB = null;
            var pb = op == "neg" ? null : Components(model, b, out adB);
            if (pa == null && pb == null) return null;
            if (op == "%") return ArithMismatch(model, op, a, b, "'%' is not component-wise");
            bool vectorLeft = pa != null;
            var adapter = vectorLeft ? adA! : adB!;
            var vector = vectorLeft ? a! : b!;
            var parts = vectorLeft ? pa! : pb!;
            double[] other;
            if (op == "neg")
            {
                other = parts;
                parts = new double[other.Length]; // -v = 0 - v
                op = "-";
            }
            else if (pa != null && pb != null)
            {
                if (a!.GetType() != b!.GetType() || pa.Length != pb.Length) return ArithMismatch(model, op, a, b, "different types");
                other = pb;
            }
            else
            {
                var operand = vectorLeft ? b : a;
                if (V.TryNumber(operand, out var n))
                {
                    // v * n, n * v and v / n scale; a number added to a vector, or divided by one, is not defined.
                    if (!(op == "*" || (op == "/" && vectorLeft)))
                        return ArithMismatch(model, op, a, b, op == "/"
                            ? "a number cannot be divided by a vector"
                            : $"add a value of the same type or a list of {parts.Length} numbers; multiply or divide by a number");
                    other = new double[parts.Length];
                    for (int i = 0; i < other.Length; i++) other[i] = n;
                }
                else if (operand == null || V.IsString(operand) || !V.IsList(operand)) return ArithMismatch(model, op, a, b, null);
                else if (ListParts(operand, parts.Length) is double[] lp) other = lp;
                else return ArithMismatch(model, op, a, b, $"the list must hold exactly {parts.Length} numbers, one per component");
                if (!vectorLeft) (parts, other) = (other, parts);
            }
            var result = new double[parts.Length];
            for (int i = 0; i < result.Length; i++)
            {
                double l = parts[i], r = other[i];
                switch (op)
                {
                    case "+": result[i] = l + r; break;
                    case "-": result[i] = l - r; break;
                    case "*": result[i] = l * r; break;
                    default:
                        if (r == 0) return new RqlError("div-by-zero");
                        result[i] = l / r;
                        break;
                }
            }
            return BuildFromComponents(adapter, vector, result) ?? ArithMismatch(model, op, a, b, $"cannot build {V.Describe(vector)} from components");
        }

        /// <summary>
        /// Vector functions (spec §4.3): length / magnitude, normalize, distance, dot, lerp over numeric lists and structs whose
        /// adapter declares components; <paramref name="receiver"/> is 1 for the method form (the vector is the first argument).
        /// </summary>
        private Eval CompileVectorFunction(CallExpr c, string name, IReadOnlyList<Expr> args, int receiver)
        {
            int n = name == "lerp" ? 3 : name == "distance" || name == "dot" ? 2 : 1;
            if (args.Count != n)
                throw new RqlException("arity", $"'{name}' takes {n - receiver} argument(s), got {args.Count - receiver}", c.Span,
                    "example: " + Vectors.Example(name, receiver == 1));
            var evals = args.Select(Compile).ToArray();
            return x =>
            {
                var vals = new object?[evals.Length];
                for (int i = 0; i < vals.Length; i++)
                {
                    vals[i] = evals[i](x);
                    if (vals[i] == null || V.IsAbsent(vals[i])) return vals[i];
                }
                return Vectors.Apply(x.Types, name, vals);
            };
        }

        /// <summary>The numbers of a list whose elements are all numbers (spec §4.2 numeric lists), else null.</summary>
        internal static double[]? NumericList(object? v)
        {
            if (!V.IsList(v)) return null;
            var parts = new List<double>();
            foreach (var e in V.Iterate(v!))
            {
                if (!V.TryNumber(e, out var d)) return null;
                parts.Add(d);
            }
            return parts.ToArray();
        }

        /// <summary>
        /// Arithmetic on numeric lists without a struct operand (spec §4.2): L * n, n * L, L / n, L ± M (same length), -L; a new
        /// list of numbers. Null when neither operand is a list; a type-mismatch with the reason for any other list operation.
        /// </summary>
        private static object? ListArith(string op, object? a, object? b)
        {
            bool la = V.IsList(a), lb = op != "neg" && V.IsList(b);
            if (!la && !lb) return null;
            string Mismatch(string why) => $"cannot apply '{(op == "neg" ? "-" : op)}' to {V.Describe(a)}{(op == "neg" ? "" : " and " + V.Describe(b))} ({why})";
            var pa = la ? NumericList(a) : null;
            var pb = lb ? NumericList(b) : null;
            if ((la && pa == null) || (lb && pb == null)) return new RqlError("type-mismatch", Mismatch("every list element must be a number"));
            if (op == "%") return new RqlError("type-mismatch", Mismatch("'%' is not a vector operation"));
            List<object?> result;
            if (op == "neg")
            {
                result = new List<object?>(pa!.Length);
                foreach (var x in pa) result.Add(-x);
            }
            else if (pa != null && pb != null)
            {
                if (op == "*" || op == "/") return new RqlError("type-mismatch", Mismatch("an element-wise product is not a vector operation; use dot(a, b)"));
                if (pa.Length != pb.Length) return new RqlError("type-mismatch", Mismatch($"the lists have {pa.Length} and {pb.Length} numbers"));
                result = new List<object?>(pa.Length);
                for (int i = 0; i < pa.Length; i++) result.Add(op == "+" ? pa[i] + pb[i] : pa[i] - pb[i]);
            }
            else
            {
                var list = pa ?? pb!;
                var operand = pa != null ? b : a;
                if (!V.TryNumber(operand, out var n))
                    return new RqlError("type-mismatch", Mismatch(operand == null ? "null is not a number" : $"a list combines with a number or a list of {list.Length} numbers"));
                if (!(op == "*" || (op == "/" && pa != null)))
                    return new RqlError("type-mismatch", Mismatch(op == "/" ? "a number cannot be divided by a list" : $"add a list of {list.Length} numbers; multiply or divide by a number"));
                if (op == "/" && n == 0) return new RqlError("div-by-zero");
                result = new List<object?>(list.Length);
                foreach (var x in list) result.Add(op == "*" ? x * n : x / n);
            }
            return result;
        }

        /// <summary>A text, number or bool as the text it is written as; null for other values.</summary>
        internal static string? ScalarKey(object? v) => v is string || v is bool || V.IsNumber(v) ? ToText(v) : null;

        internal static string ToText(object? v) => v switch
        {
            null => "",
            string s => s,
            char c => c.ToString(),
            bool b => b ? "true" : "false",
            _ when V.Exact(v) is BigInteger exact => exact.ToString(CultureInfo.InvariantCulture),
            decimal m when V.TryNumber(v, out var d) && !IsDouble(m, d) => m.ToString("G29", CultureInfo.InvariantCulture),
            _ when V.TryNumber(v, out var d) => V.FormatNumber(d),
            Enum e => EnumNames.Text(e),
            _ when V.ScalarText(v) is string text => text,
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
        };

        // Whether a decimal has no more digits than the double it computes as shows.
        private static bool IsDouble(decimal m, double d)
        {
            try { return new decimal(d) == m; }
            catch (OverflowException) { return false; }
        }

        // ------------------------------------------------------------ calls

        private Eval CompileCall(CallExpr c)
        {
            if (ExtensionName(c, _x.Engine.Functions) is string ext) return CompileExtension(ext, _x.Engine.Functions[ext], c.Args);
            if (c.On == null) return CompileFunction(c);
            return CompileMethod(c);
        }

        /// <summary>
        /// The registered extension function a call names, or null (spec §9). <c>ns.fn(x)</c> parses as method fn on path ns;
        /// a namespaced name may also arrive whole (QueryPlan).
        /// </summary>
        internal static string? ExtensionName(CallExpr c, IReadOnlyDictionary<string, Func<object?[], object?>> functions)
        {
            if (functions.Count == 0) return null;
            string? name = c.On == null ? (c.Name.IndexOf('.') >= 0 ? c.Name : null)
                : c.On is PathExpr p && p.On == null && p.Segments.Count > 0 && p.Segments.All(s => s.Kind == SegmentKind.Member)
                    ? string.Join(".", p.Segments.Select(s => s.Name)) + "." + c.Name
                    : null;
            return name != null && functions.ContainsKey(name) ? name : null;
        }

        private Eval CompileExtension(string name, Func<object?[], object?> fn, IReadOnlyList<Expr> argExprs)
        {
            var args = argExprs.Select(Compile).ToArray();
            return x =>
            {
                var vals = new object?[args.Length];
                for (int i = 0; i < args.Length; i++) vals[i] = args[i](x);
                try { return fn(vals); }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    var detail = $"{name}() threw {ex.GetType().Name}: {ex.Message}";
                    x.WarnOnce("function-threw", detail, "function-threw:" + name);
                    return new RqlError("function-threw", detail) { Thrown = ex };
                }
            };
        }

        /// <summary>
        /// The numbers of range(start, end[, step]) (spec §2, §4.3): start + k * step for k = 0 … count - 1, while below end (step
        /// above 0) or above it (step below 0). An error argument is returned; a non-number, a non-finite number or a zero step is
        /// a type-mismatch error value.
        /// </summary>
        internal static RqlError? RangeOf(object? a, object? b, object? c, out double start, out double step, out long count)
        {
            start = 0; step = 1; count = 0;
            double end = 0;
            if ((Arg(a, ref start) ?? Arg(b, ref end) ?? Arg(c, ref step)) is RqlError bad) return bad;
            if (step == 0) return new RqlError("type-mismatch", "range() step must not be 0");
            double n = Math.Ceiling((end - start) / step);
            count = n <= 0 ? 0 : n >= long.MaxValue ? long.MaxValue : (long)n;
            // end is excluded: rounding in (end - start) / step can count one number too many (range(0, 2.1, 0.3)).
            while (count > 0 && count < long.MaxValue && (step > 0 ? start + (count - 1) * step >= end : start + (count - 1) * step <= end)) count--;
            return null;

            static RqlError? Arg(object? v, ref double d)
            {
                if (v is RqlError e) return e;
                if (!V.TryNumber(v, out d)) return new RqlError("type-mismatch", $"range() expects numbers, got {V.Describe(v)}");
                return double.IsNaN(d) || double.IsInfinity(d) ? new RqlError("type-mismatch", $"range() expects finite numbers, got {V.FormatNumber(d)}") : null;
            }
        }

        private void Arity(CallExpr c, int min, int max)
        {
            if (c.Args.Count < min || c.Args.Count > max)
            {
                var expect = min == max ? min.ToString(CultureInfo.InvariantCulture) : $"{min}-{max}";
                throw new RqlException("arity", $"'{c.Name}' takes {expect} argument(s), got {c.Args.Count}", c.Span);
            }
        }

        private Eval CompileFunction(CallExpr c)
        {
            var name = c.Name.ToLowerInvariant();
            switch (name)
            {
                case "has":
                {
                    Arity(c, 1, 1);
                    Eval a;
                    _guarded++;
                    try { a = Compile(c.Args[0]); }
                    finally { _guarded--; }
                    return x =>
                    {
                        x.KeyProbe++;
                        try { return V.Bool(!(a(x) is Missing)); }
                        finally { x.KeyProbe--; }
                    };
                }
                case "is-null":
                {
                    Arity(c, 1, 1);
                    var a = Compile(c.Args[0]);
                    return x => Tri(Equal(x.Types, a(x), null));
                }
                case "len":
                {
                    Arity(c, 1, 1);
                    var a = Compile(c.Args[0]);
                    return x => Len(a(x));
                }
                case "lower":
                case "upper":
                {
                    Arity(c, 1, 1);
                    var a = Compile(c.Args[0]);
                    bool up = name == "upper";
                    return x => CaseOf(a(x), up);
                }
                case "length":
                case "magnitude":
                case "normalize":
                case "distance":
                case "dot":
                case "lerp":
                    return CompileVectorFunction(c, name, c.Args, 0);
                case "abs":
                case "floor":
                case "ceil":
                case "sqrt":
                case "sin":
                case "cos":
                case "tan":
                case "asin":
                case "acos":
                case "atan":
                case "deg":
                case "rad":
                {
                    Arity(c, 1, 1);
                    var a = Compile(c.Args[0]);
                    Func<double, double> f = name switch
                    {
                        "abs" => Math.Abs,
                        "floor" => Math.Floor,
                        "ceil" => Math.Ceiling,
                        "sqrt" => Math.Sqrt,
                        "sin" => v => Trig(Math.Sin(v)),
                        "cos" => v => Trig(Math.Cos(v)),
                        "tan" => v => Trig(Math.Tan(v)),
                        "asin" => v => TrigInverse(Math.Asin(v)),
                        "acos" => v => TrigInverse(Math.Acos(v)),
                        "atan" => v => TrigInverse(Math.Atan(v)),
                        // Multiply, then divide, so every runtime returns the same digits; degrees are rounded like trig
                        // results (60, not 59.99999999999999), radians are not (rad(180) is pi()).
                        "deg" => v => Trig(v * 180 / Math.PI),
                        _ => v => v * Math.PI / 180,
                    };
                    return x => Num(a(x), f);
                }
                case "pi":
                    Arity(c, 0, 0);
                    return _ => Math.PI;
                case "pow":
                case "atan2":
                case "min":
                case "max":
                {
                    if (name == "pow" || name == "atan2") Arity(c, 2, 2);
                    else Arity(c, 2, 64);
                    var args = c.Args.Select(Compile).ToArray();
                    Func<double, double, double> f = name switch
                    {
                        "pow" => Math.Pow,
                        "atan2" => (y, xv) => TrigInverse(Math.Atan2(y, xv)),
                        "min" => Math.Min,
                        _ => Math.Max,
                    };
                    return x =>
                    {
                        double acc = 0;
                        for (int i = 0; i < args.Length; i++)
                        {
                            var v = args[i](x);
                            if (v == null || V.IsAbsent(v)) return v;
                            if (!V.TryNumber(v, out var d)) return new RqlError("type-mismatch", $"{name}() expects numbers, got {V.Describe(v)}");
                            acc = i == 0 ? d : f(acc, d);
                        }
                        return acc;
                    };
                }
                case "round":
                {
                    Arity(c, 1, 2);
                    var a = Compile(c.Args[0]);
                    var digits = c.Args.Count > 1 ? Compile(c.Args[1]) : null;
                    return x =>
                    {
                        int dg = 0;
                        if (digits != null && V.TryNumber(digits(x), out var dd)) dg = Math.Max(0, Math.Min(15, (int)dd));
                        return Num(a(x), v => Math.Round(v, dg, MidpointRounding.AwayFromZero));
                    };
                }
                case "range":
                {
                    Arity(c, 2, 3);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        if (RangeOf(args[0](x), args[1](x), args.Length > 2 ? args[2](x) : 1d, out var start, out var step, out var count) is RqlError bad) return bad;
                        var list = new List<object?>();
                        for (long k = 0; k < count; k++)
                        {
                            x.Visit(); // a range is bounded by maxVisited like any stream (spec §2)
                            list.Add(start + k * step);
                        }
                        return list;
                    };
                }
                // List editing (spec §4.3): pure functions returning a new list; assign the result with `set`.
                case "append":
                {
                    Arity(c, 2, 64);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        var list = ListArg(x, args[0](x));
                        if (list == null) return new RqlError("type-mismatch", "append() expects a list first");
                        for (int i = 1; i < args.Length; i++) list.Add(args[i](x));
                        return list;
                    };
                }
                case "insert":
                {
                    Arity(c, 3, 3);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        var list = ListArg(x, args[0](x));
                        if (list == null) return new RqlError("type-mismatch", "insert() expects a list first");
                        if (ListIndex("insert", args[1](x), list.Count, inserting: true, out var i) is RqlError bad) return bad;
                        list.Insert(i, args[2](x));
                        return list;
                    };
                }
                case "remove-at":
                {
                    Arity(c, 2, 2);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        var list = ListArg(x, args[0](x));
                        if (list == null) return new RqlError("type-mismatch", "remove-at() expects a list first");
                        if (ListIndex("remove-at", args[1](x), list.Count, inserting: false, out var i) is RqlError bad) return bad;
                        list.RemoveAt(i);
                        return list;
                    };
                }
                case "without":
                {
                    Arity(c, 2, 2);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        var list = ListArg(x, args[0](x));
                        if (list == null) return new RqlError("type-mismatch", "without() expects a list first");
                        var drop = args[1](x);
                        list.RemoveAll(e => Equal(x.Types, e, drop) == true);
                        return list;
                    };
                }
                case "coalesce":
                {
                    Arity(c, 1, 16);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        foreach (var a in args)
                        {
                            var v = a(x);
                            if (v != null && !V.IsAbsent(v)) return v;
                        }
                        return null;
                    };
                }
                case "if":
                {
                    // Lazy: only the taken branch runs; a condition that is not true (false, null or unknown) takes the else branch.
                    Arity(c, 3, 3);
                    var cond = CompileCondition(c.Args[0]);
                    var then = Compile(c.Args[1]);
                    var otherwise = Compile(c.Args[2]);
                    return x => Truth(cond(x)) == true ? then(x) : otherwise(x);
                }
                case "ref":
                {
                    Arity(c, 1, 64);
                    var args = c.Args.Select(Compile).ToArray();
                    return x =>
                    {
                        var found = new List<object?>();
                        foreach (var a in args)
                        {
                            var v = a(x);
                            var refs = V.IsList(v) ? V.Iterate(v!) : new[] { v };
                            foreach (var r in refs)
                            {
                                if (!(r is string s)) return new RqlError("type-mismatch", "ref() expects reference strings");
                                var o = x.Engine.ResolveRef(s, out var err, x);
                                if (o == null)
                                {
                                    x.Diagnostics.Add(Diagnostic.Error("stale-ref", err!, x.Engine.RefHint(s)));
                                    return new RqlError("stale-ref", err);
                                }
                                found.Add(o);
                            }
                        }
                        return found.Count == 1 ? found[0] : found;
                    };
                }
                case "contains":
                case "starts-with":
                case "ends-with":
                case "matches":
                {
                    Arity(c, 2, 2);
                    return CompileOp(new OpExpr(name, c.Args) { Span = c.Span });
                }
                case "replace":
                case "replace-regex":
                case "substring":
                case "split":
                case "trim":
                case "pad":
                    return CompileStringFunction(c, name, c.Args, 0);
            }
            var known = CoreFunctions.Concat(_x.Engine.Functions.Keys);
            throw new RqlException("unknown-function", $"unknown function '{c.Name}'", c.Span, "functions: " + string.Join(" ", known) + "; collection methods: list.any(pred) list.count() ...");
        }

        /// <summary>
        /// String functions (spec §4.3), as functions (<c>replace(s, a, b)</c>) or methods on the string (<c>s.replace(a, b)</c>,
        /// <paramref name="receiver"/> = 1: the first argument is the receiver and the arity excludes it).
        /// </summary>
        private Eval CompileStringFunction(CallExpr c, string name, IReadOnlyList<Expr> argExprs, int receiver)
        {
            var (min, max) = name switch { "replace" => (3, 3), "replace-regex" => (3, 3), "substring" => (2, 3), "pad" => (2, 3), "split" => (2, 2), _ => (1, 1) };
            Arity(c, min - receiver, max - receiver);
            if (name == "replace-regex") CheckLiteralRegex(argExprs[1]);
            var args = argExprs.Select(Compile).ToArray();
            return x =>
            {
                var vals = new object?[args.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    vals[i] = args[i](x);
                    if (vals[i] == null || V.IsAbsent(vals[i])) return vals[i]; // null / missing / error propagate (first one)
                }
                var r = StringFunction(x, name, vals);
                if (name == "replace-regex") x.CheckTime();
                return r;
            };
        }

        private static readonly char[] TrimChars = { ' ', '\t', '\n', '\r', '\v', '\f' };

        /// <summary>The widest result <c>pad</c> builds (spec §4.3).</summary>
        public const int MaxPadWidth = 1024;

        private static object? StringFunction(Exec x, string name, object?[] vals)
        {
            if (name == "pad")
            {
                // A number pads its text form: pad(3, 2) → "03".
                var text = V.IsString(vals[0]) ? V.AsString(vals[0]!) : V.TryNumber(vals[0], out var num) ? V.FormatNumber(num) : null;
                if (text == null) return new RqlError("type-mismatch", $"pad() needs a string or a number, got {V.Describe(vals[0])}");
                if (!Integral(vals[1], out var width) || width < 0 || width > MaxPadWidth)
                    return new RqlError("type-mismatch", $"pad() width must be an integer from 0 to {MaxPadWidth}");
                var fill = vals.Length < 3 ? "0" : V.IsString(vals[2]) ? V.AsString(vals[2]!) : null;
                if (fill == null || fill.Length != 1) return new RqlError("type-mismatch", "pad() fill must be a one-character string");
                return text.PadLeft((int)width, fill[0]);
            }
            if (!V.IsString(vals[0])) return new RqlError("type-mismatch", $"{name}() needs a string, got {V.Describe(vals[0])}");
            var s = V.AsString(vals[0]!);
            switch (name)
            {
                case "trim":
                    return s.Trim(TrimChars);
                case "replace":
                case "split":
                {
                    if (!V.IsString(vals[1]) || (name == "replace" && !V.IsString(vals[2])))
                        return new RqlError("type-mismatch", $"{name}() needs string arguments");
                    var from = V.AsString(vals[1]!);
                    if (name == "split")
                    {
                        if (from.Length == 0) return new RqlError("type-mismatch", "split() needs a non-empty separator");
                        var parts = new List<object?>();
                        int start = 0, at;
                        while ((at = s.IndexOf(from, start, StringComparison.OrdinalIgnoreCase)) >= 0)
                        {
                            parts.Add(s.Substring(start, at - start));
                            start = at + from.Length;
                        }
                        parts.Add(s.Substring(start));
                        return parts;
                    }
                    if (from.Length == 0) return s;
                    var to = V.AsString(vals[2]!);
                    var sb = new System.Text.StringBuilder(s.Length);
                    int pos = 0, hit;
                    while ((hit = s.IndexOf(from, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
                    {
                        sb.Append(s, pos, hit - pos).Append(to);
                        pos = hit + from.Length;
                    }
                    return sb.Append(s, pos, s.Length - pos).ToString();
                }
                case "substring":
                {
                    long want = long.MaxValue;
                    if (!Integral(vals[1], out var start) || (vals.Length > 2 && !Integral(vals[2], out want)))
                        return new RqlError("type-mismatch", "substring() needs integral start and length");
                    if (want < 0) return new RqlError("type-mismatch", "substring() length must not be negative");
                    long len = s.Length;
                    if (start < 0) start += len;
                    start = Math.Max(0, Math.Min(len, start));
                    return s.Substring((int)start, (int)Math.Min(len - start, want));
                }
                default: // replace-regex
                {
                    if (!(vals[1] is string pattern) || !V.IsString(vals[2])) return new RqlError("type-mismatch", "replace-regex() needs string arguments");
                    var (re, error) = GetRegex(pattern);
                    if (re == null)
                    {
                        var detail = $"invalid regex \"{pattern}\": {error}";
                        x.WarnOnce("invalid-regex", detail, "invalid-regex");
                        return new RqlError("invalid-regex", detail);
                    }
                    var repl = V.AsString(vals[2]!);
                    try { return re.Replace(s, m => Expand(m, repl)); }
                    catch (RegexMatchTimeoutException)
                    {
                        var detail = $"regex \"{pattern}\" timed out on a value (simplify the pattern)";
                        x.WarnOnce("timeout", detail, "regex-timeout");
                        return new RqlError("timeout", detail);
                    }
                }
            }
        }

        /// <summary>Portable replacement text (spec §4.3): <c>$0</c>–<c>$9</c> insert a group (empty when absent), <c>$$</c> a dollar.</summary>
        private static string Expand(Match m, string repl)
        {
            if (repl.IndexOf('$') < 0) return repl;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < repl.Length; i++)
            {
                char ch = repl[i];
                if (ch == '$' && i + 1 < repl.Length)
                {
                    char next = repl[i + 1];
                    if (next == '$') { sb.Append('$'); i++; continue; }
                    if (next >= '0' && next <= '9')
                    {
                        int g = next - '0';
                        if (g < m.Groups.Count && m.Groups[g].Success) sb.Append(m.Groups[g].Value);
                        i++;
                        continue;
                    }
                }
                sb.Append(ch);
            }
            return sb.ToString();
        }

        private static bool Integral(object? v, out long n)
        {
            n = 0;
            if (!V.TryNumber(v, out var d) || double.IsNaN(d) || Math.Floor(d) != d || Math.Abs(d) > V.MaxExactInteger) return false; // positions beyond the text are clamped
            n = (long)d;
            return true;
        }

        private static object? Len(object? v)
        {
            if (v == null) return Missing.Value;
            if (V.IsAbsent(v)) return v;
            var n = V.Count(v);
            return n.HasValue && (V.IsString(v) || V.IsList(v) || TypeModel.Get(v.GetType()).IsMap) ? (double)n.Value : (object)Missing.Value;
        }

        private static object? CaseOf(object? v, bool upper)
        {
            if (v == null || V.IsAbsent(v)) return v;
            if (!V.IsString(v)) return new RqlError("type-mismatch");
            var s = V.AsString(v);
            return upper ? s.ToUpperInvariant() : s.ToLowerInvariant();
        }

        /// <summary>Trigonometric results are rounded to 12 decimal places (spec §4.3), so runtimes whose math libraries
        /// differ in the last bit return the same digits (and sin(pi()) is 0, never -0).</summary>
        internal static double Trig(double d) => Math.Round(d, 12, MidpointRounding.AwayFromZero) + 0d; // -0 + 0 is +0

        /// <summary>Inverse trigonometric results (radians) are rounded to 14 places, so deg() of them, rounded to 12, comes out
        /// clean: deg(atan2(1, 1)) is 45 (spec §4.3).</summary>
        internal static double TrigInverse(double d) => Math.Round(d, 14, MidpointRounding.AwayFromZero) + 0d;

        private static object? Num(object? v, Func<double, double> f)
        {
            if (v == null || V.IsAbsent(v)) return v;
            return V.TryNumber(v, out var d) ? f(d) : (object)new RqlError("type-mismatch");
        }

        private Eval CompileMethod(CallExpr c)
        {
            var on = Compile(c.On!);
            var name = c.Name.ToLowerInvariant();
            switch (name)
            {
                case "any":
                case "all":
                case "count":
                case "first":
                {
                    Arity(c, name == "all" ? 1 : 0, 1);
                    var pred = c.Args.Count > 0 ? CompileCondition(c.Args[0]) : null;
                    return x => Quantify(x, on(x), pred, name);
                }
                case "sum":
                case "min":
                case "max":
                case "avg":
                {
                    Arity(c, 0, 1);
                    var sel = c.Args.Count > 0 ? Compile(c.Args[0]) : null;
                    return x => Aggregate(x, on(x), sel, name);
                }
                case "keys":
                case "values":
                {
                    Arity(c, 0, 0);
                    bool keys = name == "keys";
                    return x =>
                    {
                        var v = on(x);
                        if (v == null || V.IsAbsent(v)) return Missing.Value;
                        var info = x.Types.Info(v.GetType());
                        if (!info.IsMap) return Missing.Value;
                        return V.EnumerateMap(v, info).Select(e => keys ? ((MapEntry)e!).Key : x.Types.Live(((MapEntry)e!).Value)).ToList();
                    };
                }
                case "contains":
                case "starts-with":
                case "ends-with":
                case "matches":
                    Arity(c, 1, 1);
                    return CompileOp(new OpExpr(name, new[] { c.On!, c.Args[0] }) { Span = c.Span });
                case "lower":
                case "upper":
                {
                    Arity(c, 0, 0);
                    bool up = name == "upper";
                    return x => CaseOf(on(x), up);
                }
                case "len":
                    Arity(c, 0, 0);
                    return x => Len(on(x));
                case "replace":
                case "replace-regex":
                case "substring":
                case "split":
                case "trim":
                case "pad":
                    return CompileStringFunction(c, name, new[] { c.On! }.Concat(c.Args).ToList(), 1);
                case "length":
                case "magnitude":
                case "normalize":
                case "distance":
                case "dot":
                case "lerp":
                    return CompileVectorFunction(c, name, new[] { c.On! }.Concat(c.Args).ToList(), 1);
            }
            throw new RqlException("unknown-function", $"unknown method '{c.Name}'", c.Span, "methods: " + string.Join(" ", CoreMethods));
        }

        private static IEnumerable<object?>? Elements(Exec x, object? v)
        {
            if (v == null || V.IsAbsent(v) || v is string) return null;
            var info = x.Types.Info(v.GetType());
            if (info.IsMap) return V.EnumerateMap(v, info);
            if (info.IsList) return x.Types.LivenessOn ? V.Iterate(v, info).Select(x.Types.Live) : V.Iterate(v, info);
            return null;
        }

        private static object? Quantify(Exec x, object? v, Eval? pred, string kind)
        {
            if (v is Missing || v is RqlError) return kind == "count" || kind == "first" ? Missing.Value : (object)Unknown.Value;
            var els = Elements(x, v);
            if (els == null)
            {
                if (v == null) return kind == "count" ? 0d : kind == "first" ? Missing.Value : (object)(kind == "all" ? V.True : V.False);
                // A single object behaves as a one-element collection.
                els = new[] { v };
            }
            var saved = x.Current;
            var savedPath = x.CurrentPath;
            var savedIndex = x.Index;
            var savedCount = x.Count;
            x.Count = -1; // $count is not defined in collection-method arguments (spec §3)
            x.Outer.Add(saved);
            try
            {
                double count = 0;
                bool sawUnknown = false;
                long i = 0;
                foreach (var el in els)
                {
                    x.Visit(); // collection-method elements count toward maxVisited/timeout (spec §10)
                    bool? t = true;
                    if (pred != null)
                    {
                        x.Current = el;
                        x.CurrentPath = null;
                        x.Index = i;
                        t = Truth(pred(x));
                    }
                    i++;
                    switch (kind)
                    {
                        case "any":
                            if (t == true) return V.True;
                            if (t == null) sawUnknown = true;
                            break;
                        case "all":
                            if (t == false) return V.False;
                            if (t == null) sawUnknown = true;
                            break;
                        case "first":
                            if (t == true) return el;
                            break;
                        default:
                            if (t == true) count++;
                            break;
                    }
                }
                switch (kind)
                {
                    case "any": return sawUnknown ? Unknown.Value : V.False;
                    case "all": return sawUnknown ? Unknown.Value : V.True;
                    case "first": return Missing.Value;
                    default: return count;
                }
            }
            finally
            {
                x.Outer.RemoveAt(x.Outer.Count - 1);
                x.Current = saved;
                x.CurrentPath = savedPath;
                x.Index = savedIndex;
                x.Count = savedCount;
            }
        }

        private static object? Aggregate(Exec x, object? v, Eval? sel, string kind)
        {
            if (v is Missing || v is RqlError) return v;
            var els = Elements(x, v);
            if (els == null) return v == null ? null : Missing.Value;
            var saved = x.Current;
            var savedPath = x.CurrentPath;
            var savedCount = x.Count;
            x.Count = -1; // $count is not defined in collection-method arguments (spec §3)
            x.Outer.Add(saved);
            try
            {
                var values = new List<object?>();
                foreach (var el in els)
                {
                    x.Visit();
                    object? val = el;
                    if (sel != null)
                    {
                        x.Current = el;
                        x.CurrentPath = null;
                        val = sel(x);
                    }
                    values.Add(val);
                }
                return Reduce(x, values, kind);
            }
            finally
            {
                x.Outer.RemoveAt(x.Outer.Count - 1);
                x.Current = saved;
                x.CurrentPath = savedPath;
                x.Count = savedCount;
            }
        }

        private static bool AdapterOrdered(TypeModel model, object val) =>
            (model.Caps & AdapterCaps.Ordering) != 0 && model.Info(val.GetType()).OrderingAdapters.Length > 0;

        /// <summary>
        /// Resolves an integral, possibly negative index (from the end) for insert (0..count, -1 appends) or element access
        /// (0..count-1); returns an error value when it is not an integer or out of range.
        /// </summary>
        private static RqlError? ListIndex(string fn, object? index, int count, bool inserting, out int i)
        {
            i = 0;
            if (!(index is double d) || Math.Floor(d) != d) return new RqlError("type-mismatch", fn + "() index must be an integer");
            int limit = inserting ? count + 1 : count;
            long r = d < 0 ? limit + (long)d : (long)d;
            if (r < 0 || r >= limit) return new RqlError("type-mismatch", $"{fn}() index {d} out of range (count {count})");
            i = (int)r;
            return null;
        }

        /// <summary>A fresh list copy of a list value (never the live collection), or null when the value is not a list.</summary>
        private static List<object?>? ListArg(Exec x, object? v)
        {
            if (v == null || V.IsAbsent(v) || !V.IsList(v)) return null;
            var copy = new List<object?>();
            foreach (var e in V.Iterate(v))
            {
                x.ReadTick();
                copy.Add(x.Types.Live(e));
            }
            return copy;
        }

        /// <summary>
        /// Aggregates values (spec §4.3): null / missing are skipped silently; any other value that cannot take part is
        /// skipped too and reported once per aggregate kind as a type-mismatch warning on <paramref name="x"/>.
        /// </summary>
        internal static object? Reduce(Exec x, IEnumerable<object?> values, string kind)
        {
            var model = x.Types;
            double sum = 0;
            int n = 0, ignored = 0;
            string? firstIgnored = null;
            object? best = null;
            foreach (var val in values)
            {
                if (val == null || val is Missing) continue; // error / unknown values are counted as ignored below
                bool used;
                if (kind == "min" || kind == "max")
                {
                    used = !V.IsAbsent(val) && (V.IsNumber(val) || V.IsString(val) || val is Enum || AdapterOrdered(model, val));
                    if (used && best == null) best = val;
                    else if (used)
                    {
                        var c = Compare(model, val, best);
                        if (c == null) used = false;
                        else if ((kind == "min" && c < 0) || (kind == "max" && c > 0)) best = val;
                    }
                }
                else
                {
                    used = V.TryNumber(val, out var d);
                    if (used) { sum += d; n++; }
                }
                if (!used && ignored++ == 0) firstIgnored = V.Describe(val);
            }
            if (ignored > 0)
            {
                var what = kind == "min" || kind == "max" ? "value(s) not comparable with the others" : "non-numeric value(s)";
                x.WarnOnce("type-mismatch", $"{kind} ignored {ignored} {what} (first: {firstIgnored})", "aggregate:" + kind);
            }
            switch (kind)
            {
                case "sum": return sum;
                case "avg": return n == 0 ? null : (object)(sum / n);
                default: return best;
            }
        }
    }

    /// <summary>Vector functions over numeric lists and component structs (spec §4.3); components combine in order, each operation rounded.</summary>
    internal static class Vectors
    {
        private sealed class Vec
        {
            public double[] Parts = Array.Empty<double>();
            public object Value = null!;
            public RqlTypeAdapter? Adapter;
        }

        internal static string Example(string name, bool method)
        {
            string rest = name == "lerp" ? "w, 0.5" : name == "distance" || name == "dot" ? "w" : "";
            return method ? $"v.{name}({rest})" : $"{name}(v{(rest.Length > 0 ? ", " + rest : "")})";
        }

        private static Vec? Of(TypeModel model, object v)
        {
            var parts = Compiler.Components(model, v, out var adapter);
            if (parts != null) return new Vec { Parts = parts, Value = v, Adapter = adapter };
            var list = Compiler.NumericList(v);
            return list != null ? new Vec { Parts = list, Value = v } : null;
        }

        private static RqlError NotVector(TypeModel model, string name, object? v) =>
            new RqlError("type-mismatch", $"{name}() takes a vector: a list of numbers or a struct with component-wise arithmetic, got {V.Describe(v)}"
                + (v != null && (V.IsString(v) || V.IsList(v) || model.Info(v.GetType()).IsMap) ? "; for the size of a string, list or map use len(…)" : ""));

        public static object? Apply(TypeModel model, string name, object?[] vals)
        {
            bool lerp = name == "lerp";
            double t = 0;
            bool tOk = lerp && V.TryNumber(vals[2], out t);
            if (lerp && V.TryNumber(vals[0], out var na) && V.TryNumber(vals[1], out var nb))
                return tOk ? Lerp1(na, nb, t) : BadT(vals[2]);
            var a = Of(model, vals[0]!);
            if (a == null) return NotVector(model, name, vals[0]);
            Vec? b = null;
            if (vals.Length > 1)
            {
                b = Of(model, vals[1]!);
                if (b == null) return NotVector(model, name, vals[1]);
                if (a.Adapter != null && b.Adapter != null && a.Value.GetType() != b.Value.GetType())
                    return new RqlError("type-mismatch", $"{name}() needs vectors of one type, got {V.Describe(a.Value)} and {V.Describe(b.Value)}");
                if (a.Parts.Length != b.Parts.Length)
                    return new RqlError("type-mismatch", $"{name}() needs vectors of the same width, got {a.Parts.Length} and {b.Parts.Length} components");
            }
            switch (name)
            {
                case "length":
                case "magnitude":
                    return Math.Sqrt(Dot(a.Parts, a.Parts));
                case "dot":
                    return Dot(a.Parts, b!.Parts);
                case "distance":
                {
                    double sum = 0;
                    for (int i = 0; i < a.Parts.Length; i++)
                    {
                        double d = a.Parts[i] - b!.Parts[i];
                        double sq = d * d;
                        sum += sq;
                    }
                    return Math.Sqrt(sum);
                }
                case "normalize":
                {
                    double len = Math.Sqrt(Dot(a.Parts, a.Parts));
                    if (len == 0) return Build(name, a, (double[])a.Parts.Clone()); // a zero vector stays zero (a new value)
                    var r = new double[a.Parts.Length];
                    for (int i = 0; i < r.Length; i++) r[i] = a.Parts[i] / len;
                    return Build(name, a, r);
                }
                default: // lerp
                {
                    if (!tOk) return BadT(vals[2]);
                    var r = new double[a.Parts.Length];
                    for (int i = 0; i < r.Length; i++) r[i] = Lerp1(a.Parts[i], b!.Parts[i], t);
                    return Build(name, a, r);
                }
            }
        }

        private static RqlError BadT(object? t) => new RqlError("type-mismatch", $"lerp() expects a number t, got {V.Describe(t)}");

        /// <summary>a + (b - a) × t, each operation rounded separately.</summary>
        private static double Lerp1(double a, double b, double t)
        {
            double span = b - a;
            double step = span * t;
            return a + step;
        }

        /// <summary>Σ pᵢ·qᵢ in order, each product rounded before the sum.</summary>
        private static double Dot(double[] p, double[] q)
        {
            double sum = 0;
            for (int i = 0; i < p.Length; i++)
            {
                double prod = p[i] * q[i];
                sum += prod;
            }
            return sum;
        }

        /// <summary>A value of the first vector's kind: its struct type through the adapter, else a list of numbers.</summary>
        private static object? Build(string name, Vec like, double[] parts)
        {
            if (like.Adapter == null)
            {
                var list = new List<object?>(parts.Length);
                foreach (var p in parts) list.Add(p);
                return list;
            }
            return Compiler.BuildFromComponents(like.Adapter, like.Value, parts)
                ?? new RqlError("type-mismatch", $"{name}(): cannot build {V.Describe(like.Value)} from components");
        }
    }
}
