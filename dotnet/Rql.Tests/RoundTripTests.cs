using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// What a result shows of a value is that value as an argument: for generated values of generated types, `argument(result(v))`
    /// is v, or it is refused; it is never another value. The refusals are the known asymmetries (<see cref="Known"/>).
    /// </summary>
    public class RoundTripTests
    {
        [Flags] public enum Sides { Left = 1, Right = 2, Top = 4 }
        public enum Tone : byte { Low = 3, High = 200 }
        public class Item { public int Id { get; set; } public string? Name { get; set; } public decimal Price { get; set; } public List<Item>? Parts { get; set; } public Dictionary<string, double>? Stats { get; set; } public Tone? Tone { get; set; } }
        public record Rec(int A, string? B, Cell C) { public DateTimeOffset? At { get; init; } }
        public struct Cell { public int X { get; set; } public long Y { get; set; } }
        public readonly record struct Pair(float A, char B);
        public struct Mixed { public Cell At; public Sides Sides { get; init; } public string? Text; public int[]? Numbers { get; set; } }
        public interface IAnimal { int Age { get; set; } }
        public abstract class Animal : IAnimal { public int Age { get; set; } }
        public class Dog : Animal { public string? Bark { get; set; } }
        public class Cat : IAnimal { public int Age { get; set; } public Guid Chip { get; set; } }
        public class Zoo { public IAnimal? First { get; set; } public List<Animal?>? Dogs { get; set; } public Dictionary<string, IAnimal?>? ByName { get; set; } public object? Any { get; set; } public object?[]? All { get; set; } public Item? Base { get; set; } }
        public class Better : Item { public int Extra { get; set; } }
        public class Named { [RqlId] public Guid Key { get; set; } public (int, string?) Both; public BigInteger Big { get; set; } }
        [System.Runtime.CompilerServices.InlineArray(3)] public struct Three { private short _first; }

        // ------------------------------------------------------------ values

        private sealed class Gen
        {
            private readonly Random _r;
            public Gen(int seed) { _r = new Random(seed); }

            private static readonly Type[] Leaves =
            {
                typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(Half), typeof(Int128), typeof(UInt128), typeof(BigInteger),
                typeof(char), typeof(string), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly), typeof(Guid), typeof(Uri), typeof(Version), typeof(Sides), typeof(Tone),
                typeof(Vector3), typeof(Cell), typeof(Pair), typeof(Mixed), typeof(Item), typeof(Rec), typeof(Named), typeof(Three), typeof(Zoo),
            };

            private static readonly Type[] KeyTypes =
            {
                typeof(string), typeof(int), typeof(ulong), typeof(bool), typeof(char), typeof(double), typeof(float), typeof(decimal), typeof(Half), typeof(BigInteger), typeof(Guid), typeof(DateTime), typeof(TimeSpan), typeof(Sides), typeof(Tone), typeof(Vector3), typeof(Cell), typeof(Pair), typeof((int, string)),
            };

            public Type Type(int depth)
            {
                var leaf = Leaves[_r.Next(Leaves.Length)];
                if (depth == 0) return leaf;
                var inner = Type(depth - 1);
                switch (_r.Next(10))
                {
                    case 0: return typeof(List<>).MakeGenericType(inner);
                    case 1: return inner.MakeArrayType();
                    case 2: return inner.IsValueType && Nullable.GetUnderlyingType(inner) == null ? typeof(Nullable<>).MakeGenericType(inner) : inner;
                    case 3: return typeof(Dictionary<,>).MakeGenericType(KeyTypes[_r.Next(KeyTypes.Length)], inner);
                    case 4: return typeof(ValueTuple<,>).MakeGenericType(inner, leaf);
                    case 5: return typeof(IReadOnlyList<>).MakeGenericType(inner);
                    case 6: return typeof(KeyValuePair<,>).MakeGenericType(leaf, inner);
                    case 7: return inner.IsArray ? inner : inner.MakeArrayType(2);
                    case 8: return typeof(Tuple<,>).MakeGenericType(inner, leaf);
                    default: return leaf;
                }
            }

            public object? Value(Type t, int depth = 0)
            {
                if (Nullable.GetUnderlyingType(t) is Type under) return _r.Next(4) == 0 ? null : Value(under, depth);
                if (!t.IsValueType && depth > 0 && _r.Next(8) == 0) return null;
                if (t == typeof(bool)) return _r.Next(2) == 0;
                if (t == typeof(string)) return Text();
                if (t == typeof(char)) return Char();
                if (t == typeof(byte)) return (byte)_r.Next(256);
                if (t == typeof(sbyte)) return (sbyte)_r.Next(-128, 128);
                if (t == typeof(short)) return (short)_r.Next(short.MinValue, short.MaxValue);
                if (t == typeof(ushort)) return (ushort)_r.Next(ushort.MaxValue);
                if (t == typeof(int)) return _r.Next(3) == 0 ? _r.Next(10) : _r.Next(int.MinValue, int.MaxValue);
                if (t == typeof(uint)) return (uint)_r.NextInt64(uint.MaxValue);
                if (t == typeof(long)) return _r.NextInt64(long.MinValue, long.MaxValue);
                if (t == typeof(ulong)) return (ulong)_r.NextInt64(long.MinValue, long.MaxValue);
                if (t == typeof(Int128)) return new Int128((ulong)_r.NextInt64(), (ulong)_r.NextInt64()) * (_r.Next(2) == 0 ? 1 : -1);
                if (t == typeof(UInt128)) return new UInt128((ulong)_r.NextInt64(), (ulong)_r.NextInt64());
                if (t == typeof(BigInteger)) return new BigInteger(_r.NextInt64()) * _r.NextInt64() * _r.NextInt64(-5, 5);
                if (t == typeof(float)) return _r.Next(3) switch { 0 => (float)_r.Next(-9, 9), 1 => _r.NextSingle(), _ => Finite(BitConverter.Int32BitsToSingle(_r.Next(int.MinValue, int.MaxValue))) };
                if (t == typeof(double)) return _r.Next(3) switch { 0 => (double)_r.Next(-9, 9), 1 => _r.NextDouble(), _ => Finite(BitConverter.Int64BitsToDouble(_r.NextInt64(long.MinValue, long.MaxValue))) };
                if (t == typeof(Half)) { var h = BitConverter.Int16BitsToHalf((short)_r.Next(short.MinValue, short.MaxValue)); return Half.IsFinite(h) ? h : (Half)0.5; }
                if (t == typeof(decimal)) return new decimal(_r.Next(int.MinValue, int.MaxValue), _r.Next(2) == 0 ? 0 : _r.Next(), _r.Next(2) == 0 ? 0 : _r.Next(), _r.Next(2) == 0, (byte)_r.Next(29));
                if (t == typeof(DateTime)) return new DateTime(_r.NextInt64(DateTime.MaxValue.Ticks), (DateTimeKind)_r.Next(2));
                if (t == typeof(DateTimeOffset)) return new DateTimeOffset(_r.NextInt64(TimeSpan.TicksPerDay * 400, DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay * 400), TimeSpan.FromMinutes(_r.Next(-800, 800)));
                if (t == typeof(TimeSpan)) return new TimeSpan(_r.Next(2) == 0 ? _r.NextInt64(long.MinValue, long.MaxValue) : _r.Next());
                if (t == typeof(DateOnly)) return DateOnly.FromDayNumber(_r.Next(DateOnly.MaxValue.DayNumber));
                if (t == typeof(TimeOnly)) return new TimeOnly(_r.NextInt64(TimeOnly.MaxValue.Ticks));
                if (t == typeof(Guid)) { var b = new byte[16]; _r.NextBytes(b); return new Guid(b); }
                if (t == typeof(Uri)) return _r.Next(2) == 0 ? new Uri("https://example.com/a?b=" + _r.Next() + "#c") : new Uri("rel/x y", UriKind.Relative);
                if (t == typeof(Version)) return new Version(_r.Next(9), _r.Next(9), _r.Next(9));
                if (t == typeof(Sides)) return (Sides)_r.Next(-1, 10);
                if (t == typeof(Tone)) return (Tone)_r.Next(256);
                if (t == typeof(Vector3)) return new Vector3(_r.Next(-99, 99), _r.Next(99) / 4f, _r.Next(9));
                if (t == typeof(Three)) { var three = default(Three); for (int i = 0; i < 3; i++) three[i] = (short)_r.Next(short.MaxValue); return three; }
                if (t == typeof(Cell)) return new Cell { X = _r.Next(), Y = _r.NextInt64() };
                if (t == typeof(Pair)) return new Pair((float)Value(typeof(float))!, Char());
                if (t == typeof(Mixed)) return new Mixed { At = (Cell)Value(typeof(Cell))!, Sides = (Sides)_r.Next(8), Text = Text(), Numbers = (int[]?)Value(typeof(int[]), 1) };
                if (t == typeof(Rec)) return new Rec(_r.Next(), _r.Next(3) == 0 ? null : Text(), (Cell)Value(typeof(Cell))!) { At = (DateTimeOffset?)Value(typeof(DateTimeOffset?)) };
                if (t == typeof(Named)) return new Named { Key = (Guid)Value(typeof(Guid))!, Both = (_r.Next(), Text()), Big = (BigInteger)Value(typeof(BigInteger))! };
                if (t == typeof(IAnimal)) return _r.Next(2) == 0 ? Value(typeof(Dog)) : Value(typeof(Cat));
                if (t == typeof(Animal) || t == typeof(Dog)) return new Dog { Age = _r.Next(99), Bark = Text() };
                if (t == typeof(Cat)) return new Cat { Age = _r.Next(99), Chip = (Guid)Value(typeof(Guid))! };
                if (t == typeof(object)) return _r.Next(5) switch { 0 => Value(typeof(Dog)), 1 => Value(typeof(Cell)), 2 => Text(), 3 => _r.Next(2) == 0, _ => null };
                if (t == typeof(Zoo))
                    return new Zoo
                    {
                        First = (IAnimal?)Value(typeof(IAnimal), 1), Dogs = (List<Animal?>?)Value(typeof(List<Animal>), 1), ByName = (Dictionary<string, IAnimal?>?)Value(typeof(Dictionary<string, IAnimal>), 1), Any = Value(typeof(object), 1),
                        All = (object?[]?)Value(typeof(object[]), 1), Base = _r.Next(2) == 0 ? null : new Better { Id = _r.Next(), Name = Text(), Extra = 3 },
                    };
                if (t == typeof(Item))
                    return new Item
                    {
                        Id = _r.Next(), Name = Text(), Price = (decimal)Value(typeof(decimal))!, Tone = (Tone?)Value(typeof(Tone?)), Stats = (Dictionary<string, double>?)Value(typeof(Dictionary<string, double>), 1),
                        Parts = depth > 2 || _r.Next(2) == 0 ? null : (List<Item>?)Value(typeof(List<Item>), depth + 1),
                    };
                if (t.IsArray && t.GetArrayRank() == 2)
                {
                    var grid = Array.CreateInstance(t.GetElementType()!, _r.Next(1, 3), _r.Next(1, 3));
                    foreach (var at in from i in Enumerable.Range(0, grid.GetLength(0)) from j in Enumerable.Range(0, grid.GetLength(1)) select (i, j)) grid.SetValue(Value(t.GetElementType()!, depth + 1), at.i, at.j);
                    return grid;
                }
                if (t.IsArray || t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(List<>) || t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
                {
                    var element = t.IsArray ? t.GetElementType()! : t.GetGenericArguments()[0];
                    var items = Enumerable.Range(0, _r.Next(_r.Next(5) == 0 ? 40 : 4)).Select(_ => Value(element, depth + 1)).ToArray();
                    if (t.IsArray) { var array = Array.CreateInstance(element, items.Length); for (int i = 0; i < items.Length; i++) array.SetValue(items[i], i); return array; }
                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
                    foreach (var i in items) list.Add(i);
                    return list;
                }
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    var map = (IDictionary)Activator.CreateInstance(t)!;
                    for (int i = _r.Next(3); i > 0; i--) map[Value(t.GetGenericArguments()[0], 0)!] = Value(t.GetGenericArguments()[1], depth + 1);
                    return map;
                }
                return Activator.CreateInstance(t, t.GetGenericArguments().Select(a => Value(a, depth + 1)).ToArray());
            }

            private static float Finite(float f) => float.IsFinite(f) ? f : 1.5f;
            private static double Finite(double d) => double.IsFinite(d) ? d : 1.5;

            private static readonly string Chars = "aZ0 \"'\\/|{}[],:\n\r\t\b\f\u0001\u007fé漢$" + (char)0x2028;

            private char Char() => Chars[_r.Next(Chars.Length)];

            private string Text()
            {
                var words = new[] { "", "null", "true", "5", "-1.5", "a b", "ref(\"Item#1\")", "{a: 1}", "…", "Left, Right", "\ud83d\ude00", "C:\\x\\b", "C:/x", "\"q\"", "$ref", "a|b", " x ", "(1, 2, 3)" };
                if (_r.Next(2) == 0) return words[_r.Next(words.Length)];
                var sb = new StringBuilder();
                for (int i = _r.Next(6); i >= 0; i--) sb.Append(Char());
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------ equality of values

        private static bool Same(object? a, object? b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (TypeModel.IsScalarType(a.GetType())) return a is DateTime d ? b is DateTime e && d == e && d.Kind == e.Kind : a is DateTimeOffset o ? b is DateTimeOffset p && o.EqualsExact(p) : a is Uri u ? u.OriginalString == ((Uri)b).OriginalString : a.Equals(b);
            if (a is IDictionary m)
                return b is IDictionary n && m.Count == n.Count && m.Keys.Cast<object>().All(k => n.Contains(k) && Same(m[k], n[k]));
            if (a is Array x && b is Array y && x.Rank == y.Rank && Enumerable.Range(0, x.Rank).Any(r => x.GetLength(r) != y.GetLength(r))) return false;
            if (a is IEnumerable s)
            {
                var (l, r) = (s.Cast<object?>().ToList(), ((IEnumerable)b).Cast<object?>().ToList());
                return l.Count == r.Count && l.Zip(r).All(z => Same(z.First, z.Second));
            }
            if (a is Vector3) return a.Equals(b);
            if (a is Three three) { var other = (Three)b; return three[0] == other[0] && three[1] == other[1] && three[2] == other[2]; }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            return a.GetType() == b.GetType() && a.GetType().GetFields(flags).All(f => Same(f.GetValue(a), f.GetValue(b)));
        }

        // ------------------------------------------------------------ shown and taken

        private static string Rql(JsonNode? n) => n switch
        {
            null => "null",
            JsonArray a => "[" + string.Join(", ", a.Select(Rql)) + "]",
            JsonObject o => "{" + string.Join(", ", o.Select(kv => AgentFormat.Quote(kv.Key) + ": " + Rql(kv.Value))) + "}",
            JsonValue v when v.GetValueKind() == JsonValueKind.String => AgentFormat.Quote(v.GetValue<string>()),
            _ => n.ToJsonString(),
        };

        private static JsonNode? Shown(RqlEngine e, object? v)
        {
            var r = e.Present(v);
            Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
            if (r.HasValue) return r.Value;
            return v is IEnumerable && !(v is IDictionary) || v is Three ? new JsonArray(r.Items!.Select(i => i?.DeepClone()).ToArray()) : r.Items!.Single();
        }

        /// <summary>
        /// The refusals of what is shown, all of them clear: an empty key (§4.5 "Object literals"); in the agent text also a text that is
        /// exactly a marker ("…"), which says that something was left out. Not generated: cyclic graphs, the
        /// host's live objects (their $ref is taken by ref()), numbers beyond a double's range ("NaN", "Infinity"), delegates.
        /// </summary>
        private static bool Known(string error) => error.StartsWith("object keys must not be empty", StringComparison.Ordinal);

        [Fact]
        public void AnArgumentIsWhatTheResultShows()
        {
            var e = new RqlEngine();
            e.AddAdapter(new VectorAdapter());
            e.Mutations.Enabled = true;
            e.Defaults.MaxFullResultBytes = 1_000_000;
            var failures = new Dictionary<string, (int count, string example)>();
            for (int seed = 0; seed < 4000; seed++)
            {
                var gen = new Gen(seed);
                var type = gen.Type(seed % 4);
                var value = gen.Value(type);
                var shown = Shown(e, value);
                var text = Rql(shown);
                string? why = null;
                if (!e.TryEvaluateValue(text, type, out var again, out var error)) why = Known(error!) ? null : "refused: " + System.Text.RegularExpressions.Regex.Replace(error!, @"'[^']*'|\d+", "#");
                else if (!Same(value, again)) why = "another value";
                // The agent text of a value with parts is that value too; one of a scalar is its bare text, which a host gives as it is.
                var cell = AgentFormat.Cell(shown);
                if (why == null && shown is JsonObject or JsonArray)
                {
                    bool taken = e.TryEvaluateValue(cell, type, out again, out error);
                    if (taken ? !Same(value, again) : !Known(error!) && !error!.StartsWith("unexpected character '…'", StringComparison.Ordinal)) (why, text) = (taken ? "another value as agent text" : "refused as agent text", cell);
                }
                if (why == null) continue;
                failures[why] = (failures.TryGetValue(why, out var f) ? f.count + 1 : 1, f.example ?? $"seed {seed}: {TypeModel.FriendlyName(type)}: {error}: {text}");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures.OrderByDescending(f => f.Value.count).Select(f => $"{f.Value.count}× {f.Key}: {f.Value.example}")));
        }
    }
}
