#pragma warning disable CS8714 // keys of nullable types are tested
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>A map's key has one text: the one results show is the one a literal and a path name it by (spec §6, §8).</summary>
    public class MapKeyTests
    {
        [Flags] public enum Sides { Left = 1, Right = 2 }
        public struct Cell { public int X { get; set; } public int Y { get; set; } public override string ToString() => $"Cell {X}:{Y}"; }
        public struct Nested { public Cell At { get; set; } public string Tag { get; set; } }
        public struct HostText { public int N; }
        public class Node { public string Guid = ""; public string Name { get; set; } = ""; }
        public class Plain { public int N { get; set; } }
        public record Named(string Text) { public override string ToString() => "named " + Text; }
        public class Owner { public IDictionary? M { get; set; } public int Hits { get; set; } public int Fails { get => 0; set => throw new InvalidOperationException("no"); } }

        private sealed class NodeAdapter : RqlTypeAdapter<Node>
        {
            protected override string? Id(Node n) => n.Guid;
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                result = null;
                reason = "no such node";
                return AdapterOutcome.Failed;
            }
        }

        private static readonly Node Lamp = new Node { Guid = "g1", Name = "Lamp" };
        private static readonly Plain Handle = new Plain { N = 4 };

        private static RqlEngine Engine(Owner? o = null, AccessorMode mode = AccessorMode.Compiled)
        {
            var e = new RqlEngine(mode);
            e.AddAdapter(new VectorAdapter());
            e.AddAdapter(new NodeAdapter());
            e.ResolveStableRef = (type, id) => id == "g1" ? Lamp : null;
            e.Mutations.Enabled = true;
            e.Mutations.CoerceText = (t, text) => t == typeof(HostText) && text.StartsWith("host ", StringComparison.Ordinal) ? new HostText { N = int.Parse(text.Substring(5)) } : (object?)null;
            e.AddSource("o", () => o);
            return e;
        }

        public static IEnumerable<object[]> Keys => new (object key, string text)[]
        {
            ("a b", "a b"), (5, "5"), (-5L, "-5"), (9007199254740993L, "9007199254740993"), (1.5, "1.5"), (0.1f, "0.1"), (0.1234567890123456789m, "0.1234567890123456789"), ((Half)1.5, "1.5"), (new BigInteger(7), "7"),
            (true, "true"), (false, "false"), ('x', "x"), (DayOfWeek.Friday, "Friday"), (Sides.Left | Sides.Right, "Left, Right"), ((Sides)0, "0"), ((Sides)8, "8"),
            (new DateTime(2020, 1, 2), "2020-01-02T00:00:00.0000000"), (TimeSpan.FromMinutes(90), "01:30:00"), (Guid.Empty, "00000000-0000-0000-0000-000000000000"), (new Version(1, 2), "1.2"), (new Uri("/a?b#c", UriKind.Relative), "/a?b#c"),
            (new Vector3(1, 2.5f, 3), "(1, 2.5, 3)"), (new Cell { X = 1, Y = 2 }, "{\"X\":1,\"Y\":2}"), (new Nested { At = new Cell { X = 1 }, Tag = "é\"'" }, "{\"At\":{\"X\":1,\"Y\":0},\"Tag\":\"é\\\"'\"}"),
            ((1, "a"), "{\"Item1\":1,\"Item2\":\"a\"}"), (Lamp, "Node#g1"), (Handle, "Plain@"),
        }.Select(k => new object[] { k.key, k.text });

        [Theory, MemberData(nameof(Keys))]
        public void AKeyIsNamedByTheTextItIsShownAs(object key, string text)
        {
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
            {
                var type = typeof(Dictionary<,>).MakeGenericType(key.GetType(), typeof(int));
                var map = (IDictionary)Activator.CreateInstance(type)!;
                map[key] = 5;
                var o = new Owner { M = map };
                var e = Engine(o, mode);
                var shown = e.Present(map).Items!.Single()!.AsObject();
                var name = shown.Single().Key;
                Assert.Equal(text, text.EndsWith('@') ? name.Substring(0, text.Length) : name);
                Assert.Equal(Json(shown), Json(e.Execute("o | select M").Rows![0][0]));
                // As a literal, also nullable, read by its path and by what $path says, and set by it.
                Assert.True(e.TryEvaluateValue(Json(shown), type, out var again, out var error), error);
                Assert.Equal((1, 5), (((IDictionary)again!).Count, ((IDictionary)again)[key]));
                if (key.GetType().IsValueType)
                {
                    var nullable = typeof(Dictionary<,>).MakeGenericType(typeof(Nullable<>).MakeGenericType(key.GetType()), typeof(int));
                    Assert.True(e.TryEvaluateValue(Json(shown), nullable, out again, out error), error);
                    Assert.Equal(5, ((IDictionary)again!)[key]);
                }
                var literal = JsonValue.Create(name)!.ToJsonString();
                Assert.Equal("5", Json(e.Execute($"o | select M[{literal}]").Rows![0][0]));
                Assert.True(e.Mutate($"o | set M[{literal}] = 6").Ok);
                Assert.Equal(6, map[key]);
                Assert.True(e.Mutate($"o | where has(M[{literal}]) | get M | where Value == 6 | set Value = 7").Ok);
                Assert.Equal(7, map[key]);
            }
        }

        [Fact]
        public void KeysThatAreNoTextAreRefused()
        {
            var e = Engine();
            foreach (var (type, key) in new[] { (typeof(Vector3), "(1, 2)"), (typeof(Cell), "Cell 1:2"), (typeof(Cell), "{\"Z\":1}"), (typeof(Cell), "{"), (typeof(bool), "yes"), (typeof(char), "ab"), (typeof(Node), "Node#gone"), (typeof(Node), "Lamp"), (typeof(Sides), "Top"), (typeof(Plain), "5"), (typeof(Named), "named a"), (typeof(int), "1.5") })
            {
                Assert.False(e.TryEvaluateValue($"{{{JsonValue.Create(key)!.ToJsonString()}: 1}}", typeof(Dictionary<,>).MakeGenericType(type, typeof(int)), out _, out var error), type.Name);
                Assert.StartsWith($"invalid key '{key}' for Dictionary<", error);
            }
            // The host's text form; a class that says what it is keeps its own text.
            Assert.True(e.TryEvaluateValue("{\"host 7\": 1}", typeof(Dictionary<HostText, int>), out var v, out _));
            Assert.Equal(7, ((Dictionary<HostText, int>)v!).Keys.Single().N);
            Assert.Equal("{\"named a\":1}", Json(e.Present(new Dictionary<Named, int> { [new Named("a")] = 1 }).Items![0]));
        }

        public class Built { public static int Made; public Built() { Made++; } public string? N { get; set; } }
        private sealed class Listed : RqlTypeAdapter<HostText> { protected override JsonNode? Encode(HostText v, EncodeContext c) => new JsonArray(v.N, v.N); }

        public struct Deep { public Nested B { get; set; } public Inner C { get; set; } }
        public struct Inner { public Innermost D { get; set; } }
        public struct Innermost { public int X { get; set; } public int[]? Many { get; set; } }

        // A key has the same text in any result and for a path: whole, however deep, long or far down the map; a displayed text finds the
        // key it displays; a key made for a path is one key.
        [Fact]
        public void KeysAreWhole()
        {
            var o = new Owner();
            var e = Engine(o);
            e.Defaults.TimeoutMs = 30_000;
            QueryResult Set(string q) => e.Mutate("o | set " + q);
            string Text(object key) => JsonValue.Create(e.Present(new Dictionary<object, int> { [key] = 1 }).Items![0]!.AsObject().Single().Key)!.ToJsonString();
            var deep = Enumerable.Range(0, 3).Select(i => new Deep { C = new Inner { D = new Innermost { X = i, Many = Enumerable.Range(0, 30).ToArray() } } }).ToList();
            o.M = deep.ToDictionary(k => k, k => k.C.D.X);
            foreach (var k in deep) Assert.Equal(k.C.D.X.ToString(), Json(e.Execute($"o | select M[{Text(k)}]").Rows![0][0]));
            Assert.Equal("null", Json(e.Execute("o | select M[\"{\\\"B\\\":{\\\"At\\\":\\\"…\\\"}}\"]").Rows![0][0]));
            o.M = Enumerable.Range(0, 101_000).ToDictionary(i => new Cell { X = i }, i => i);
            Assert.Equal("100500", Json(e.Execute($"o | select M[{Text(new Cell { X = 100_500 })}]").Rows![0][0]));
            o.M = new Dictionary<Vector3, int> { [new Vector3(1 / 3f, 0, 0)] = 5 };
            Assert.Equal("5", Json(e.Execute("o | select M[\"(0.333333, 0, 0)\"]").Rows![0][0]));
            Assert.True(Set("M[\"(0.333333, 0, 0)\"] = 9").Ok);
            Assert.Single(o.M);
            o.M = new Dictionary<Built, int>();
            Assert.False(Set("M[\"{\\\"N\\\":\\\"a\\\"}\"] = 5, Hits = null").Ok);
            Assert.True(Set("M[\"{\\\"N\\\":\\\"a\\\"}\"] = 5").Ok);
            Assert.Equal((1, 5), (o.M.Count, o.M.Values.Cast<int>().Single()));
            Assert.Contains("rolled back", Set("M[\"{\\\"N\\\":\\\"b\\\"}\"] = 5, Fails = 1").Diagnostics[0].Message);
            Assert.Single(o.M);
        }

        // A path builds nothing and asks no policy; keys an adapter encodes as a list stay apart; $path is the path.
        [Fact]
        public void PathsFindKeys()
        {
            var o = new Owner { M = new Dictionary<Built, int> { [new Built { N = "a" }] = 5 } };
            var e = Engine(o);
            e.Mutations.CanWrite = (_, _) => false;
            Built.Made = 0;
            Assert.Equal("null", Json(e.Execute("o | select M[\"{\\\"N\\\":\\\"a\\\"}\"]").Rows![0][0]));
            o.M = new Dictionary<Cell, int> { [new Cell { X = 1 }] = 6 };
            Assert.Equal("6", Json(e.Execute("o | select M[\"{\\\"X\\\":1,\\\"Y\\\":0}\"]").Rows![0][0]));
            Assert.Equal(0, Built.Made);
            o.M = new Dictionary<Nested, int> { [new Nested { Tag = "a\"b\\c\n" }] = 7 };
            var path = (string)e.Execute("o | get M | select $path").Rows![0][0]!;
            Assert.Equal("7", Json(e.Execute(path.Replace("o.M", "o | get M").Replace("[", "[").Replace("o | get M", "o | select M")).Rows![0][0]));
            e.AddAdapter(new Listed());
            Assert.Equal("{\"[1,1]\":1,\"[2,2]\":2}", Json(e.Present(new Dictionary<HostText, int> { [new HostText { N = 1 }] = 1, [new HostText { N = 2 }] = 2 }).Items![0]));
            // Computed keys.
            foreach (var (map, key) in new (IDictionary, string)[] { (new Dictionary<bool, int> { [true] = 5 }, "true"), (new Dictionary<bool, int> { [true] = 5 }, "1 < 2"), (new Dictionary<Half, int> { [(Half)1.5] = 5 }, "1.5"), (new Dictionary<Half, int> { [(Half)1.5] = 5 }, "1 + 0.5"), (new Dictionary<int?, int> { [3] = 5 }, "1 + 2") })
            {
                o.M = map;
                Assert.Equal((key, "5"), (key, Json(e.Execute($"o | select M[({key})]").Rows![0][0])));
            }
        }

        [System.Text.Json.Serialization.JsonConverter(typeof(CodeConverter))] public struct Code { public string Text; }
        public sealed class CodeConverter : System.Text.Json.Serialization.JsonConverter<Code>
        {
            public static int Reads;
            public override Code Read(ref System.Text.Json.Utf8JsonReader r, Type t, System.Text.Json.JsonSerializerOptions o) { Reads++; return new Code { Text = r.GetString()! }; }
            public override void Write(System.Text.Json.Utf8JsonWriter w, Code v, System.Text.Json.JsonSerializerOptions o) => w.WriteStringValue(v.Text);
        }

        // A key with a converter is found by the text it is shown as; only a write that adds one has the converter make it.
        [Fact]
        public void AReadRunsNoConverterOfAKey()
        {
            var map = new Dictionary<Code, int> { [new Code { Text = "a" }] = 5 };
            var o = new Owner { M = map };
            var e = Engine(o);
            CodeConverter.Reads = 0;
            Assert.Equal("5", Json(e.Execute("o | select M[\"a\"]").Rows![0][0]));
            Assert.Equal("null", Json(e.Execute("o | select M[\"b\"]").Rows![0][0]));
            Assert.Equal("false", Json(e.Execute("o | select has(M[\"b\"])").Rows![0][0]));
            Assert.True(e.Mutate("o | set M[\"a\"] = 6").Ok);
            Assert.Equal(0, CodeConverter.Reads);
            Assert.True(e.Mutate("o | set M[\"b\"] = 7").Ok);
            Assert.Equal((6, 7, 2), (map[new Code { Text = "a" }], map[new Code { Text = "b" }], map.Count));
        }

        public class Calls { public string? Got; [RqlCallable] public void Take(Dictionary<string, int> m) => Got = "text"; [RqlCallable] public void Take(Dictionary<Vector3, int> m) => Got = "vector"; [RqlCallable] public void Some(Dictionary<int?, int> m) => Got = "int?"; [RqlCallable] public void Some(Dictionary<string, int> m) => Got = "text"; [RqlCallable] public void Only(Dictionary<Vector3, int> m) => Got = m.Keys.Single().ToString(); }

        // A key's text chooses no overload that a map of texts takes.
        [Fact]
        public void OverloadsOfMaps()
        {
            var c = new Calls();
            var e = Engine();
            e.AddSource("c", () => c);
            foreach (var (call, got) in new[] { ("Take({\"(1, 2, 3)\": 1})", "text"), ("Some({\"1\": 2})", "text"), ("Only({\"(1, 2, 3)\": 1})", new Vector3(1, 2, 3).ToString()) })
            {
                var r = e.Mutate("c | call " + call);
                Assert.Equal((true, got), (r.Ok, c.Got));
            }
        }

        public class Town { public string Name { get; set; } = ""; public int Reads; public Dictionary<Road, int> Roads { get; } = new Dictionary<Road, int>(); public int Secret { get { Reads++; return 1; } } }
        public struct Road { public Town To { get; set; } public int Km { get; set; } }
        public struct Loop { public Dictionary<Loop, int>? In { get; set; } public int N { get; set; } public override bool Equals(object? o) => o is Loop l && l.N == N; public override int GetHashCode() => N; }
        public struct Wide { public int[] Many { get; set; } }
        private sealed class Failing : IEqualityComparer<Vector3> { public bool On; public bool Equals(Vector3 a, Vector3 b) => a == b; public int GetHashCode(Vector3 v) => On ? throw new InvalidOperationException("cmp") : 0; }

        // A key never reads into the graph: objects in it are references, what holds itself ends, what is too long is shortened.
        [Fact]
        public void KeysEnd()
        {
            var o = new Owner();
            var e = Engine(o);
            Town a = new Town { Name = "a" }, b = new Town { Name = "b" };
            a.Roads[new Road { To = b, Km = 1 }] = 5;
            b.Roads[new Road { To = a, Km = 2 }] = 6;
            o.M = a.Roads;
            var shown = InTime(() => Json(e.Execute("o | select M").Rows![0][0]));
            Assert.StartsWith("{\"{\\\"To\\\":{\\\"$ref\\\":\\\"Town@", shown);
            Assert.EndsWith(",\\\"name\\\":\\\"b\\\"},\\\"Km\\\":1}\":5}", shown);
            Assert.Equal((0, 0), (a.Reads, b.Reads));
            Assert.Equal(shown, Json(InTime(() => e.Present(a.Roads)).Items![0]));
            var key = JsonValue.Create(JsonNode.Parse(shown)!.AsObject().Single().Key)!.ToJsonString();
            Assert.Equal("5", Json(e.Execute($"o | select M[{key}]").Rows![0][0]));
            var loop = new Dictionary<Loop, int>();
            loop[new Loop { In = loop, N = 3 }] = 7;
            Assert.Equal("{\"{\\\"In\\\":{\\\"{\\\\\\\"In\\\\\\\":\\\\\\\"…\\\\\\\",\\\\\\\"N\\\\\\\":3}\\\":7},\\\"N\\\":3}\":7}", Json(InTime(() => e.Present(loop)).Items![0]));
            var wide = Json(InTime(() => e.Present(Enumerable.Range(0, 3).ToDictionary(i => new Wide { Many = Enumerable.Range(i, 10_000).ToArray() }, i => i))).Items![0]);
            Assert.Equal("{" + string.Join(",", Enumerable.Range(0, 3).Select(i => "\"{\\\"Many\\\":[" + string.Join(",", Enumerable.Range(i, 20)) + ",\\\"…+9980\\\"]}\":" + i)) + "}", wide);
            var comparer = new Failing();
            o.M = new Dictionary<Vector3, int>(comparer) { [new Vector3(1, 0, 0)] = 1 };
            comparer.On = true;
            foreach (var q in new[] { "o | select M[\"(1, 0, 0)\"]", "o | set M[\"(1, 0, 0)\"] = 2" })
                Assert.Equal("getter-threw", e.Execute(q, options: new QueryOptions { AllowMutation = q.Contains("set") }).Diagnostics[0].Code);
        }
    }
}
