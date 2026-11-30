using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using Rql.Execution;
using Rql.Parsing;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// Nothing an agent, a plan or a host's value nests may overflow the stack, which ends the process: every shape at every depth, on the small
    /// stacks of an engine's worker threads. What is too deep is an error, what is not still works.
    /// </summary>
    public class DepthTests
    {
        private static string Rep(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

        /// <summary>Texts of n levels.</summary>
        private static readonly Dictionary<string, Func<int, string>> Texts = new Dictionary<string, Func<int, string>>
        {
            ["method"] = n => "\"a\"" + Rep(".b()", n), ["method argument"] = n => Rep("a.b(", n) + "1" + Rep(")", n), ["function"] = n => Rep("len(", n) + "1" + Rep(")", n),
            ["member"] = n => "a" + Rep(".b", n), ["meta"] = n => "a" + Rep(".$type", n), ["index"] = n => "a" + Rep("[0]", n), ["computed index"] = n => "a" + Rep("[x]", n), ["nested index"] = n => Rep("a[", n) + "0" + Rep("]", n), ["member of call"] = n => "a" + Rep(".b().c", n),
            ["parenthesis"] = n => Rep("(", n) + "1" + Rep(")", n), ["list"] = n => Rep("[", n) + "1" + Rep("]", n), ["map"] = n => Rep("{a: ", n) + "1" + Rep("}", n), ["typed"] = n => Rep("{\"$type\": \"Node\", Next: ", n) + "null" + Rep("}", n), ["reference"] = n => Rep("{$ref: ", n) + "1" + Rep("}", n),
            ["mixed"] = n => Rep("[{a: (not -len(", n) + "1" + Rep("))}]", n), ["every operator"] = n => Rep("a or b and c == d + e * (", n) + "1" + Rep(")", n),
            ["not"] = n => Rep("not ", n) + "true", ["bang"] = n => Rep("!", n) + "true", ["minus"] = n => Rep("- ", n) + "a", ["or"] = n => "a" + Rep(" or a", n), ["and"] = n => "a" + Rep(" and a", n), ["plus"] = n => "1" + Rep(" + 1", n), ["times"] = n => "1" + Rep(" * 1", n), ["right"] = n => Rep("1 + (", n) + "1" + Rep(")", n),
            ["conditional"] = n => Rep("a ? 1 : ", n) + "2", ["condition"] = n => Rep("(", n) + "a" + Rep(" ? 1 : 2)", n), ["comparison"] = n => "a" + Rep(" == a", n), ["in"] = n => Rep("a in [", n) + "1" + Rep("]", n), ["lambda"] = n => Rep("a.any(", n) + "1" + Rep(")", n),
            ["open list"] = n => Rep("[", n), ["open map"] = n => Rep("{a:", n), ["open call"] = n => Rep("a(", n), ["open string"] = n => Rep("\"", n), ["backslashes"] = n => "\"" + Rep("\\\\", n) + "\"", ["reference name"] = n => "A#1" + Rep("(", n) + Rep(")", n),
            ["generic"] = n => "{\"$type\": \"" + Rep("List<", n) + "int" + Rep(">", n) + "\"}", ["arrays"] = n => "{\"$type\": \"List<int" + Rep("[]", n) + ">\"}", ["nullable"] = n => "{\"$type\": \"List<int" + Rep("?", n) + ">\"}", ["quoted"] = n => "\"" + Rep("{\\\"a\\\":", n) + "\"",
        };

        private static readonly Dictionary<string, Func<int, string>> Plans = new Dictionary<string, Func<int, string>>
        {
            ["args"] = n => Rep("{\"op\":\"not\",\"args\":[", n) + "{\"lit\":1}" + Rep("]}", n), ["on"] = n => Rep("{\"call\":\"b\",\"args\":[],\"on\":", n) + "{\"lit\":1}" + Rep("}", n), ["path"] = n => Rep("{\"path\":[\"a\"],\"on\":", n) + "{\"lit\":1}" + Rep("}", n),
            ["list"] = n => Rep("{\"list\":[", n) + "{\"lit\":1}" + Rep("]}", n), ["object"] = n => Rep("{\"object\":[{\"key\":\"a\",\"value\":", n) + "{\"lit\":1}" + Rep("}]}", n), ["arrays"] = n => Rep("[", n) + Rep("]", n), ["open"] = n => Rep("{\"on\":", n),
        };

        private static readonly int[] Depths = { 1, 20, 29, 30, 99, 102, 400, 3_000, 100_000 };

        public class Node { public Node? Next { get; set; } public object? Any { get; set; } public JsonNode? Json { get; set; } public Own? Own { get; set; } public List<object>? List { get; set; } }

        [JsonConverter(typeof(OwnConverter))] public class Own { public Own? Next; }
        public sealed class OwnConverter : JsonConverter<Own>
        {
            public override Own Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) { using var d = JsonDocument.ParseValue(ref r); return new Own { Next = d.RootElement.TryGetProperty("Next", out var n) ? n.Deserialize<Own>(o) : null }; }
            public override void Write(Utf8JsonWriter w, Own v, JsonSerializerOptions o) { w.WriteStartObject(); if (v.Next != null) { w.WritePropertyName("Next"); JsonSerializer.Serialize(w, v.Next, o); } w.WriteEndObject(); }
        }

        /// <summary>Whether it ends without an exception, on a stack of that many KB; what overflows ends the test run.</summary>
        private static void OnStack(int kb, Action run)
        {
            Exception? failed = null;
            var t = new Thread(() => { try { run(); } catch (Exception ex) { failed = ex; } }, kb * 1024);
            t.Start();
            Assert.True(t.Join(TimeSpan.FromSeconds(120)), "hung");
            if (failed != null) throw new Xunit.Sdk.XunitException(failed.ToString());
        }

        private static RqlEngine Engine()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.Defaults.TimeoutMs = 2_000;
            var node = new Node();
            e.AddSource("s", () => node);
            return e;
        }

        private static void Shown(QueryResult r)
        {
            Assert.DoesNotContain(r.Diagnostics, d => d.Code == "internal-error");
            AgentFormat.Render(r, OutputFormat.Table);
            r.ToJson();
        }

        public static IEnumerable<object[]> TextCases => from name in Texts.Keys from kb in new[] { 256, 1024 } select new object[] { name, kb };

        [Theory, MemberData(nameof(TextCases))]
        public void Text(string name, int kb) => OnStack(kb, () =>
        {
            var e = Engine();
            foreach (int n in Depths)
            {
                var text = Texts[name](n);
                foreach (var type in new[] { typeof(object), typeof(Node), typeof(string), typeof(JsonNode), typeof(Own), typeof(List<object>), typeof(Dictionary<string, object>) })
                    if (n <= 400 || type == typeof(object) || type == typeof(Node)) e.TryEvaluateValue(text, type, out _, out _);
                e.IsReference(text, typeof(object));
                foreach (var q in new[] { text, "s | where " + text, "s | select x = (" + text + ")", "s | set Any = " + text + ", Json = " + text, "s | set Next = " + text, "s; " + text })
                    Shown(e.Execute(q, options: new QueryOptions { AllowMutation = true, DryRun = true }));
                if (RqlParser.TryParse("s | where " + text, out var plan, out _))
                {
                    try { PlanCodec.Deserialize(PlanCodec.Serialize(plan!)); }
                    catch (RqlException) { } // JSON of 64 levels
                }
            }
        });

        [Theory, InlineData(256), InlineData(1024)]
        public void Plan(int kb) => OnStack(kb, () =>
        {
            var e = Engine();
            foreach (var make in Plans.Values)
                foreach (int n in Depths)
                {
                    QueryPlan plan;
                    try { plan = PlanCodec.Deserialize("{\"rql\":\"0.1\",\"source\":{\"path\":[\"s\"]},\"stages\":[{\"op\":\"where\",\"pred\":" + make(n) + "}]}"); }
                    catch (RqlException) { continue; }
                    Shown(e.Execute(plan));
                }
            // Built in memory.
            foreach (int n in new[] { 99, 1_000, 20_000 })
            {
                Expr expr = new LitExpr(1.0);
                for (int i = 0; i < n; i++) expr = new CallExpr("len", new[] { expr });
                var r = e.Execute(new QueryPlan(expr, Array.Empty<Stage>()));
                Assert.Equal(n > Expr.MaxDepth, r.Diagnostics[0].Code == "invalid-plan" && r.Diagnostics[0].Message.Contains("deeper"));
            }
        });

        [Theory, InlineData(256), InlineData(1024)]
        public void Values(int kb) => OnStack(kb, () =>
        {
            foreach (int n in new[] { 10, 30, 60, 200, 2_000, 50_000 })
            {
                var e = Engine();
                var node = new Node();
                object list = new List<object>();
                JsonNode json = new JsonArray();
                var map = new Dictionary<string, object>();
                Own? own = null;
                for (int i = 0; i < n; i++)
                {
                    node = new Node { Next = node };
                    list = new List<object> { list };
                    json = new JsonArray(json);
                    map = new Dictionary<string, object> { ["a"] = map };
                    if (i < 50) own = new Own { Next = own }; // the depth of a converter is its own code
                }
                foreach (var value in new object?[] { node, list, map, new Node { Json = json }, new Node { Own = own }, new Node { Any = list }, json })
                {
                    Shown(e.Present(value));
                    e.AddSource("v", () => value);
                    e.AddFunction("f.v", _ => value);
                    foreach (var q in new[] { "v", "v | recurse | count", "v | distinct $", "v | group-by $", "v | where $ == f.v() | count", "v | describe", "v | select $.X", "v | select f.v().contains(1)", "s | set Any = f.v(), Json = f.v()", "s | set List = f.v()", "s | set Next = f.v()", "s | set Own = f.v()" })
                        Shown(e.Execute(q, options: new QueryOptions { AllowMutation = true, DryRun = true }));
                    foreach (var type in new[] { typeof(Node), typeof(JsonNode), typeof(JsonElement), typeof(Own), typeof(List<List<object>>), typeof(string) }) e.TryConvertValue(value, type, out _, out _);
                }
                using var document = n > 2_000 ? null : JsonDocument.Parse(Rep("{\"Next\":", n) + "null" + Rep("}", n), new JsonDocumentOptions { MaxDepth = 5_000 });
                if (document != null)
                    foreach (var type in new[] { typeof(object), typeof(Node), typeof(JsonNode), typeof(JsonElement), typeof(Own), typeof(Dictionary<string, object>) }) e.TryConvertValue(document.RootElement, type, out _, out _);
            }
        });

        // The limits are what decides, not the stack: the runtime refuses when 128 KB are left, so at the limits a debug build (its frames are
        // twice those of a release) fits in 256 KB without that. A release build takes half (measured on .NET 8 and 10).
        [Fact]
        public void TheLimitsFit() => OnStack(256 + 128, () =>
        {
            var e = Engine();
            foreach (var name in Texts.Keys)
                foreach (int n in new[] { 28, 29, 30, 98, 99 })
                {
                    var text = Texts[name](n);
                    foreach (var type in new[] { typeof(object), typeof(Node), typeof(Own) })
                    {
                        e.TryEvaluateValue(text, type, out _, out var error);
                        Assert.DoesNotContain("the stack of this thread", error ?? "");
                    }
                    foreach (var q in new[] { "s | where " + text, "s | set Next = " + text })
                        foreach (var d in e.Execute(q, options: new QueryOptions { AllowMutation = true, DryRun = true }).Diagnostics)
                        {
                            Assert.DoesNotContain("the stack of this thread", d.Message);
                            if (d.Message.Contains("expression nesting")) Assert.Contains("deeper than 30 levels", d.Message);
                        }
                }
        });

        // What is not too deep works, also on a small stack.
        [Fact]
        public void WhatIsNotTooDeep() => OnStack(256, () =>
        {
            var e = Engine();
            foreach (var (text, type) in new[] { (Texts["list"](20), typeof(object)), (Texts["map"](20), typeof(object)), (Texts["typed"](12).Replace("\"$type\": \"Node\", ", ""), typeof(Node)), (Texts["parenthesis"](20), typeof(int)) })
                Assert.True(e.TryEvaluateValue(text, type, out _, out var error), error);
            foreach (var name in new[] { "or", "and" }) Assert.Empty(e.Execute("s | where " + "Any == 1" + string.Concat(Enumerable.Repeat(" " + name + " Any == 1", 60))).Diagnostics);
            Assert.Empty(e.Execute("s | select x = (" + Texts["plus"](99) + ")").Diagnostics);
        });

        [Theory, InlineData("method"), InlineData("or"), InlineData("plus"), InlineData("list"), InlineData("not"), InlineData("conditional"), InlineData("member of call"), InlineData("computed index")]
        public void TheErrorSaysWhy(string name)
        {
            foreach (int n in new[] { 400, 3_000, 100_000 })
            {
                Assert.False(new RqlEngine().TryEvaluateValue(Texts[name](n), typeof(object), out _, out var error));
                Assert.Matches("deeper than|more than", error);
            }
        }
    }
}
