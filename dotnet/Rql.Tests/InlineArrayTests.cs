using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>[InlineArray] structs are lists of a fixed size (spec §1.1).</summary>
    public class InlineArrayTests
    {
        [InlineArray(3)] public struct Floats { private float _first; }
        [InlineArray(2)] public struct Texts { public string? First; }
        [InlineArray(2)] public struct Pairs { public Floats First; }
        [InlineArray(2)] public struct Generic<T> { public T First; }
        public class Owner { public Floats F; public Texts T; public Pairs P; public Generic<int?> G; public Floats? Maybe; public object? Any; }

        [Theory, InlineData(AccessorMode.Compiled), InlineData(AccessorMode.Reflection)]
        public void AreLists(AccessorMode mode)
        {
            var f = default(Floats);
            for (int i = 0; i < 3; i++) f[i] = i + 0.5f;
            var t = default(Texts);
            t[1] = "b";
            var o = new Owner { F = f, T = t, Any = f };
            o.P[1] = f;
            o.G[0] = 5;
            var e = new RqlEngine(mode);
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            const string shown = "[0.5,1.5,2.5]";
            Assert.Equal($"{{\"F\":{shown},\"T\":[null,\"b\"],\"P\":[[0,0,0],{shown}],\"G\":[5,null],\"Maybe\":null,\"Any\":{shown}}}", Json(e.Present(o).Items![0]));
            Assert.Equal("0.5 1.5 2.5", string.Join(" ", e.Present(f).Items!.Select(Json)));
            Assert.Equal($"{shown} 3 1.5 2.5 null 2.5 true true 4.5", string.Join(" ", e.Execute("o | select F F.Count F[1] F[-1] F[3] P[1][2] a = (F == [0.5, 1.5, 2.5]) b = (F == P[1]) c = F.sum($)").Rows![0].Select(Json)));
            Assert.True(e.Execute("o | get F | describe").Ok);
            Assert.Single(e.Execute("o | distinct F").Items!);
            // Taken as shown, of exactly that size.
            foreach (var (type, text, expected) in new (Type, string, string)[]
            {
                (typeof(Floats), shown, shown), (typeof(Floats?), shown, shown), (typeof(Floats?), "null", ""), (typeof(Pairs), $"[[0,0,0],{shown}]", $"[0,0,0] {shown}"), (typeof(Texts), "[null,\"b\"]", "null \"b\""), (typeof(Generic<int?>), "[5,null]", "5 null"),
                (typeof(Floats), "[1, 2]", "!expected 3 elements, got 2"), (typeof(Floats), "[1, 2, 3, 4]", "!expected 3 elements, got 4"), (typeof(Floats), "[1, 2, \"x\"]", "![2]: expected a number"), (typeof(Floats), "{First: 1}", "!an object literal cannot become float[3]"), (typeof(Floats), "5", "!expected float[3]"),
            })
            {
                if (!e.TryEvaluateValue(text, type, out var v, out var error)) { Assert.Equal((text, expected), (text, "!" + error)); continue; }
                Assert.Equal((text, expected), (text, v == null ? "" : type == typeof(Floats) || type == typeof(Floats?) ? Json(new System.Text.Json.Nodes.JsonArray(e.Present(v).Items!.Select(i => i?.DeepClone()).ToArray())) : string.Join(" ", e.Present(v).Items!.Select(Json))));
            }
            var set = e.Execute("o | set F = [7, 8, 9], P = [[1, 2, 3], F], Any = F", options: new QueryOptions { AllowMutation = true });
            Assert.True(set.Ok, set.Diagnostics.FirstOrDefault()?.Message);
            Assert.Equal((8f, 2f, 1.5f), (o.F[1], o.P[0][1], o.P[1][1]));
            Assert.Equal("readonly-member", e.Execute("o | set F[0] = 1", options: new QueryOptions { AllowMutation = true }).Diagnostics[0].Code);
            Assert.Contains("F float[3]", AgentFormat.TypeSchema(e, typeof(Owner)));
        }
    }
}
