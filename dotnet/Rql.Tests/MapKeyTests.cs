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
        public class Owner { public IDictionary? M { get; set; } public int Hits { get; set; } }

        private sealed class VectorAdapter : NumericTupleAdapter<Vector3>
        {
            protected override string Expected => "(x, y, z)";
            protected override int Width => 3;
            protected override float Part(Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;
            protected override Vector3? Make(float[] f) => f.Length == 3 ? new Vector3(f[0], f[1], f[2]) : null;
        }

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
                Assert.True(e.Execute($"o | set M[{literal}] = 6", options: new QueryOptions { AllowMutation = true }).Ok);
                Assert.Equal(6, map[key]);
                Assert.True(e.Execute($"o | where has(M[{literal}]) | get M | where Value == 6 | set Value = 7", options: new QueryOptions { AllowMutation = true }).Ok);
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

        public class Calls { public string? Got; [RqlCallable] public void Take(Dictionary<string, int> m) => Got = "text"; [RqlCallable] public void Take(Dictionary<Vector3, int> m) => Got = "vector"; [RqlCallable] public void Only(Dictionary<Vector3, int> m) => Got = m.Keys.Single().ToString(); }

        // A key's text chooses no overload that a map of texts takes.
        [Fact]
        public void OverloadsOfMaps()
        {
            var c = new Calls();
            var e = Engine();
            e.AddSource("c", () => c);
            foreach (var (call, got) in new[] { ("Take({\"(1, 2, 3)\": 1})", "text"), ("Only({\"(1, 2, 3)\": 1})", new Vector3(1, 2, 3).ToString()) })
            {
                var r = e.Execute("c | call " + call, options: new QueryOptions { AllowMutation = true });
                Assert.Equal((true, got), (r.Ok, c.Got));
            }
        }
    }
}
