using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>No value is longer than its size (spec §6 "Size of a value"), and what is left out is counted.</summary>
    public class ValueSizeTests
    {
        public class Part { public string name { get; set; } = "part"; public string displayName { get; set; } = "A part of a control"; public string shortDisplayName { get; set; } = "Part"; public string path { get; set; } = "/Touchscreen/touch/part"; public string format { get; set; } = "FLT"; public int offset { get; set; } = 12; public float lastValue { get; set; } = 0.25f; }
        public class Control { public Part a { get; } = new Part(); public Part b { get; } = new Part(); public Part c { get; } = new Part(); public Part d { get; } = new Part(); public Part e { get; } = new Part();  public string name { get; set; } = ""; public string displayName { get; set; } = ""; public string path { get; set; } = ""; public bool noisy { get; set; } public float[] state { get; set; } = new float[12]; public Dictionary<string, object> parts { get; } = new Dictionary<string, object>(); public List<Control> children { get; } = new List<Control>(); }
        public class Device { public string name { get; set; } = "Touchscreen"; public int deviceId { get; set; } = 18; public Control primaryTouch { get; set; } = Touch(0, 30); public List<Control> touches { get; } = Enumerable.Range(0, 20).Select(i => Touch(i, 30)).ToList(); public List<Control> children { get; } = Enumerable.Range(0, 20).Select(i => Touch(i, 30)).ToList(); public List<Control> allControls { get; } = Enumerable.Range(0, 30).Select(i => Touch(i, 30)).ToList(); public Control[] buttons { get; } = Enumerable.Range(0, 20).Select(i => Touch(i, 30)).ToArray(); public Dictionary<string, Control> byName { get; } = Enumerable.Range(0, 12).ToDictionary(i => "touch" + i, i => Touch(i, 30)); public string layout { get; set; } = "Touchscreen"; public bool enabled { get; set; } = true; }

        private static Control Touch(int n, int parts)
        {
            var c = new Control { name = "touch" + n, displayName = "Touch #" + n, path = "/Touchscreen/touch" + n };
            for (int i = 0; i < parts; i++) c.children.Add(new Control { name = "part" + i, displayName = "Part " + i, path = c.path + "/part" + i });
            for (int i = 0; i < 5; i++) c.parts["p" + i] = new Dictionary<string, object> { ["offset"] = i, ["size"] = 4, ["format"] = "FLT" };
            return c;
        }

        private static RqlEngine Engine(object? v = null)
        {
            var e = new RqlEngine();
            e.AddSource("v", () => v);
            return e;
        }

        private static long Size(JsonNode? n) => Encoding.UTF8.GetByteCount(Json(n));

        // Like an input device: every list and map is short and no level deep, the whole is large.
        [Fact]
        public void APresentedObjectIsBounded()
        {
            var e = Engine();
            e.Defaults.MaxValueBytes = e.Defaults.MaxOutputBytes = int.MaxValue / 8;
            long before = Size(e.Present(new Device()).Items![0]);
            Assert.True(before > 150_000, before.ToString());
            e = Engine();
            var r = e.Present(new Device());
            var shown = r.Items!.Single()!.AsObject();
            Assert.InRange(Size(shown), 16_384, e.Defaults.MaxValueBytes);
            Assert.True(AgentFormat.Render(r, OutputFormat.Table).Length < e.Defaults.MaxValueBytes + 1_000);
            // Every member is there, the small ones whole, also those after the large ones.
            Assert.Equal(new[] { "name", "deviceId", "primaryTouch", "touches", "children", "allControls", "buttons", "byName", "layout", "enabled" }, shown.Select(kv => kv.Key));
            Assert.Equal(("\"Touchscreen\"", "18", "\"Touchscreen\"", "true"), (Json(shown["name"]), Json(shown["deviceId"]), Json(shown["layout"]), Json(shown["enabled"])));
            // What is left out is counted and reported once, with where and how to read it.
            var touches = shown["touches"]!.AsArray();
            Assert.Equal("…+" + (20 - (touches.Count - 1)), touches[touches.Count - 1]!.GetValue<string>());
            var warning = Assert.Single(r.Diagnostics);
            Assert.Equal((DiagnosticSeverity.Warning, "output-truncated"), (warning.Severity, warning.Code));
            Assert.Contains("32768 bytes", warning.Message);
            Assert.Contains("touches", warning.Message);
            Assert.Contains("by path with a query", warning.Hint);
            Assert.Equal((1L, false), (r.Total ?? 1L, r.Truncated));
        }

        public class Doc { public int Id { get; set; } = 7; public string Text { get; set; } = new string('é', 40_000) + "😀"; public string End { get; set; } = "end"; }

        [Fact]
        public void TheHintNamesTheObject()
        {
            var doc = new Doc();
            var e = Engine(doc);
            var r = e.Present(doc);
            var text = r.Items![0]!["Text"]!.GetValue<string>();
            int kept = text.IndexOf('…');
            Assert.Equal(new string('é', kept) + "…+" + (40_002 - kept), text);
            Assert.Equal("end", r.Items[0]!["End"]!.GetValue<string>());
            Assert.Equal("read the rest in parts: ref(\"Doc#7\") | get Text | skip N | first M, a text by substring(text, start, length)", Assert.Single(r.Diagnostics).Hint);
            // As the hint says.
            Assert.Equal(new string('é', 2) + "😀", (string)e.Execute("ref(\"Doc#7\") | get (substring(Text, 39998))").Items![0]!);
            Assert.True(Size(r.Items[0]) <= 32_768);
        }

        public class Long { public string a { get; set; } = new string('a', 100_000); public string b { get; set; } = new string('b', 100_000); public List<string> Values => new List<string> { a, b }; }

        // A query's cell, item and scalar, a row of several, a receipt; a request's budget is the size; a host's own.
        [Fact]
        public void EveryResultIsBounded()
        {
            var v = new Long();
            var e = Engine(v);
            e.Mutations.Enabled = true;
            foreach (var q in new[] { "v | select a", "v | get a", "v | max a", "v | select $", "v | select [a, b]", "v | get Values | first 1" })
            {
                var r = e.Execute(q);
                var shown = r.HasValue ? r.Value : r.Rows != null ? r.Rows[0][0] : r.Items![0];
                Assert.Equal((q, true, "output-truncated"), (q, r.Ok, r.Diagnostics.Single().Code));
                Assert.InRange(Size(shown), 32_000, 32_768);
                Assert.Contains("budgets.maxOutputBytes", r.Diagnostics[0].Hint);
                Assert.Equal(100_002, Size(e.Execute("v | select a", new Budgets { MaxOutputBytes = 200_000 }).Rows![0][0]));
            }
            var row = e.Execute("v | select a b c=1 d=a e=b f=a").Rows![0];
            Assert.InRange(row.Sum(Size), 60_000, 65_536);
            Assert.Equal("1", Json(row[2]));
            Assert.InRange(Size(e.Execute("v | get a", new Budgets { MaxOutputBytes = 64 }).Items![0]), 1_000, 1_024);
            var receipt = e.Mutate("v | set a = \"x\"");
            Assert.Contains("not the change", Assert.Single(receipt.Diagnostics).Hint);
            e.Defaults.BudgetsAdjustable = false;
            e.Defaults.MaxValueBytes = 5_000;
            var small = e.Execute("v | select b");
            Assert.InRange(Size(small.Rows![0][0]), 4_900, 5_000);
            Assert.DoesNotContain("budgets", small.Diagnostics[0].Hint);
            // A presented item may always have what a result shows whole.
            Assert.Empty(e.Present(new[] { new string('x', 10_000) }).Diagnostics);
            Assert.Single(e.Present(new string('x', 50_000)).Diagnostics);
        }

        // What fits is as it was, however it is made of; whole items are dropped as before, which is no shortened value.
        [Fact]
        public void WhatFitsIsUnchanged()
        {
            var v = new { A = new string('a', 32_000), B = 1 };
            var r = Engine().Present(v);
            Assert.Empty(r.Diagnostics);
            Assert.Equal(32_000, r.Items![0]!["A"]!.GetValue<string>().Length);
            r = Engine().Present(Enumerable.Range(0, 5).Select(_ => new string('é', 10_000)).ToList());
            Assert.Equal((3, true, 5L), (r.Items!.Count, r.Truncated, r.Total)); // 20 002 bytes each, as JSON shows them
            Assert.Equal("output limited to 65536 bytes; 3 of 5 items returned", Assert.Single(r.Diagnostics).Message);
        }

        private sealed class Kept : RqlTypeAdapter<Doc>
        {
            public readonly JsonNode Node = new JsonArray(Enumerable.Range(0, 20_000).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
            public JsonNode? Other;
            protected override JsonNode? Encode(Doc value, EncodeContext context) => Other ?? Node;
        }

        // An adapter's JSON stays the adapter's; numbers are never a part of a number; keys never a part of a key.
        [Fact]
        public void WhatIsNotShortened()
        {
            var kept = new Kept();
            var e = Engine(new Doc());
            e.AddAdapter(kept);
            for (int i = 0; i < 2; i++) Assert.EndsWith("\"]", Json(e.Execute("v").Items![0]));
            Assert.Equal(20_000, kept.Node.AsArray().Count);
            kept.Other = JsonNode.Parse("{\"a\":1,\"a\":\"" + new string('x', 40_000) + "\"}");
            Assert.Matches("^\\{\"a\":\"x+…\\+\\d+\"\\}$", Json(e.Execute("v").Items![0]));
            kept.Other = JsonNode.Parse("[1," + new string('9', 40_000) + "]");
            Assert.Equal("[1,\"…\"]", Json(e.Execute("v").Items![0]));
            var keys = Json(Engine().Present(new Dictionary<string, int> { ["a"] = 1, [new string('k', 40_000)] = 2, ["b"] = 3 }).Items![0]);
            Assert.Equal("{\"a\":1,\"b\":3,\"…\":\"+1\"}", keys);
        }

        // The cells of a first row are shortened once, from what they are; an adapter's JSON in several of them stays whole.
        [Fact]
        public void ARowIsShortenedOnce()
        {
            var e = Engine(new Long());
            var r = e.Execute("v | select a b c=a");
            foreach (var cell in r.Rows![0])
            {
                var text = cell!.GetValue<string>();
                int kept = text.IndexOf('…');
                Assert.Equal("…+" + (100_000 - kept), text.Substring(kept));
            }
            Assert.Contains("cells of a row to 65536 together", Assert.Single(r.Diagnostics).Message);
            var adapter = new Kept { Other = new JsonArray(Enumerable.Range(0, 5000).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) };
            e = Engine(new Doc());
            e.AddAdapter(adapter);
            r = e.Execute("v | select a=$ b=$ c=$ d=$");
            Assert.Equal(Enumerable.Repeat(Json(r.Rows![0][0]), 4), r.Rows[0].Select(Json));
            Assert.Equal(5000, adapter.Other.AsArray().Count);
            adapter.Other = JsonNode.Parse("{\"a\":1,\"a\":\"" + new string('x', 30_000) + "\"}");
            r = e.Execute("v | select a=$ b=$ c=$");
            Assert.Equal((true, "output-truncated"), (r.Ok, Assert.Single(r.Diagnostics).Code));
            Assert.Matches("^\\{\"a\":\"x+…\\+\\d+\"\\}$", Json(r.Rows![0][0]));
        }

        private sealed class Breaks : IEnumerable<string>
        {
            private readonly int _after;
            public Breaks(int after) { _after = after; }
            public IEnumerator<string> GetEnumerator() { for (int i = 0; i < _after; i++) yield return new string('x', 100); throw new InvalidOperationException("broken"); }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public class Holder { public object? V { get; set; } }

        // What earlier limits or failures left out stays said; texts read in part count all of it.
        [Fact]
        public void WhatIsMissingIsCounted()
        {
            var e = Engine(new Holder { V = new Breaks(50) });
            var list = e.Execute("v | select V", new Budgets { MaxListItems = 1000, MaxOutputBytes = 2000 }).Rows![0][0]!.AsArray();
            Assert.Equal(("\"…+?\"", "{\"$error\":\"getter-threw\"}"), (Json(list[list.Count - 2]), Json(list[list.Count - 1])));
            e = Engine(new Holder { V = new Dictionary<string, object> { ["…"] = "user", ["a"] = new string('x', 2000), [new string('k', 1500)] = "z" } });
            Assert.EndsWith(",\"…\":\"+2\"}", Json(e.Execute("v | select V", new Budgets { MaxOutputBytes = 1024 }).Rows![0][0]));
            e = Engine(new Holder { V = new List<string> { new string('x', 2000), "…+many", "…+5x" } });
            Assert.EndsWith(",\"…+2\"]", Json(e.Execute("v | select V", new Budgets { MaxOutputBytes = 1024 }).Rows![0][0]));
            e = Engine(new Holder { V = new StringBuilder(new string('x', 20_000_000)) });
            var text = e.Execute("v | select V").Rows![0][0]!.GetValue<string>();
            Assert.Equal("…+" + (20_000_000 - text.IndexOf('…')), text.Substring(text.IndexOf('…')));
        }

        // The place in the hint is a path, whatever the member is called, and never long.
        [Theory, InlineData("in"), InlineData("True"), InlineData("été"), InlineData("a b"), InlineData("$path"), InlineData("a`b"), InlineData("plain"), InlineData("1x")]
        public void TheHintsPathIsRead(string key)
        {
            var e = Engine(new Dictionary<string, string> { [key] = new string('x', 40_000) });
            var hint = Assert.Single(e.Execute("v").Diagnostics).Hint!;
            var get = hint.Substring(hint.IndexOf("get ", StringComparison.Ordinal), hint.IndexOf(" | skip", StringComparison.Ordinal) - hint.IndexOf("get ", StringComparison.Ordinal));
            Assert.Equal("40000", Json(e.Execute($"v | {get.Replace("get ", "select n=(len(")}))").Rows![0][0]));
        }

        [Fact]
        public void LongNamesStayOutOfTheHint()
        {
            var r = Engine(new Dictionary<string, string> { [new string('k', 20_000)] = new string('x', 40_000) }).Execute("v");
            Assert.True(r.Diagnostics[0].Message.Length + r.Diagnostics[0].Hint!.Length < 500);
        }

        // Data that looks like an error is data.
        [Fact]
        public void OnlyFailuresAreKeptWhole()
        {
            foreach (var v in new object[] { new object[] { 1, new Dictionary<string, string> { ["$error"] = new string('x', 200_000) } }, new Dictionary<string, object> { ["a"] = 1, ["…"] = new Dictionary<string, string> { ["$error"] = new string('x', 200_000) } } })
                Assert.InRange(Size(Engine(new Holder { V = v }).Execute("v | select V").Rows![0][0]), 1, 32_768);
        }
    }
}
