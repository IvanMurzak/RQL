using System;
using System.Collections.Generic;
using System.Linq;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>Results (spec §6): what a tool returned, shown whole.</summary>
    public class ResultTests
    {
        public class Item { public int Id { get; set; } public string Name { get; set; } = ""; public int Price { get; set; } public Item? Part { get; set; } }
        public class Uid { [RqlId] public string Key { get; set; } = ""; public int N { get; set; } }
        public class Blank { public string? Id { get; set; } public int N { get; set; } }
        public class Holder { public object? V { get; set; } }
        public struct Wrap { public object? V { get; set; } }
        public class ByAdapter { public int Number { get; set; } public int N { get; set; } public object? Many { get; set; } }
        public class Living { public int N { get; set; } }
        public class Kept { public int Number { get; set; } public int N { get; set; } }
        public class Root { public List<object> All { get; } = new List<object>(); [RqlReference] public Item? Borrowed { get; set; } }

        private sealed class Identity : RqlTypeAdapter<ByAdapter> { protected override string? Id(ByAdapter o) => o.Number.ToString(); }
        private sealed class Liveness : RqlTypeAdapter<Living> { protected override bool? Alive(Living o) => o.N >= 0; }
        private sealed class Chosen : RqlTypeAdapter<Kept> { protected override void Members(MemberTable<Kept> m) => m.Identity("Number"); }

        private static RqlEngine Engine(Root? root = null, Func<string, string, object?>? resolve = null)
        {
            var e = new RqlEngine { ResolveStableRef = resolve };
            foreach (var a in new RqlTypeAdapter[] { new Identity(), new Liveness(), new Chosen() }) e.AddAdapter(a);
            if (root != null) e.AddSource("root", () => root);
            return e;
        }

        private static string Text(RqlEngine e, object? v) => "[" + string.Join(",", InTime(() => e.Present(v)).Items!.Select(Data)) + "]";

        private static Item Sword(int id = 7) => new Item { Id = id, Name = "Sword", Price = 5 };

        private static readonly string Twenty = string.Join(",", Enumerable.Range(0, 20));

        private const string SwordText = "{\"Id\":7,\"Name\":\"Sword\",\"Price\":5,\"Part\":null}";

        public static IEnumerable<object[]> Shapes => new (string name, Func<object> value, string shown)[]
        {
            ("object", () => Sword(), $"[{SwordText}]"),
            ("list", () => new[] { Sword(), Sword() }, $"[{SwordText},{SwordText}]"),
            ("nested", () => new Holder { V = Sword() }, $"[{{\"V\":{SwordText}}}]"),
            ("in a list", () => new Holder { V = new[] { Sword() } }, $"[{{\"V\":[{SwordText}]}}]"),
            ("in a map", () => new Dictionary<string, object> { ["a"] = Sword() }, $"[{{\"a\":{SwordText}}}]"),
            ("in a struct", () => new Wrap { V = Sword() }, $"[{{\"V\":{SwordText}}}]"),
            ("in its kind", () => new Item { Id = 1, Part = Sword() }, $"[{{\"Id\":1,\"Name\":\"\",\"Price\":0,\"Part\":{SwordText}}}]"),
            ("attribute", () => new Uid { Key = "k", N = 1 }, "[{\"Key\":\"k\",\"N\":1}]"),
            ("no id yet", () => new Holder { V = new Blank { N = 1 } }, "[{\"V\":{\"Id\":null,\"N\":1}}]"),
            // The host's own objects stay as they were: references with an identity member (top-level too) and from the fourth level
            // on, else their members with the limits of a query.
            ("chosen identity", () => new object[] { new Kept { Number = 3 }, new Holder { V = new Kept { Number = 4 } } }, "[{\"$ref\":\"Kept#3\"},{\"V\":{\"$ref\":\"Kept#4\"}}]"),
            ("identity adapter", () => new Holder { V = new ByAdapter { Number = 4 } }, "[{\"V\":{\"Number\":4,\"N\":0,\"Many\":null}}]"),
            ("identity adapter, deep", () => new Holder { V = new Holder { V = new Holder { V = new Holder { V = new ByAdapter { Number = 4 } } } } }, "[{\"V\":{\"V\":{\"V\":{\"V\":{\"$ref\":\"ByAdapter#4\"}}}}}]"),
            ("in a host object", () => new Holder { V = new object[] { new ByAdapter { Many = Enumerable.Range(0, 21) }, Enumerable.Range(0, 21) } }, $"[{{\"V\":[{{\"Number\":0,\"N\":0,\"Many\":[{Twenty},\"…+1\"]}},[{Twenty},20]]}}]"),
            ("liveness adapter", () => new Holder { V = new Living() }, "[{\"V\":{\"N\":0}}]"),
            ("dead", () => new Holder { V = new Living { N = -1 } }, "[{\"V\":null}]"),
        }.Select(c => new object[] { c.name, c.value, c.shown });

        [Theory, MemberData(nameof(Shapes))]
        public void DataIsShown(string name, Func<object> value, string shown)
        {
            // Without sources, with sources that do not hold it, with a host's own lookup that answers nothing, another or fails.
            foreach (var e in new[] { Engine(), Engine(new Root { All = { Sword(), new Holder() } }), Engine(null, (_, _) => null), Engine(null, (_, _) => Sword()), Engine(null, (_, _) => throw new InvalidOperationException()) })
                Assert.Equal((name, shown), (name, Text(e, value())));
            // Queries keep their compact form.
            var q = Engine();
            q.AddSource("v", () => new Holder { V = Sword() });
            Assert.Equal("{\"$ref\":\"Item#7\",\"name\":\"Sword\"}", Json(q.Execute("v | get V").Items![0]));
            Assert.Equal("{\"$ref\":\"Item#7\",\"name\":\"Sword\"}", Json(q.Present(Sword(), expand: 0).Items![0]));
        }

        // What ref() gives back is a reference where it is nested, and names its reference where it is the result.
        [Fact]
        public void WhatRefGivesBackStaysAReference()
        {
            var mine = Sword();
            var other = Sword(8);
            var root = new Root { All = { new Holder { V = mine }, 5, other }, Borrowed = Sword(9) };
            foreach (var e in new[] { Engine(root), Engine(null, (type, id) => type == "Item" && id == "7" ? mine : null) })
            {
                Assert.Equal("[{\"V\":[{\"$ref\":\"Item#7\",\"name\":\"Sword\"}]}]", Text(e, new Holder { V = new[] { mine } }));
                var top = e.Present(mine);
                Assert.Equal("{\"$ref\":\"Item#7\",\"Id\":7,\"Name\":\"Sword\",\"Price\":5,\"Part\":null}", Json(top.Items![0]));
                Assert.Equal("{$ref:Item#7,Id:7,Name:Sword,Price:5,Part:null}", AgentFormat.Cell(top.Items![0]));
                // A copy with the same id is not the object.
                Assert.Equal($"[{{\"V\":{SwordText}}}]", Text(e, new Holder { V = Sword() }));
            }
            // The search never follows what ref() does not follow.
            Assert.Equal("[{\"V\":" + SwordText.Replace(":7", ":9") + "}]", Text(Engine(root), new Holder { V = root.Borrowed }));
        }

        // Maps with keys of a summary or an error are maps.
        [Fact]
        public void MapsThatLookLikeSummaries()
        {
            var shown = InTime(() => Engine().Present(new Dictionary<string, object> { ["$ref"] = "x", ["a"] = 1 }));
            Assert.Equal("{$ref:x,a:1}", AgentFormat.Cell(shown.Items![0]));
            shown = InTime(() => Engine().Present(new Dictionary<string, object> { ["$error"] = "x", ["a"] = 1 }));
            Assert.Equal("{$error:x,a:1}", AgentFormat.Cell(shown.Items![0]));
        }

        public struct Level<T> { public T V { get; set; } }
        public class Chain { public Chain? Next { get; set; } public int N { get; set; } }

        private static Chain Links(int n) => n == 0 ? new Chain { N = 0 } : new Chain { N = n, Next = Links(n - 1) };

        // A small result is whole: every element and every level; one past the budget has the limits of a query.
        [Fact]
        public void SizeBoundsAResult()
        {
            var deep = new Level<Level<Level<Level<Level<int>>>>> { V = new Level<Level<Level<Level<int>>>> { V = new Level<Level<Level<int>>> { V = new Level<Level<int>> { V = new Level<int> { V = 5 } } } } };
            const string five = "{\"V\":{\"V\":{\"V\":{\"V\":{\"V\":5}}}}}";
            Assert.Equal($"[{five}]", Text(Engine(), deep));
            var hundred = Enumerable.Range(0, 100).ToArray();
            var all = "[" + string.Join(",", hundred) + "]";
            Assert.Equal($"[{{\"V\":{{\"a\":{all}}}}}]", Text(Engine(), new Holder { V = new Dictionary<string, int[]> { ["a"] = hundred } }));
            Assert.Equal(100, InTime(() => Engine().Present(hundred.ToDictionary(i => "k" + i))).Items![0]!.AsObject().Count);
            Assert.Equal(11, Text(Engine(), Links(10)).Split("\"Next\":{").Length);
            Assert.Equal(32, Text(Engine(), Links(100)).Split("\"N\"").Length - 2); // the deepest is a summary

            // Past the budget, whatever came first: the same limits everywhere in the result.
            const string filler = "0123456789";
            object Big(object v) => new object[] { new Holder { V = v }, new Holder { V = v }, string.Concat(Enumerable.Repeat(filler, 2000)) };
            var twenty = string.Join(",", hundred.Take(20));
            string Cut(object v) { var items = InTime(() => Engine().Present(Big(v))).Items!; Assert.Equal((3, Data(items[0])), (items.Count, Data(items[1]))); return Data(items[0]); }
            Assert.Equal($"{{\"V\":[{twenty},\"…+80\"]}}", Cut(hundred));
            Assert.Equal($"{{\"V\":[{twenty},\"…+80\"]}}", Cut(hundred.Where(_ => true)));
            Assert.Equal("{\"V\":{" + string.Join(",", hundred.Take(20).Select(i => $"\"k{i}\":{i}")) + ",\"…\":\"+80\"}}", Cut(hundred.ToDictionary(i => "k" + i)));
            Assert.Equal($"{{\"V\":{{\"a\":[{twenty},\"…+80\"]}}}}", Cut(System.Text.Json.JsonDocument.Parse($"{{\"a\":{all}}}")));
            Assert.Equal($"{{\"V\":[{twenty},\"…+80\"]}}", Cut(new Memory<int>(hundred)));
            Assert.Equal("{\"V\":{\"V\":{\"V\":\"…\"}}}", Cut(deep));
            Assert.Equal("{\"V\":{\"Next\":{\"Next\":{\"Next\":{\"$ref\":\"Chain@1\"},\"N\":8},\"N\":9},\"N\":10}}", Cut(Links(10)));
            Assert.Equal("{\"V\":{\"V\":{\"V\":{\"V\":\"int[][2]\"}}}}", Cut(new Holder { V = new Holder { V = new Holder { V = new[] { 1, 2 } } } }));
        }

        // However much there is to write, a result ends: long lists of long lists, wide and deep objects, no strings to count.
        [Fact]
        public void AResultIsBounded()
        {
            var wide = Enumerable.Range(0, 2000).Select(i => (object)Enumerable.Range(0, 2000).ToArray()).ToArray();
            Assert.InRange(Text(Engine(), new Holder { V = wide }).Length, 1_000, 20_000);
            Assert.InRange(Text(Engine(), wide).Length, 10_000, 70_000);
            object nested = 1;
            for (int i = 0; i < 12; i++) nested = Enumerable.Repeat(nested, 10).ToArray(); // 10^12 values
            Assert.InRange(Text(Engine(), new Holder { V = nested }).Length, 1_000, 600_000);
            // What is short still counts: references, empty JSON and memory, the names of a converter's object.
            var self = new Holder();
            self.V = Enumerable.Repeat(self, 60_000).ToArray();
            var flat = System.Text.Json.JsonDocument.Parse("[" + string.Join(",", Enumerable.Repeat("{}", 90_000)) + "]");
            foreach (var v in new object[] { Enumerable.Range(0, 50_000).Select(i => new Kept { Number = i }).ToArray(), self.V, flat, Enumerable.Repeat(new Memory<int>(), 90_000).ToArray() })
                Assert.InRange(Text(Engine(), new Holder { V = v }).Length, 30, 20_000);
            var q = Engine();
            q.AddSource("w", () => new Holder { V = new Wordy() });
            Assert.InRange(Json(q.Execute("w | select V").Rows![0][0]).Length, 10_000, 200_000);
            Assert.InRange(Json(q.Present(new Wordy()).Value).Length, 10_000, 200_000);
        }

        [System.Text.Json.Serialization.JsonConverter(typeof(WordyConverter))] public class Wordy { }
        public class WordyConverter : System.Text.Json.Serialization.JsonConverter<Wordy>
        {
            public override Wordy Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => new Wordy();
            public override void Write(System.Text.Json.Utf8JsonWriter writer, Wordy value, System.Text.Json.JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                for (int i = 0; i < 200_000; i++) writer.WriteNumber("k" + i, i);
                writer.WriteEndObject();
            }
        }

        // The search for references has a time of its own: it neither holds the result up nor takes the time its sequences may be read for.
        [Fact]
        public void TheSearchIsBounded()
        {
            static IEnumerable<object> Slow() { while (true) { System.Threading.Thread.Sleep(2); yield return new Holder(); } }
            var sequences = Engine();
            sequences.AddSource("s", () => new Holder { V = Slow() });
            sequences.AddSource("t", () => Slow());
            int asked = 0;
            var lookup = Engine(null, (_, _) => { asked++; System.Threading.Thread.Sleep(5); return null; });
            foreach (var e in new[] { sequences, lookup })
            {
                e.Defaults.TimeoutMs = 1000;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var shown = Data(e.Present(new Holder { V = Sword(), }).Items![0]);
                Assert.Equal($"{{\"V\":{SwordText}}}", shown);
                Assert.Equal(300, e.Present(Enumerable.Range(0, 300).Select(i => new Item { Id = i })).Items!.Count);
                Assert.EndsWith("99]}", Data(e.Present(new { A = Sword(), B = Enumerable.Range(0, 100).Where(_ => true) }).Items![0]));
                Assert.True(watch.ElapsedMilliseconds < 15_000, watch.ElapsedMilliseconds.ToString());
            }
            Assert.InRange(asked, 3, 100);
        }

        // Two objects with one reference: ref() gives back one of them, so only that one is shown by it.
        [Fact]
        public void AReferenceToAnotherObjectIsNoReference()
        {
            var (first, second) = (Sword(), Sword());
            var e = Engine(new Root { All = { first, second } });
            Assert.True(e.TryEvaluateValue("ref(\"Item#7\")", typeof(Item), out var found, out _));
            foreach (var v in new[] { first, second }) Assert.Equal(ReferenceEquals(v, found), Text(e, new Holder { V = v }).Contains("$ref"));
            foreach (var v in new[] { second, first }) Assert.Equal(ReferenceEquals(v, found), Text(e, v).Contains("$ref"));
            Assert.Single(Text(e, new Holder { V = new[] { first, second, first, second } }).Split("$ref").Skip(2)); // in one result
        }

        [Fact]
        public void ADestroyedValueIsNullAtTheTopToo()
        {
            foreach (var v in new object[] { new Living { N = -1 }, new Wordy() })
            {
                var e = Engine();
                e.IsAlive = o => !(o is Wordy);
                Assert.Equal((true, "null"), (e.Present(v).HasValue, Json(e.Present(v).Value)));
            }
        }
    }
}
