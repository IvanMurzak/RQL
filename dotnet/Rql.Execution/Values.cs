using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Rql.Execution
{
    /// <summary>The path does not exist (spec §1.1). Distinct from null.</summary>
    public sealed class Missing
    {
        public static readonly Missing Value = new Missing();
        private Missing() { }
        public override string ToString() => "missing";
    }

    /// <summary>Third truth value of Kleene logic (spec §1.2).</summary>
    public sealed class Unknown
    {
        public static readonly Unknown Value = new Unknown();
        private Unknown() { }
        public override string ToString() => "unknown";
    }

    /// <summary>An evaluation error value (getter threw, division by zero...).</summary>
    public sealed class RqlError
    {
        public RqlError(string code, string? detail = null) { Code = code; Detail = detail; }
        public string Code { get; }
        public string? Detail { get; }
        /// <summary>What the host's code threw for this error (a function that threw); null for any other error.</summary>
        internal Exception? Thrown { get; set; }
        public override string ToString() => "error(" + Code + ")";
    }

    /// <summary>A key/value pair yielded when iterating a map (spec §4.4).</summary>
    public sealed class MapEntry
    {
        public MapEntry(object? key, object? value) { Key = key; Value = value; }

        internal MapEntry(object? key, object? value, EntryOrigin origin) : this(key, value) { Origin = origin; }

        public object? Key { get; }
        public object? Value { get; }
        /// <summary>Where the map this entry was streamed from lives: <c>set Value… = …</c> writes through it (spec §8).</summary>
        internal EntryOrigin? Origin { get; }
    }

    /// <summary>
    /// The map of streamed entries as a write path (spec §8): <see cref="Root"/> plus <see cref="Prefix"/> reach the map, so
    /// <c>set Value.p</c> on an entry is the ordinary <c>set</c> of <c>Prefix[key].p</c> on the root (owners, value types and
    /// write-back of copies come with the path). When `get` used a computed expression the root is the map itself.
    /// </summary>
    internal sealed class EntryOrigin
    {
        public EntryOrigin(object root, IReadOnlyList<Segment> prefix, object? holder) { Root = root; Prefix = prefix; Holder = holder; }
        public object Root { get; }
        public IReadOnlyList<Segment> Prefix { get; }
        /// <summary>The object the map was read from (receipts' $ref, owner fallback); null for a map source.</summary>
        public object? Holder { get; }
    }

    internal static class V
    {
        public static readonly object True = true;
        public static readonly object False = false;
        public static object Bool(bool b) => b ? True : False;

        public static bool IsAbsent(object? v) => v is Missing || v is RqlError || v is Unknown;

        public static bool IsNumber(object? v) => v != null && (IsNumericType(v.GetType()) || IsWideNumber(v.GetType()));

        public static bool IsNumericType(Type t)
        {
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                case TypeCode.Single:
                case TypeCode.Double:
                case TypeCode.Decimal:
                    return !t.IsEnum;
                default:
                    return false;
            }
        }

        /// <summary>A numeric type of integers only, up to 64 bits.</summary>
        public static bool IsIntegral(Type t) => IsNumericType(t) && t != typeof(double) && t != typeof(float) && t != typeof(decimal);

        /// <summary>
        /// Numeric value; <paramref name="single"/> is true when the source was a float (compare in float precision). The float
        /// is not widened: comparisons cast it back anyway, so only the two-argument overload (arithmetic, aggregates) pays for it.
        /// </summary>
        public static bool TryNumber(object? v, out double d, out bool single)
        {
            single = false;
            if (v is string || v is bool) { d = 0; return false; } // the usual other operands, before every numeric type
            switch (v)
            {
                case double x: d = x; return true;
                case int x: d = x; return true;
                case float x: d = x; single = true; return true;
                case long x: d = x; return true;
                case decimal x: d = ToDouble(x); return true;
                case short x: d = x; return true;
                case byte x: d = x; return true;
                case uint x: d = x; return true;
                case ulong x: d = x; return true;
                case ushort x: d = x; return true;
                case sbyte x: d = x; return true;
                default: return TryWide(v, out d);
            }
        }

        /// <summary>The nearest double of a decimal; the runtime's own conversion is not always the nearest.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)] // its buffer is not for every number that is compared
        private static double ToDouble(decimal m)
        {
            // It is while the digits have a double of their own: one division of exact numbers.
#if NET6_0_OR_GREATER
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(m, bits);
#else
            var bits = decimal.GetBits(m);
#endif
            if (bits[2] == 0 && (uint)bits[1] < 1 << 21 && ((bits[3] >> 16) & 0xFF) <= 22) return (double)m;
            return double.Parse(m.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <summary>The nearest double (the runtime's own conversion truncates), infinity beyond the range.</summary>
        private static double ToDouble(BigInteger v)
        {
            if (v >= long.MinValue && v <= long.MaxValue) return (double)(long)v;
            // The top 62 bits, the last of them set when a bit below them is: rounding sees that more follows.
            var abs = BigInteger.Abs(v);
            var bytes = abs.ToByteArray();
            int last = bytes.Length - 1;
            if (bytes[last] == 0) last--; // the sign byte
            if (last >= 128) return v.Sign < 0 ? double.NegativeInfinity : double.PositiveInfinity; // past 2^1024
            int bits = last * 8;
            for (int b = bytes[last]; b != 0; b >>= 1) bits++;
            int shift = bits - 62;
            var head = abs >> shift;
            long top = (long)head;
            if (head << shift != abs) top |= 1;
            double d = (double)top * BitConverter.Int64BitsToDouble((1023L + shift) << 52);
            return v.Sign < 0 ? -d : d;
        }

        /// <summary>The numeric types without a type code of their own.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWide(object? v, out double d)
        {
            switch (v)
            {
                case BigInteger x: d = ToDouble(x); return true;
#if NET7_0_OR_GREATER
                // Like a float (Widen): the double of its shortest decimal.
                case Half x: d = Half.IsFinite(x) ? double.Parse(x.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture) : (double)x; return true;
                case Int128 x: d = (double)x; return true;
                case UInt128 x: d = (double)x; return true;
#endif
                default: d = 0; return false;
            }
        }

        /// <summary>
        /// An integer beyond 2^53, where its double may be a neighbour's: compared and written by its own value (spec §1.1);
        /// null for every other value.
        /// </summary>
        public static BigInteger? Exact(object? v)
        {
            const long max = (long)MaxExactInteger;
            switch (v)
            {
                case long x when x > max || x < -max: return x;
                case ulong x when x > max: return x;
                case decimal x when (x > max || x < -max) && decimal.Truncate(x) == x: return new BigInteger(x);
                case BigInteger x when BigInteger.Abs(x) > max: return x;
                case double x when Math.Abs(x) >= MaxExactInteger && PlanCodec.DigitsOf(v) is string digits && TryDigits(digits, NumberStyles.AllowLeadingSign, out var n): return n; // not "1.5E+20", a double's own text
#if NET7_0_OR_GREATER
                case Int128 x when x > max || x < -max: return x;
                case UInt128 x when x > max: return x;
#endif
                default: return null;
            }
        }

        /// <summary>An integer by its digits. Longer texts than anyone writes are none: reading them takes the square of their length on some runtimes.</summary>
        public static bool TryDigits(string text, NumberStyles style, out BigInteger value)
        {
            value = default;
            return text.Length <= MaxDigits && BigInteger.TryParse(text, style, CultureInfo.InvariantCulture, out value);
        }

        private const int MaxDigits = 2_000;

        /// <summary>The largest integer up to which every integer has a double of its own (2^53).</summary>
        public const double MaxExactInteger = PlanCodec.MaxExactInteger;

        /// <summary>The order of two numbers whose doubles are equal (<paramref name="d"/>): integers that share it by their own values.</summary>
        public static int ExactOrder(object? a, object? b, double d)
        {
            if (Math.Abs(d) < MaxExactInteger) return 0;
            // The digits of a literal (§12) say more than its double to an exact number, and nothing to another double.
            var ea = a is double ? Digits(a) : Exact(a);
            var eb = b is double ? Digits(b) : Exact(b);
            if (ea == null && eb == null || (a is double && b is double && (ea == null || eb == null))) return 0;
            return (ea ?? Integer(a)) is BigInteger ia && (eb ?? Integer(b)) is BigInteger ib ? ia.CompareTo(ib) : 0;
        }

        /// <summary>The integer a literal's digits are ("9007199254740993.0", "1.5e20" of more digits than a double is sure to hold); null: none.</summary>
        private static BigInteger? Digits(object? literal) =>
            PlanCodec.DigitsOf(literal) is string digits && TryDigits(digits, NumberStyles.Float, out var n) ? n : (BigInteger?)null;

        /// <summary>The value of any integral number (a double within 2^53 included, which is exactly an integer); null otherwise.</summary>
        public static BigInteger? Integer(object? v)
        {
            if (Exact(v) is BigInteger e) return e;
            if (IsFraction(v)) return null;
            return TryNumber(v, out var d, out _) && Math.Floor(d) == d && !double.IsInfinity(d) ? new BigInteger(d) : (BigInteger?)null;
        }

        /// <summary>Numeric value as computations see it: a float is widened to its shortest decimal (<see cref="Widen"/>).</summary>
        public static bool TryNumber(object? v, out double d)
        {
            if (!TryNumber(v, out d, out var single)) return false;
            if (single) d = Widen((float)d);
            return true;
        }

        private static readonly double[] Pow10 =
        {
            1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
        };

        /// <summary>
        /// A float as the double of its shortest round-trip decimal (spec §1.1 number normalization): 4.2f becomes 4.2, not
        /// 4.19999980926514, so arithmetic and aggregates over single-precision members compute with the value the member shows.
        /// The result converts back to the same float, so float-precision comparisons are unchanged.
        /// </summary>
        public static double Widen(float f)
        {
            double d = f;
            // Integers below 2^24 are exact; larger floats are spaced wider than 1, so their shortest decimal may differ.
            if (float.IsNaN(f) || float.IsInfinity(f) || (Math.Abs(d) < 16777216 && d == Math.Floor(d))) return d;
            int e = (int)Math.Floor(Math.Log10(Math.Abs(d)));
            // Allocation-free fast path for the formatter's answer (the fallback below): 6 to 9 significant digits (fewer never need
            // a separate try: rounding to 6 already drops trailing zeros). An integer divided (or multiplied) by an exact power of
            // ten is the correctly rounded double of that decimal.
            for (int p = 6; p <= 9; p++)
            {
                int k = p - 1 - e;
                if (k > 22 || k < -22) break;
                double c = k >= 0 ? Math.Round(d * Pow10[k]) / Pow10[k] : Math.Round(d / Pow10[-k]) * Pow10[-k];
                if ((float)c == f) return c;
            }
            return double.Parse(FormatNumber(f), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <summary>The numeric types without a type code of their own (<see cref="TryWide"/>).</summary>
        public static bool IsWideNumber(Type t) =>
            t == typeof(BigInteger)
#if NET7_0_OR_GREATER
            || t == typeof(Half) || t == typeof(Int128) || t == typeof(UInt128)
#endif
            ;

        public static bool IsHalf(Type t) =>
#if NET7_0_OR_GREATER
            t == typeof(Half);
#else
            false;
#endif

        public static object ToHalf(double d) =>
#if NET7_0_OR_GREATER
            Half.IsInfinity((Half)d) && !double.IsInfinity(d) ? throw new OverflowException() : (Half)d;
#else
            d;
#endif

        /// <summary>An integer as a numeric type or as the value of an enum that it is the number of; false: out of its range.</summary>
        public static bool TryInteger(BigInteger v, Type t, out object? result)
        {
            try
            {
                result = t.IsEnum ? Enum.ToObject(t, FromInteger(v, Enum.GetUnderlyingType(t))) : FromInteger(v, t);
                return true;
            }
            catch (OverflowException) { result = null; return false; }
        }

        private static object FromInteger(BigInteger v, Type t)
        {
            if (t == typeof(BigInteger)) return v;
#if NET7_0_OR_GREATER
            if (t == typeof(Int128)) return (Int128)v;
            if (t == typeof(UInt128)) return (UInt128)v;
#endif
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.Int64: return (long)v;
                case TypeCode.UInt64: return (ulong)v;
                case TypeCode.Decimal: return (decimal)v;
                case TypeCode.Double: return Finite(ToDouble(v));
                case TypeCode.Single: return (float)Finite((float)ToDouble(v));
                default: return Convert.ChangeType((long)v, t, CultureInfo.InvariantCulture);
            }
        }

        /// <summary>A decimal that is no integer, though its double may be one.</summary>
        public static bool IsFraction(object? v) => v is decimal m && decimal.Truncate(m) != m;

        private static double Finite(double d) => double.IsInfinity(d) ? throw new OverflowException() : d;

        /// <summary>Equality of two values of one scalar type: URIs by their text, since theirs ignores the fragment.</summary>
        public static bool ScalarEquals(object a, object b) => a is Uri u ? b is Uri w && u.OriginalString == w.OriginalString : a.Equals(b);

        /// <summary>The type's own equality, which is host code; false when it throws.</summary>
        public static bool OwnEquals(object a, object b)
        {
            try { return a.Equals(b); }
            catch (Exception ex) when (Host(ex)) { return false; }
        }

        public static int OwnHash(object v)
        {
            try { return v.GetHashCode(); }
            catch (Exception ex) when (Host(ex)) { return 7; }
        }

        public static int ScalarHash(object v) => v is Uri u ? u.OriginalString.GetHashCode() : v.GetHashCode();

        /// <summary>An example of the text form of a scalar that is written as it is shown (spec §8); null for other types.</summary>
        public static string? TextExample(Type t) =>
            t == typeof(DateTime) ? "2026-01-31T12:30:00Z"
            : t == typeof(DateTimeOffset) ? "2026-01-31T12:30:00+02:00"
            : t == typeof(TimeSpan) ? "1.02:30:00"
            : t == typeof(Guid) ? "00000000-0000-0000-0000-000000000000"
            : t == typeof(Uri) ? "https://example.com/"
            : t == typeof(Version) ? "1.2.3"
#if NET6_0_OR_GREATER
            : t == typeof(DateOnly) ? "2026-01-31"
            : t == typeof(TimeOnly) ? "12:30:00"
#endif
            : null;

        /// <summary>The text a scalar of <see cref="TextExample"/> is shown as, in results, as a map key and in text (spec §6); null for other values.</summary>
        public static string? ScalarText(object? v) => v switch
        {
            DateTime d => d.ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("o", CultureInfo.InvariantCulture),
            TimeSpan t => t.ToString("c", CultureInfo.InvariantCulture),
            Guid g => g.ToString(),
            Uri u => u.OriginalString,
            Version n => n.ToString(),
#if NET6_0_OR_GREATER
            DateOnly d => d.ToString("o", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("o", CultureInfo.InvariantCulture),
#endif
            _ => null,
        };

        // ISO 8601 only: a culture's date order would silently swap day and month.
        private static readonly string[] DateFormats = { "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK" };

#if NET6_0_OR_GREATER
        private static readonly string[] TimeFormats = { "HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF" };
#endif

        /// <summary>
        /// The text of a scalar as a value to compare <paramref name="of"/> with. A date's text with an offset is an instant: compared as
        /// one with a UTC or local DateTime, by the clock time it is written in with one of neither kind, never by this machine's time zone.
        /// </summary>
        public static bool TryTextFor(string s, object of, out object? value)
        {
            if (!TryText(s, of.GetType(), out value)) return false;
            if (!(of is DateTime date) || ((DateTime)value!).Kind == DateTimeKind.Unspecified) return true;
            if (!TryText(s, typeof(DateTimeOffset), out var instant)) return false;
            var at = (DateTimeOffset)instant!;
            value = date.Kind == DateTimeKind.Utc ? at.UtcDateTime : date.Kind == DateTimeKind.Local ? at.LocalDateTime : at.DateTime;
            return true;
        }

        public static bool TryText(string s, Type t, out object? value)
        {
            var culture = CultureInfo.InvariantCulture;
            value = null;
            if (t == typeof(DateTime) && DateTime.TryParseExact(s, DateFormats, culture, DateTimeStyles.RoundtripKind, out var dt)) value = dt;
            // A DateTimeOffset without an offset would mean this machine's: it must be given.
            else if (t == typeof(DateTimeOffset) && DateTime.TryParseExact(s, DateFormats, culture, DateTimeStyles.RoundtripKind, out var kind) && kind.Kind != DateTimeKind.Unspecified
                     && DateTimeOffset.TryParseExact(s, DateFormats, culture, DateTimeStyles.None, out var dto)) value = dto;
            // With a colon: "5" alone would be five days.
            else if (t == typeof(TimeSpan) && s.IndexOf(':') >= 0 && TimeSpan.TryParseExact(s, "c", culture, out var ts)) value = ts;
            else if (t == typeof(Guid) && Guid.TryParse(s, out var g)) value = g;
            else if (t == typeof(Uri) && s.Length > 0 && Uri.TryCreate(s, UriKind.RelativeOrAbsolute, out var uri)) value = uri;
            else if (t == typeof(Version) && Version.TryParse(s, out var version)) value = version;
#if NET6_0_OR_GREATER
            else if (t == typeof(DateOnly) && DateOnly.TryParseExact(s, "yyyy-MM-dd", culture, DateTimeStyles.None, out var day)) value = day;
            else if (t == typeof(TimeOnly) && TimeOnly.TryParseExact(s, TimeFormats, culture, DateTimeStyles.None, out var time)) value = time;
#endif
            return value != null;
        }

        public static bool IsString(object? v) => v is string || v is char;
        public static string AsString(object v) => v is char c ? c.ToString() : (string)v;

        public static bool IsMap(object v) => v is IDictionary || TypeModel.Get(v.GetType()).IsMap;

        /// <summary>A list-like collection (not string, not map).</summary>
        public static bool IsList(object? v) => v != null && !(v is string) && TypeModel.Get(v.GetType()).IsList;

        /// <summary>Elements of a list, entries of a map; bounded like <see cref="Iterate"/>.</summary>
        public static IEnumerable<object?> Enumerate(object v)
        {
            var info = TypeModel.Get(v.GetType());
            return info.IsMap ? EnumerateMap(v, info) : Iterate(v, info);
        }

        /// <summary>
        /// Elements of a list value. One-dimensional arrays, <c>List&lt;T&gt;</c> and <c>HashSet&lt;T&gt;</c> are read directly (lists index-based: no
        /// boxed enumerator, no LINQ); anything else may be endless or throw, so it is read through <see cref="Guard"/> (spec §10 "Reading collections").
        /// </summary>
        public static IEnumerable<object?> Iterate(object list) => Iterate(list, TypeModel.Get(list.GetType()));

        /// <param name="info">The list's type in any model.</param>
        public static IEnumerable<object?> Iterate(object list, TypeInfo info)
        {
            if (list is Array a && !IsPlain(a)) return Rows(a);
            // Reference-type lists are covariantly IEnumerable<object>: no wrapper allocation at all.
            if (info.IsStored) return list as IEnumerable<object?> ?? IterateStored(list);
            return info.InlineLength > 0 ? InlineArrays.Read(list) : Guard(list, ((IEnumerable)list).GetEnumerator);
        }

        /// <summary>A one-dimensional zero-based array, the usual one.</summary>
        public static bool IsPlain(Array a) => a.Rank == 1 && a.GetLowerBound(0) == 0;

        /// <summary>
        /// A multi-dimensional array as a list of its rows (arrays of one rank less), which are copies (spec §1.1); one with a lower
        /// bound as its elements.
        /// </summary>
        private static IEnumerable<object?> Rows(Array a)
        {
            for (int i = 0; i < a.GetLength(0); i++) yield return RowAt(a, i);
        }

        public static object? RowAt(Array a, int index) => a.Rank == 1 ? a.GetValue(a.GetLowerBound(0) + index) : Row(a, index);

        private static Array Row(Array a, int index)
        {
            var lengths = new int[a.Rank - 1];
            for (int k = 0; k < lengths.Length; k++) lengths[k] = a.GetLength(k + 1);
            var row = Array.CreateInstance(a.GetType().GetElementType()!, lengths);
            var from = new int[a.Rank];
            from[0] = a.GetLowerBound(0) + index;
            foreach (var at in Indices(lengths))
            {
                for (int k = 0; k < at.Length; k++) from[k + 1] = a.GetLowerBound(k + 1) + at[k];
                row.SetValue(a.GetValue(from), at);
            }
            return row;
        }

        /// <summary>Every index of an array with the given lengths, in row order; the same buffer each time.</summary>
        private static IEnumerable<int[]> Indices(int[] lengths)
        {
            foreach (var l in lengths) if (l == 0) yield break;
            var at = new int[lengths.Length];
            while (true)
            {
                yield return at;
                int k = at.Length - 1;
                while (k >= 0 && ++at[k] == lengths[k]) at[k--] = 0;
                if (k < 0) yield break;
            }
        }

        /// <summary>An array of <paramref name="type"/> (rank above 1) with the given rows, or null when they differ in size.</summary>
        public static Array? FromRows(Type type, IReadOnlyList<object?> rows)
        {
            int rank = type.GetArrayRank();
            var lengths = new int[rank];
            lengths[0] = rows.Count;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!(rows[i] is Array row)) return null;
                for (int k = 1; k < rank; k++)
                {
                    if (i == 0) lengths[k] = row.GetLength(k - 1);
                    else if (row.GetLength(k - 1) != lengths[k]) return null;
                }
            }
            var made = Array.CreateInstance(type.GetElementType()!, lengths);
            var inner = new int[rank - 1];
            Array.Copy(lengths, 1, inner, 0, inner.Length);
            foreach (var at in Indices(lengths))
            {
                Array.Copy(at, 1, inner, 0, inner.Length);
                made.SetValue(((Array)rows[at[0]]!).GetValue(inner), at);
            }
            return made;
        }

        private static IEnumerable<object?> IterateStored(object items)
        {
            if (items is IList list)
            {
                for (int i = 0; i < list.Count; i++) yield return list[i];
                yield break;
            }
            foreach (var e in (IEnumerable)items) yield return e;
        }

        /// <summary>
        /// Reads a collection of the host's within the limits of the running query: the elements of one collection and the time
        /// are bounded (<c>budget-exceeded</c>, <c>timeout</c>), and an enumerator that throws is <c>getter-threw</c>.
        /// </summary>
        public static IEnumerable<object?> Guard(object source, Func<IEnumerator> open) => new Guarded(source, open);

        // A class of its own instead of an iterator: one call per element, which every query over a lazy sequence pays for.
        private sealed class Guarded : IEnumerable<object?>, IEnumerator<object?>
        {
            /// <summary>Outside a query (a host's own kernel call) the default of maxVisited applies.</summary>
            private const long DefaultMax = 1_000_000;

            private readonly object _source;
            private readonly Func<IEnumerator> _open;
            private Exec? _x;
            private IEnumerator? _e;
            private long _max, _read;
            private bool _started;

            public Guarded(object source, Func<IEnumerator> open) { _source = source; _open = open; }

            public IEnumerator<object?> GetEnumerator()
            {
                var fresh = _started ? new Guarded(_source, _open) : this;
                fresh._started = true;
                return fresh;
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public object? Current { get; private set; }

            public bool MoveNext()
            {
                try
                {
                    _e ??= Open();
                    if (!_e.MoveNext()) return false;
                    Current = _e.Current;
                }
                catch (Exception ex) when (Host(ex)) { throw ReadFailed(_source, ex); }
                // One more than maxVisited: a stream, which counts its items too, reports that budget itself.
                if (++_read > _max) TooMany();
                _x?.ReadTick();
                return true;
            }

            private IEnumerator Open()
            {
                _x = Exec.Running;
                _max = (_x?.MaxVisited ?? DefaultMax) + 1;
                return _open();
            }

            private void TooMany() =>
                throw new RqlException("budget-exceeded", $"read more than {_max - 1} elements of one {TypeModel.FriendlyName(_source.GetType())}; it may be endless", null,
                    "read a bounded part of it: stream it (… | get <path> | first 10) or index it ([0])" + (_x?.BudgetsAdjustable == false ? "" : ", or raise budgets.maxVisited"));

            public void Dispose()
            {
                try { (_e as IDisposable)?.Dispose(); }
                catch (Exception ex) when (Host(ex)) { } // what was read stands; an error on the way out must not hide the reason
            }

            public void Reset() => throw new NotSupportedException();
        }

        /// <summary>Two lists element by element, read only as far as needed; a last pair that is none marks different lengths.</summary>
        public static IEnumerable<(object? a, object? b, bool pair)> Zip(object a, object b)
        {
            // Two stored lists state their size: no element needs to be compared when they differ.
            if (a is ICollection ca && b is ICollection cb && ca.Count != cb.Count && TypeModel.Get(a.GetType()).IsStored && TypeModel.Get(b.GetType()).IsStored)
            {
                yield return (null, null, false);
                yield break;
            }
            using var ea = Iterate(a).GetEnumerator();
            using var eb = Iterate(b).GetEnumerator();
            var x = Exec.Running;
            while (true)
            {
                bool ma = ea.MoveNext(), mb = eb.MoveNext();
                x?.ReadTick(); // nested small lists multiply without any of them being long
                if (ma && mb) { yield return (ea.Current, eb.Current, true); continue; }
                if (ma || mb) yield return (null, null, false);
                yield break;
            }
        }

        /// <summary>An exception of host code, as opposed to RQL's own verdict.</summary>
        public static bool Host(Exception ex) => !(ex is OutOfMemoryException) && !(ex is RqlException);

        public static RqlException ReadFailed(object source, Exception ex) =>
            new RqlException("getter-threw", $"reading the elements of {TypeModel.FriendlyName(source.GetType())} failed: {ex.GetType().Name}: {ex.Message}");

        public static IEnumerable<object?> EnumerateMap(object v, TypeInfo info)
        {
            if (v is IDictionary d)
            {
                foreach (var e in Entries(d)) yield return new MapEntry(e.Key, e.Value);
                yield break;
            }
            foreach (var kv in Guard(v, ((IEnumerable)v).GetEnumerator))
            {
                object? key, value;
                try
                {
                    var t = kv!.GetType();
                    key = t.GetProperty("Key")!.GetValue(kv);
                    value = t.GetProperty("Value")!.GetValue(kv);
                }
                catch (Exception ex) when (Host(ex)) { throw ReadFailed(v, ex); }
                yield return new MapEntry(key, value);
            }
        }

        /// <summary>The entries of a non-generic dictionary, bounded like <see cref="Iterate"/>.</summary>
        public static IEnumerable<DictionaryEntry> Entries(IDictionary d)
        {
            if (TypeModel.Get(d.GetType()).IsStored)
            {
                foreach (DictionaryEntry e in d) yield return e;
                yield break;
            }
            foreach (var e in Guard(d, d.GetEnumerator)) yield return (DictionaryEntry)e!;
        }

        /// <summary>The size of a list, map or string: its own count, else counted within the limits of <see cref="Guard"/>; null for other values.</summary>
        public static int? Count(object v)
        {
            if (v is string s) return s.Length;
            var info = TypeModel.Get(v.GetType());
            if (!info.IsList && !info.IsMap) return null;
            try
            {
                if (OwnCount(v, info) is int own) return own;
            }
            catch (Exception ex) when (Host(ex)) { throw ReadFailed(v, ex); }
            int n = 0;
            foreach (var _ in Iterate(v)) n++;
            return n;
        }

        private static int? OwnCount(object v, TypeInfo info) => v is Array a ? a.GetLength(0) : v is ICollection c ? c.Count : info.CountGetter?.Invoke(v);

        /// <summary>The size a collection states itself, without reading elements; null when it states none (or fails to).</summary>
        public static int? KnownCount(object v)
        {
            if (v is IVirtualMap) return null; // counts its keys
            try { return OwnCount(v, TypeModel.Get(v.GetType())); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        public static string Describe(object? v) => v switch
        {
            null => "null",
            Missing _ => "missing",
            Unknown _ => "unknown",
            RqlError e => DescribeError(e),
            string s => "\"" + s + "\"",
            _ => TypeModel.Get(v.GetType()).ShortName,
        };

        /// <summary>The longest error detail a message shows, in UTF-16 code units (spec §10); a longer one is cut and ends with "…".</summary>
        const int ErrorDetailMaxUnits = 300;

        /// <summary>An error value for messages (spec §10): its code and, when it has one, its detail, cut and escaped.</summary>
        static string DescribeError(RqlError e)
        {
            if (string.IsNullOrEmpty(e.Detail)) return e.ToString();
            var detail = e.Detail!;
            var sb = new StringBuilder("error(").Append(e.Code).Append(": ");
            int end = detail.Length;
            if (end > ErrorDetailMaxUnits)
            {
                end = ErrorDetailMaxUnits;
                if (char.IsHighSurrogate(detail[end - 1])) end--; // never cut inside a surrogate pair
            }
            for (int i = 0; i < end; i++)
            {
                char c = detail[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            if (end < detail.Length) sb.Append('\u2026');
            return sb.Append(')').ToString();
        }

        /// <summary>
        /// Shortest text that parses back to the same double. "R" is not shortest on every runtime (Mono, used by Unity,
        /// prints 0.1 as 0.10000000000000001), so try 15 significant digits first.
        /// </summary>
        public static string FormatNumber(double d)
        {
            string s = "";
            for (int p = 15; p <= 17; p++)
            {
                s = d.ToString("G" + p, CultureInfo.InvariantCulture);
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var back) && back.Equals(d)) break;
            }
            return s;
        }

        /// <summary>
        /// Shortest text that parses back to the same float: 0.1f prints as 0.1 (not 0.100000001) and (float)Math.PI / 2 as
        /// 1.5707964 (not 1.57079637). Fewer than 6 digits never need a separate try: rounding to 6 digits already drops them.
        /// </summary>
        public static string FormatNumber(float f)
        {
            string s = "";
            for (int p = 6; p <= 9; p++)
            {
                s = f.ToString("G" + p, CultureInfo.InvariantCulture);
                if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var back) && back.Equals(f)) break;
            }
            return s;
        }
    }

    /// <summary>Reference equality for identity sets (cycles, distinct).</summary>
    internal sealed class RefEq : IEqualityComparer<object>
    {
        public static readonly RefEq Instance = new RefEq();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>
    /// Value of an object literal <c>{ key: expr, … }</c> (spec §4.5): an ordered string-keyed map. Writes coerce it into the
    /// target type: adapters first, then construction of the concrete type (<c>"$type"</c> selects a subtype) and member assignment.
    /// </summary>
    public sealed class ObjectValue : Dictionary<string, object?>
    {
        public ObjectValue() : base(StringComparer.Ordinal) { }
    }
}
