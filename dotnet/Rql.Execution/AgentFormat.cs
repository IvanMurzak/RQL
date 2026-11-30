using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rql.Parsing;

namespace Rql.Execution
{
    public enum OutputFormat
    {
        /// <summary>QueryResult JSON (conformance form) without runtime stats.</summary>
        Json,
        /// <summary>Compact text: header line, '|'-separated columns, one row per line.</summary>
        Table,
    }

    /// <summary>Agent-facing renderings of results and schemas (tool layer, not conformance).</summary>
    public static class AgentFormat
    {
        public static OutputFormat Parse(string s) => s.Equals("json", StringComparison.OrdinalIgnoreCase) ? OutputFormat.Json : OutputFormat.Table;

        /// <summary>Receipt rows the table format shows before it summarises the rest (<see cref="Render(QueryResult, OutputFormat, int)"/>).</summary>
        public const int DefaultReceiptRows = 50;

        public static string Render(QueryResult r, OutputFormat format) => Render(r, format, DefaultReceiptRows);

        /// <summary>
        /// Render a result. The table format compacts mutation receipts (<see cref="QueryResult.Receipt"/>, spec §8): a method
        /// every <c>call</c> row shares is printed once, a <c>$ref</c> column that only repeats the result's reference is left
        /// out, and only the first <paramref name="maxReceiptRows"/> rows are listed, followed by how many are not (0 or less
        /// lists all). The json format always carries every row.
        /// </summary>
        public static string Render(QueryResult r, OutputFormat format, int maxReceiptRows) => Render(r, format, maxReceiptRows, null);

        /// <summary>
        /// As <see cref="Render(QueryResult, OutputFormat, int)"/>; <paramref name="moreRowsNote"/> replaces the note after the count
        /// of receipt rows not shown ("(the json format lists every row)"): hosts whose tools offer no json format pass their own
        /// pointer, or "" to leave the note out.
        /// </summary>
        public static string Render(QueryResult r, OutputFormat format, int maxReceiptRows, string? moreRowsNote)
        {
            if (format == OutputFormat.Json) return r.ToJson(indented: false, includeStats: false);
            var sb = new StringBuilder();
            foreach (var d in r.Diagnostics)
            {
                sb.Append(d.Severity == DiagnosticSeverity.Error ? "error " : "warning ").Append(d.Code).Append(": ").Append(d.Message);
                if (d.Hint != null) sb.Append(" — hint: ").Append(d.Hint);
                sb.Append('\n');
            }
            if (r.Statements != null)
            {
                // Several statements (spec §14): one block per statement, headed "[i/n] statement".
                for (int i = 0; i < r.Statements.Count; i++)
                {
                    var st = r.Statements[i];
                    if (i > 0) sb.Append('\n');
                    sb.Append('[').Append(i + 1).Append('/').Append(r.Statements.Count).Append("] ").Append(StatementLine(st.Text)).Append('\n');
                    sb.Append(st.Result != null ? Render(st.Result, format, maxReceiptRows, moreRowsNote) : "not run: " + st.Skipped).Append('\n');
                }
                return sb.ToString().TrimEnd();
            }
            if (!r.Ok) return sb.ToString().TrimEnd();
            switch (r.Kind)
            {
                case ResultKind.Scalar:
                    sb.Append(Cell(r.Value));
                    break;
                case ResultKind.Rows:
                {
                    Header(sb, r, r.Rows!.Count, r.DryRun ? "DRY RUN — nothing changed; " : "",
                        r.Unchanged > 0 ? $" ({r.Unchanged} unchanged assignment(s) not listed)" : "");
                    var columns = Enumerable.Range(0, r.Columns!.Count).ToList();
                    int shown = r.Rows.Count;
                    if (r.Receipt)
                    {
                        CompactReceipt(sb, r, columns);
                        if (maxReceiptRows > 0 && shown > maxReceiptRows) shown = maxReceiptRows;
                    }
                    sb.Append(string.Join("|", columns.Select(c => r.Columns[c]))).Append('\n');
                    for (int i = 0; i < shown; i++) sb.Append(string.Join("|", columns.Select(c => Cell(r.Rows[i][c])))).Append('\n');
                    if (shown < r.Rows.Count)
                    {
                        // A receipt the byte budget already cut is not complete in json either: no pointer to it then.
                        var note = moreRowsNote ?? (r.Truncated ? "" : "(the json format lists every row)");
                        long more = (r.Truncated ? r.Total ?? r.Rows.Count : r.Rows.Count) - shown;
                        sb.Append("… ").Append(more).Append(" more row(s) not shown").Append(note.Length > 0 ? " " + note : "").Append('\n');
                    }
                    foreach (var e in r.CellErrors) sb.Append("note: error cell ").Append(e).Append('\n');
                    break;
                }
                case ResultKind.Items:
                    Header(sb, r, r.Items!.Count, "");
                    foreach (var it in r.Items!) sb.Append(Cell(it)).Append('\n');
                    break;
                case ResultKind.Schema:
                    foreach (var t in r.Types!) AppendType(sb, (JsonObject)t!, null);
                    break;
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Most characters of a statement echoed in its block header; a longer one is cut with "…".</summary>
        internal const int StatementEcho = 120;

        // A statement on one line (runs of whitespace, newlines included, become one space), cut to StatementEcho.
        private static string StatementLine(string text)
        {
            var line = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= StatementEcho ? line : line.Substring(0, StatementEcho) + "…";
        }

        /// <summary>
        /// Compacts a receipt of two or more rows: a <c>call</c> receipt whose rows share one method prints it once (a
        /// <c>method:</c> line) instead of a column, and a <c>$ref</c> that equals the reference of the row's result on every
        /// row (a source-qualified call that created objects) is left out. Removes the dropped columns from
        /// <paramref name="columns"/>.
        /// </summary>
        private static void CompactReceipt(StringBuilder sb, QueryResult r, List<int> columns)
        {
            var rows = r.Rows!;
            if (rows.Count < 2) return;
            int refCol = r.Columns!.IndexOf("$ref"), methodCol = r.Columns.IndexOf("method"), resultCol = r.Columns.IndexOf("result");
            if (methodCol < 0 || resultCol < 0) return;
            var method = Text(rows[0][methodCol]);
            if (method != null && rows.All(row => Text(row[methodCol]) == method))
            {
                sb.Append("method: ").Append(method).Append('\n');
                columns.Remove(methodCol);
            }
            if (refCol >= 0 && rows.All(row => Text(row[refCol]) is string rf && row[resultCol] is JsonObject o && Text(o["$ref"]) == rf))
                columns.Remove(refCol);
        }

        private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static void Header(StringBuilder sb, QueryResult r, int shown, string prefix, string suffix = "")
        {
            long total = r.Total ?? shown;
            sb.Append(prefix);
            // A receipt is shortened, never the change: paging a mutation would repeat it (spec §8 receipt).
            if (r.Truncated && r.Receipt) sb.Append(shown).Append(" of ").Append(total).Append(" receipt rows");
            // A sequence too long (or endless) to count has no total (spec §6).
            else if (r.Truncated && r.Total == null) sb.Append(shown).Append(" of an unknown total (truncated)");
            else if (r.Truncated) sb.Append(shown).Append(" of ").Append(total).Append(" (truncated; page with skip N | first M, or count)");
            else sb.Append(total).Append(total == 1 ? " result" : " results");
            sb.Append(suffix).Append('\n');
        }

        /// <summary>One value as compact text: strings raw (quoted only when ambiguous), objects "Type#id(Name)".</summary>
        public static string Cell(JsonNode? n) => Cell(n, nested: false);

        // Agent-facing text, not HTML: '+', '<', '&' and non-ASCII stay as they are inside quotes.
        /// <summary>
        /// A JSON string literal that escapes only what JSON requires (<c>"</c>, <c>\</c>, control characters) and keeps every
        /// other character raw, emoji included (System.Text.Json's encoders escape non-BMP characters as surrogate pairs).
        /// </summary>
        internal static string Quote(string s)
        {
            var sb = new StringBuilder(s.Length + 2).Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: // also \b and \f: RQL text keeps those escapes as they are (regular expressions)
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        private static bool NeedsQuotes(string s) => s.Length == 0 || s.IndexOfAny(RowBreakers) >= 0 || s == "null" || s.Trim() != s;

        private static readonly char[] RowBreakers = { '|', '\n', '\r' };

        /// <summary>
        /// A text inside a value (spec §6 "Agent text"): without quotes exactly when that reads back as the text. Markers of what was left
        /// out ("…", "…+3") are no text: what is written for one is refused as a value.
        /// </summary>
        public static string NestedText(string s) => NestedText(s, Quote);

        /// <summary>As <see cref="NestedText(string)"/> with the host's own escaping in <paramref name="quote"/>.</summary>
        public static string NestedText(string s, Func<string, string> quote)
        {
            int cut = MarkerAt(s);
            if (cut == 0) return s;
            if (cut > 0) return (Bare(s.Substring(0, cut)) ? s.Substring(0, cut) : quote(s.Substring(0, cut))) + s.Substring(cut);
            return Bare(s) ? s : quote(s);
        }

        private static bool Bare(string s) => RqlParser.IsWord(s) && !LooksNumeric(s);

        // Where a text ends in "…+N" or is "…"; -1: it does not.
        private static int MarkerAt(string s)
        {
            if (s == "…") return 0;
            int i = s.Length;
            while (i > 0 && s[i - 1] >= '0' && s[i - 1] <= '9') i--;
            if (i == s.Length && i > 0 && s[i - 1] == '?') i--;
            return i < s.Length && i >= 2 && s[i - 1] == '+' && s[i - 2] == '…' ? i - 2 : -1;
        }

        private static string Cell(JsonNode? n, bool nested)
        {
            switch (n)
            {
                case null: return "null";
                case JsonValue v:
                    if (v.TryGetValue<string>(out var s)) return nested ? NestedText(s) : NeedsQuotes(s) ? Quote(s) : s;
                    var json = v.ToJsonString();
                    return json.Length > 0 && (json[0] == '-' || char.IsDigit(json[0])) && json.IndexOfAny(FractionMarks) >= 0 ? Shortest(json) : json;
                // A summary; an object shown with its members has its $ref among them (spec §6 "Results").
                case JsonObject o when o.Count <= 2 && o["$ref"] is JsonValue rv && rv.TryGetValue<string>(out var r) && r.IndexOfAny(ReferenceMarks) > 0
                                       && (o.Count == 1 || o.ContainsKey("name")):
                    return o.TryGetPropertyValue("name", out var name) && name is JsonValue nv && nv.TryGetValue<string>(out var ns)
                        ? nested ? ReferenceText.Show(r, ns, Quote) : r + "(" + ns + ")"
                        : nested ? ReferenceText.Show(r, null, Quote) : r;
                case JsonObject o when o.Count == 1 && o["$error"] is JsonValue ev && ev.TryGetValue<string>(out var code):
                    return "error(" + code + ")";
                case JsonObject o:
                    return "{" + string.Join(",", o.Select(Member)) + "}";
                case JsonArray a:
                    return "[" + string.Join(",", a.Select(x => Cell(x, nested: true))) + "]";
                default:
                    return n.ToJsonString();
            }
        }

        private static readonly char[] ReferenceMarks = { '#', '@' };

        private static string Member(KeyValuePair<string, JsonNode?> kv)
        {
            var text = kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return Key(kv.Key) + ":" + (text != null && kv.Key == "$ref" && ReferenceText.TryParse(text, out var reference, out _) && reference == text ? text
                : text != null && kv.Key == "…" && text.StartsWith("+", StringComparison.Ordinal) ? text // how many are left out
                : Cell(kv.Value, nested: true));
        }

        // Keys that are not plain identifiers ("tool-12", "a b", "1x") are quoted so the object reads back unambiguously.
        private static string Key(string key)
        {
            return key.IndexOf('-') < 0 && RqlParser.IsName(key) ? key : Quote(key);
        }

        private static bool LooksNumeric(string s) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);

        // ------------------------------------------------------------ schema

        /// <summary>Compact schema: sources, then each type once (derived types list only their own members).</summary>
        public static string Schema(RqlEngine engine, string? typeFilter = null)
        {
            var types = engine.DescribeTypes();
            var sb = new StringBuilder();
            if (typeFilter == null)
            {
                sb.Append("sources:\n");
                foreach (var s in engine.Sources.Values)
                {
                    object? v;
                    try { v = s.Getter(); } catch { v = null; }
                    sb.Append("  ").Append(s.Name).Append(": ").Append(v == null ? "?" : SourceTypeName(engine, v.GetType()));
                    if (s.Description != null) sb.Append(" — ").Append(s.Description);
                    sb.Append('\n');
                }
                foreach (var f in engine.Functions.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    sb.Append("  ").Append(f).Append("(…)").Append(engine.FunctionDescriptions.TryGetValue(f, out var fd) ? " — " + fd : "").Append('\n');
                sb.Append("types (members: name type; ").Append(engine.Mutations.Enabled ? "ro = read-only; " : "").Append(types.Any(HasWriteOnly) ? "wo = write-only (set, never read); " : "").Append("derived types list only added members):\n");
            }
            // Short names are not unique across namespaces (two FilterMode enums): the first one wins for base lookups.
            var byName = new Dictionary<string, JsonObject>();
            foreach (var t in types) byName.TryAdd(t["name"]!.GetValue<string>(), t);
            var shown = types.Where(t => typeFilter == null || string.Equals(t["name"]!.GetValue<string>(), typeFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (typeFilter != null && shown.Count == 0) return UnknownTypeError(typeFilter, byName.Keys.ToList());
            foreach (var t in shown)
            {
                JsonObject? baseType = null;
                if (t.TryGetPropertyValue("base", out var b) && b != null) byName.TryGetValue(b.GetValue<string>(), out baseType);
                AppendType(sb, t, typeFilter == null ? baseType : null, engine.Mutations.Enabled);
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// One type in the compact schema form: <c>Name : Base {member type ro, …} methods: … — description</c>. Members that
        /// <paramref name="inheritedFrom"/> also has are left out (hosts summarise shared base members once).
        /// </summary>
        public static string TypeSchema(RqlEngine engine, Type type, Type? inheritedFrom = null, bool markExplicitOnly = false)
        {
            var sb = new StringBuilder();
            var t = Describe.TypeDescriptor(engine, type);
            var baseType = inheritedFrom == null ? null : Describe.TypeDescriptor(engine, inheritedFrom);
            AppendType(sb, t, baseType, engine.Mutations.Enabled, markExplicitOnly);
            return sb.ToString().TrimEnd();
        }

        /// <summary>The <c>unknown-type</c> error line with the closest <paramref name="candidates"/> as suggestions.</summary>
        public static string UnknownTypeError(string typeName, IReadOnlyCollection<string> candidates)
        {
            var close = Suggest.Closest(typeName, candidates, 3);
            return $"error unknown-type: no type '{typeName}'" + (close.Count > 0 ? " — did you mean " + string.Join(" / ", close) + "?" : "");
        }

        private static string SourceTypeName(RqlEngine engine, Type t)
        {
            var info = engine.Types.Info(t);
            if (info.IsList && (!t.IsPublic || t.IsNested) && info.ElementType != null) return "list of " + TypeModel.FriendlyName(info.ElementType);
            return TypeModel.FriendlyName(t);
        }

        private static void AppendType(StringBuilder sb, JsonObject t, JsonObject? baseType, bool markReadOnly = false, bool markExplicitOnly = false)
        {
            var name = t["name"]!.GetValue<string>();
            var kind = t["kind"]!.GetValue<string>();
            if (kind == "enum")
            {
                sb.Append("enum ").Append(name).Append(": ").Append(string.Join(" ", ((JsonArray)t["values"]!).Select(v => v!.GetValue<string>()))).Append('\n');
                return;
            }
            if (kind == "scalar")
            {
                sb.Append("scalar ").Append(name);
                if (t["literal"] is JsonObject literal && Text(literal["type"]) is string type)
                {
                    sb.Append(": ").Append(type == "string" ? "text" : type);
                    if (literal["examples"] is JsonArray ex && ex.Count > 0 && ex[0] is JsonNode example)
                        sb.Append(", e.g. ").Append(Text(example) is string sample ? Quote(sample) : example.ToJsonString());
                }
                if (t.TryGetPropertyValue("description", out var sd) && sd != null) sb.Append(" — ").Append(sd.GetValue<string>());
                sb.Append('\n');
                return;
            }
            sb.Append(kind == "struct" ? "struct " : "").Append(name);
            if (t.TryGetPropertyValue("base", out var b) && b != null) sb.Append(" : ").Append(b.GetValue<string>());
            sb.Append(" {");
            var inherited = new HashSet<string>(baseType == null ? Enumerable.Empty<string>() : AllMemberNames(baseType));
            var parts = new List<string>();
            foreach (var m in (JsonArray)t["members"]!)
            {
                var mo = (JsonObject)m!;
                var mn = mo["name"]!.GetValue<string>();
                if (baseType != null && inherited.Contains(mn)) continue;
                var part = mn + " " + mo["type"]!.GetValue<string>();
                if (markReadOnly && !(mo.TryGetPropertyValue("writable", out var w) && w != null && w.GetValue<bool>())) part += " ro";
                if (markReadOnly && mo.ContainsKey("initOnly")) part += " (literals set it)";
                if (mo.ContainsKey("writeOnly")) part += " wo";
                if (markExplicitOnly && mo.ContainsKey("explicitOnly")) part += " explicit-only";
                if (mo.TryGetPropertyValue("description", out var md) && md != null) part += " (" + md.GetValue<string>() + ")";
                parts.Add(part);
            }
            sb.Append(string.Join(", ", parts)).Append('}');
            if (t.TryGetPropertyValue("constructors", out var cs) && cs is JsonArray built)
                sb.Append(" constructors: ").Append(string.Join(" | ", built.Select(x => x!.GetValue<string>())));
            if (t["literal"] is JsonObject lit && Text(lit["description"]) is string how && how.StartsWith(Describe.ConverterLiteral, StringComparison.Ordinal)) sb.Append(" literal: ").Append(how);
            if (t.TryGetPropertyValue("methods", out var ms) && ms is JsonArray arr && arr.Count > 0)
            {
                var inheritedMethods = new HashSet<string>(baseType != null && baseType.TryGetPropertyValue("methods", out var bm) && bm is JsonArray barr
                    ? barr.Select(x => x!.GetValue<string>()) : Enumerable.Empty<string>());
                var own = arr.Select(x => x!.GetValue<string>()).Where(m => !inheritedMethods.Contains(m)).ToList();
                if (own.Count > 0) sb.Append(baseType != null ? " +methods: " : " methods: ").Append(string.Join(" | ", own));
            }
            if (t.TryGetPropertyValue("description", out var d) && d != null) sb.Append(" — ").Append(d.GetValue<string>());
            sb.Append('\n');
        }

        private static bool HasWriteOnly(JsonObject t) => t["members"] is JsonArray members && members.Any(m => ((JsonObject)m!).ContainsKey("writeOnly"));

        private static IEnumerable<string> AllMemberNames(JsonObject t) =>
            ((JsonArray)t["members"]!).Select(m => ((JsonObject)m!)["name"]!.GetValue<string>());

        private static readonly char[] FractionMarks = { '.', 'e', 'E' };

        /// <summary>A display number (spec §6): the shortest text that reads back as it; NaN / Infinity / -Infinity as such.</summary>
        public static string FormatNumber(double d) => V.FormatNumber(d);

        // A JSON number with a fraction or an exponent: 15 significant digits where those are the number, else all it has (§6 "Display
        // numbers"): a decimal has more than a double.
        private static string Shortest(string json)
        {
            if (double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                var text = d.ToString("G15", CultureInfo.InvariantCulture);
                if (text == json || Digits(text) == Digits(json)) return text;
            }
            return json.IndexOfAny(ExponentMarks) >= 0 ? json : json.TrimEnd('0').TrimEnd('.');
        }

        private static readonly char[] ExponentMarks = { 'e', 'E' };

        // A number's digits without its leading and trailing zeros, and the exponent of the last one: the same for the same number.
        private static (string digits, long exponent) Digits(string number)
        {
            int e = number.IndexOfAny(ExponentMarks);
            var head = e < 0 ? number : number.Substring(0, e);
            if (!long.TryParse(e < 0 ? "0" : number.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exponent)) return (number, 0);
            int dot = head.IndexOf('.');
            if (dot >= 0)
            {
                exponent -= head.Length - dot - 1;
                head = head.Remove(dot, 1);
            }
            bool negative = head.Length > 0 && head[0] == '-';
            var digits = (negative ? head.Substring(1) : head).TrimStart('0');
            var significant = digits.TrimEnd('0');
            return significant.Length == 0 ? ("0", 0) : ((negative ? "-" : "") + significant, exponent + digits.Length - significant.Length);
        }
    }
}
