using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>What a result shows can be given back and means the same (spec §6 "Agent text" and "Results", §7 "References as text").</summary>
    public class GivenBackTests
    {
        // ------------------------------------------------------------ text inside a value

        [Theory]
        [InlineData("word", "word")] [InlineData("_a1", "_a1")] [InlineData("a-b", "a-b")] [InlineData("$ref", "$ref")] [InlineData("$", "$")] [InlineData("not_a", "not_a")]
        [InlineData("01234567-89ab-cdef-0123-456789abcdef", null)] [InlineData("abcdef01-89ab-cdef-0123-456789abcdef", null)] [InlineData("0123456789abcdef", null)] [InlineData("e123", "e123")]
        [InlineData("red-1", null)] [InlineData("-red", null)] [InlineData("a b", null)] [InlineData("a.b", null)] [InlineData("a/b", null)] [InlineData("Größe", null)] [InlineData("漢", null)] [InlineData("", null)] [InlineData("f(x)", null)] [InlineData("#fff", null)]
        [InlineData("5", null)] [InlineData("1e5", null)] [InlineData("-1.5", null)] [InlineData("+3", null)] [InlineData("NaN", null)] [InlineData("Infinity", null)]
        [InlineData("true", null)] [InlineData("True", null)] [InlineData("FALSE", null)] [InlineData("null", null)] [InlineData("NULL", null)] [InlineData("and", null)] [InlineData("Not", null)] [InlineData("in", null)]
        [InlineData("2020-01-02", null)] [InlineData("10:30", null)] [InlineData("ref(\"A#1\")", null)] [InlineData("A#1", null)] [InlineData("A#1(x)", null)] [InlineData("x|y", null)] [InlineData("it's", null)] [InlineData("`a`", null)]
        public void QuotedExactlyWhenItWouldNotReadBack(string text, string? bare)
        {
            Assert.Equal(bare ?? AgentFormat.Quote(text), AgentFormat.NestedText(text));
            var shown = AgentFormat.Cell(new JsonObject { ["a"] = text });
            Assert.True(new RqlEngine().TryEvaluateValue(shown, typeof(Dictionary<string, string>), out var back, out var error), error);
            Assert.Equal(text, ((Dictionary<string, string>)back!)["a"]);
            // Where nothing is around it, text stays text.
            if (text.Length > 0 && text != "null" && text != "x|y") Assert.Equal(text, AgentFormat.Cell(JsonValue.Create(text)));
        }

        // A key that is no name is quoted, and reads back.
        [Theory]
        [InlineData("a", "a")] [InlineData("$a", "$a")] [InlineData("and", "and")] [InlineData("é", "\"é\"")] [InlineData("a$b", "\"a$b\"")] [InlineData("$", "\"$\"")] [InlineData("a-b", "\"a-b\"")] [InlineData("1", "\"1\"")]
        public void Keys(string key, string shown)
        {
            var text = AgentFormat.Cell(new JsonObject { [key] = 1 });
            Assert.Equal("{" + shown + ":1}", text);
            Assert.True(new RqlEngine().TryEvaluateValue(text, typeof(Dictionary<string, int>), out var back, out var error), error);
            Assert.Equal(1, ((Dictionary<string, int>)back!)[key]);
        }

        // What was left out is never given back as a text.
        [Fact]
        public void MarkersAreRefused()
        {
            foreach (var (node, text) in new (JsonNode, string)[]
            {
                (new JsonObject { ["a"] = "…" }, "{a:…}"), (new JsonObject { ["a"] = "b…+12" }, "{a:b…+12}"), (new JsonObject { ["a"] = "b c…+12" }, "{a:\"b c\"…+12}"), (new JsonObject { ["a"] = "…+?" }, "{a:…+?}"),
                (new JsonArray("x", "…+3"), "[x,…+3]"), (new JsonObject { ["a"] = "x", ["…"] = "+3" }, "{a:x,\"…\":+3}"), (new JsonObject { ["a"] = new JsonObject { ["$error"] = "getter-threw" } }, "{a:error(getter-threw)}"),
            })
            {
                Assert.Equal(text, AgentFormat.Cell(node));
                Assert.False(new RqlEngine().TryEvaluateValue(text, node is JsonArray ? typeof(string[]) : typeof(Dictionary<string, string>), out _, out _), text);
            }
            foreach (var whole in new[] { "+3", "a+3", "…+x", "…3" }) Assert.Equal(AgentFormat.Quote(whole), AgentFormat.NestedText(whole));
        }

        // ------------------------------------------------------------ references

        public class Thing { public int Number; public string name = ""; public Thing? Other; public int Size { get; set; } = 1; public override string ToString() => name; }
        public sealed class Lamp : Thing { }
        public class Unlisted { public int Id { get; set; } }
        public class ThingRef { public int Number; public string? Path; public string? Shown; }
        public class Slot { public Thing? Target { get; set; } public ThingRef? Ref { get; set; } public object? Any { get; set; } public int N { get; set; } }
        public struct Pair { public Thing? A; public Thing? B; }

        private sealed class Identity : RqlTypeAdapter<Thing>
        {
            protected override string? Id(Thing o) => o.Number.ToString();
            protected override void Members(MemberTable<Thing> m) => m.Display("name").Hide("Number");
        }

        // As a plugin's reference type: any text is a path.
        private sealed class RefAdapter : RqlTypeAdapter
        {
            public RefAdapter() : base(typeof(ThingRef)) { }
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                reason = null;
                result = value switch { Thing t => new ThingRef { Number = t.Number }, string s => new ThingRef { Path = s }, _ => null };
                return result != null ? AdapterOutcome.Ok : AdapterOutcome.NotHandled;
            }
        }

        private static (RqlEngine e, Dictionary<int, Thing> things) Host(params Thing[] things)
        {
            var known = things.ToDictionary(t => t.Number);
            var e = new RqlEngine { ResolveStableRef = (type, id) => int.TryParse(id, out var n) && known.TryGetValue(n, out var t) ? t : null };
            e.AddAdapter(new Identity());
            e.AddAdapter(new RefAdapter());
            e.Mutations.Enabled = true;
            return (e, known);
        }

        private static string Shown(RqlEngine e, object v, Type? declared = null) => AgentFormat.Cell(e.Present(v, declared).Items!.Single());

        private static object? Given(RqlEngine e, string text, Type type)
        {
            Assert.True(e.TryEvaluateValue(text, type, out var v, out var error), text + " => " + error);
            return v;
        }

        private static string Refused(RqlEngine e, string text, Type type)
        {
            Assert.False(e.TryEvaluateValue(text, type, out _, out var error), text);
            return error!;
        }

        private static string Text(string s) => AgentFormat.Quote(s);

        [Theory]
        [InlineData("Main Camera")] [InlineData("Pillar (1)")] [InlineData("a, b")] [InlineData("a), Thing#2(b")] [InlineData(":)")] [InlineData(":(")] [InlineData("\"q\"")] [InlineData("a\nb")] [InlineData("")] [InlineData("{x}")] [InlineData("A (1), B")] [InlineData("it's")]
        public void AnObjectInAValueIsItsReference(string name)
        {
            var one = new Thing { Number = 12, name = name };
            var (e, _) = Host(one, new Thing { Number = 2, name = "other" });
            foreach (var value in new object[] { new Slot { Target = one, N = 3 }, new Pair { A = one }, new Dictionary<string, Thing> { ["a"] = one, ["b"] = one }, new Dictionary<string, List<Thing>> { ["a"] = new List<Thing> { one, one } } })
            {
                var shown = Shown(e, value);
                var back = Given(e, shown, value.GetType());
                Assert.Equal(shown, Shown(e, back!));
                var json = Json(e.Present(value).Items!.Single());
                Assert.Equal(shown, Shown(e, Given(e, json, value.GetType())!));
            }
            Assert.Same(one, ((Slot)Given(e, Shown(e, new Slot { Target = one }), typeof(Slot))!).Target);
            if (name == "Main Camera") Assert.Equal("{Target:Thing#12(Main Camera),Ref:null,Any:null,N:3}", Shown(e, new Slot { Target = one, N = 3 }));
        }

        [Fact]
        public void AReferenceIsTakenInEveryFormItIsShownIn()
        {
            var one = new Lamp { Number = 12, name = "Lamp" };
            var (e, _) = Host(one);
            foreach (var text in new[] { "Lamp#12(Lamp)", "Lamp#12", "\"Lamp#12(Lamp)\"", "\"Lamp#12\"", "{$ref: \"Lamp#12\", name: \"Lamp\"}", "{\"$ref\": \"Lamp#12(Lamp)\"}", "{$ref:Lamp#12,name:Lamp}", "ref(\"Lamp#12\")", "Thing#12" })
            {
                Assert.Same(one, Given(e, text, typeof(Thing)));
                Assert.Same(one, Given(e, text, typeof(Lamp)));
                Assert.Equal((12, null), ((ThingRef)Given(e, text, typeof(ThingRef))!) is var r ? (r.Number, r.Path) : default);
                Assert.Same(one, ((Slot)Given(e, "{Target: " + text + "}", typeof(Slot))!).Target);
                Assert.Equal(12, ((Slot)Given(e, "{Ref: " + text + "}", typeof(Slot))!).Ref!.Number);
                if (text[0] != '"') Assert.Same(one, Given(e, text, typeof(object)));
            }
            // A text stays one where any value goes.
            Assert.Equal("Lamp#12", Given(e, "\"Lamp#12\"", typeof(object)));
            // Handles too.
            var plain = new Slot { N = 4 };
            var handle = e.RefOf(plain);
            Assert.Same(plain, Given(e, handle, typeof(Slot)));
        }

        [Fact]
        public void AReferenceIsNeverAnotherValue()
        {
            var one = new Thing { Number = 12, name = "A" };
            var (e, _) = Host(one);
            // Stale or of another type: refused, never a path.
            foreach (var text in new[] { "{$ref: Thing#99}", "{$ref: Thing#99, name: \"A\"}", "{a: {$ref: Thing#99}}", "[{$ref: Thing#99}]" }) Assert.Contains("does not resolve", Refused(e, text, typeof(object)));
            Assert.Contains("does not resolve", Refused(e, "{$ref: Thing#99}", typeof(ThingRef)));
            foreach (var text in new[] { "Thing#99(A)", "\"Thing#99(A)\"", "Thing#99", "\"Thing#99\"", "\"Lamp#99\"", "\"Gone#99(A)\"", "{$ref: \"Thing#99\"}", "{$ref: \"Gone#99\"}" })
            {
                Assert.Contains("does not resolve", Refused(e, text, typeof(ThingRef)));
                Assert.Contains("does not resolve", Refused(e, text, typeof(Thing)));
                Assert.Contains("does not resolve", Refused(e, "{Ref: " + text + "}", typeof(Slot)));
            }
            Assert.Equal("Thing#12 is no Lamp", Refused(e, "\"Thing#12\"", typeof(Lamp)));
            // What no type is named is a name.
            foreach (var name in new[] { "Enemy#2", "a@b.com", "Wall #3", "#4" }) Assert.Equal(name, ((ThingRef)Given(e, Text(name), typeof(ThingRef))!).Path);
            // JSON that has a $ref of its own, and maps, stay what they are.
            foreach (var data in new[] { "common.json#/defs/a", "Gone#1", "Wall#3(x)" }) Assert.Equal(data, ((IDictionary<string, object?>)Given(e, "{\"$ref\": " + Text(data) + "}", typeof(object))!)["$ref"]);
            Assert.Equal("#/definitions/x", ((IDictionary<string, object?>)Given(e, "{\"$ref\": \"#/definitions/x\"}", typeof(object))!)["$ref"]);
            Assert.Equal("Thing#12", ((Dictionary<string, string>)Given(e, "{\"$ref\": \"Thing#12\"}", typeof(Dictionary<string, string>))!)["$ref"]);
            // What else the literal says must be what the object shows.
            Assert.Same(one, Given(e, "{$ref: \"Thing#12\", name: \"A\", Size: 1}", typeof(Thing)));
            Assert.StartsWith("Size of Thing#12 is another value now", Refused(e, "{$ref: \"Thing#12\", Size: 2}", typeof(Thing)));
            Assert.StartsWith("no member 'Colour' on Thing", Refused(e, "{$ref: \"Thing#12\", Colour: 2}", typeof(Thing)));
            Assert.StartsWith("name of Thing#12 is another value now", Refused(e, "{$ref: \"Thing#12\", name: \"B\", Size: 1}", typeof(Thing)));
            Assert.Same(one, Given(e, "{$ref: \"Thing#12\", name: \"its old name\"}", typeof(Thing))); // as in Thing#12(its old name)
        }

        // Ids may hold anything (paths of assets), type names may be generic.
        [Fact]
        public void IdsOfAnyText()
        {
            var one = new Thing { name = "Red" };
            foreach (var id in new[] { "Assets/My Mats/Red (1).mat", "a/b.c", "x:y", "漢", "a,b" })
            {
                var e = new RqlEngine { ResolveStableRef = (_, i) => i == id ? one : null };
                e.AddAdapter(new TextIdentity(id));
                var shown = Shown(e, new Slot { Target = one });
                Assert.Same(one, ((Slot)Given(e, shown, typeof(Slot))!).Target);
                Assert.Same(one, Given(e, Text("Thing#" + id), typeof(Thing)));
                Assert.Same(one, Given(e, "{$ref: " + Text("Thing#" + id) + "}", typeof(Thing)));
                Assert.Same(one, Given(e, Json(e.Present(one).Items!.Single()), typeof(Thing)));
            }
        }

        private sealed class TextIdentity : RqlTypeAdapter<Thing>
        {
            private readonly string _id;
            public TextIdentity(string id) { _id = id; }
            protected override string? Id(Thing o) => _id;
            protected override void Members(MemberTable<Thing> m) => m.Display("name");
        }

        private static (RqlEngine e, Thing twelve, Thing thirteen) Two()
        {
            var b = new Thing { Number = 13, name = "B" };
            var a = new Thing { Number = 12, name = "A", Other = b };
            var (e, _) = Host(a, b);
            return (e, a, b);
        }

        // An id is never cut to another one; only the name an object is shown with may be left out.
        [Fact]
        public void AnIdIsNeverCut()
        {
            var door = new Thing { name = "Door" };
            var copy = new Thing { name = "copy" };
            var known = new Dictionary<string, Thing> { ["Door"] = door, ["Door (1)"] = copy };
            var e = new RqlEngine { ResolveStableRef = (_, id) => known.TryGetValue(id, out var t) ? t : null };
            e.AddAdapter(new ById(known));
            e.AddAdapter(new RefAdapter());
            e.Mutations.Enabled = true;
            foreach (var text in new[] { "\"Thing#Door (1)\"", "\"Thing#Door (1)(copy)\"", "{$ref: \"Thing#Door (1)\", name: \"copy\"}" }) Assert.Same(copy, Given(e, text, typeof(Thing)));
            Assert.Same(copy, ((Slot)Given(e, Shown(e, new Slot { Target = copy }), typeof(Slot))!).Target);
            var shown = Shown(e, new Slot { Target = copy });
            known.Remove("Door (1)");
            foreach (var text in new[] { "\"Thing#Door (1)\"", "{$ref: \"Thing#Door (1)\", name: \"copy\"}" }) Assert.Contains("does not resolve", Refused(e, text, typeof(Thing)));
            Assert.Contains("does not resolve", Refused(e, shown, typeof(Slot)));
            foreach (var text in new[] { "Thing#Door and more", "Thing#Door (2)/Bulb", "Thing#Door\nnote" }) Assert.Contains("does not resolve", Refused(e, Text(text), typeof(ThingRef)));
            foreach (var text in new[] { "Enemy#Door and more", "Enemy#Door(2)/Bulb" }) Assert.Equal(text, ((ThingRef)Given(e, Text(text), typeof(ThingRef))!).Path);
        }

        public class Boxed<T> { public int Id { get; set; } public T? V { get; set; } }

        // Lists of lists of the host's: each once, as they are.
        [Fact]
        public void SharedListsAreWalkedOnce()
        {
            var e = new RqlEngine();
            var dag = new List<object?> { 1 };
            for (int i = 0; i < 60; i++) dag = new List<object?> { dag, dag };
            Assert.Same(dag, InTime(() => e.TryConvertValue(dag, typeof(object), out var v, out _) ? v : null));
        }

        [Fact]
        public void BudgetsStayBudgets()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            var all = Enumerable.Range(0, 50).Select(i => new Unlisted { Id = i }).ToList();
            var slot = new HasUnlisted();
            e.AddSource("s", () => slot);
            e.AddSource("all", () => all);
            var r = e.Execute("s | set U = \"Unlisted#8(x)\"", new Budgets { MaxVisited = 3 }, new QueryOptions { AllowMutation = true });
            Assert.Equal("budget-exceeded", r.Diagnostics[0].Code);
        }

        // Slow sources: what must be a reference is looked up with the query's time, not with the share that names have.
        [Fact]
        public void AReferenceIsFoundHoweverSlowTheSourcesAre()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            var slot = new HasUnlisted();
            var all = Enumerable.Range(0, 50).Select(i => new Unlisted { Id = i }).ToList();
            e.AddSource("s", () => slot);
            e.AddSource("slow", () => { System.Threading.Thread.Sleep(60); return all; });
            var budgets = new Budgets { TimeoutMs = 400 };
            var allow = new QueryOptions { AllowMutation = true };
            Assert.Empty(e.Execute("s | set U = \"Unlisted#10\"", budgets, allow).Diagnostics);
            Assert.Same(all[10], slot.U);
            Assert.Empty(e.Execute("s | set Any = {$ref: \"Unlisted#11\"}", budgets, allow).Diagnostics);
            Assert.Same(all[11], slot.Any);
            // And within its budgets.
            foreach (var text in new[] { "set U = \"Unlisted#40\"", "set Any = {$ref: \"Unlisted#40\"}" })
                Assert.Equal("budget-exceeded", e.Execute("s | " + text, new Budgets { MaxVisited = 3 }, allow).Diagnostics[0].Code);
        }

        // A name with a # needs no source, so none that fails is in its way.
        [Fact]
        public void NamesAreTakenWhereASourceFails()
        {
            var e = new RqlEngine();
            e.AddAdapter(new RefAdapter());
            e.AddSource("scene", () => throw new InvalidOperationException("no scene"));
            foreach (var name in new[] { "Enemy#2", "a#b" }) Assert.Equal(name, ((ThingRef)Given(e, Text(name), typeof(ThingRef))!).Path);
        }

        public class HasUnlisted { public object? Any { get; set; } public Unlisted? U { get; set; } }

        private sealed class ById : RqlTypeAdapter<Thing>
        {
            private readonly Dictionary<string, Thing> _known;
            public ById(Dictionary<string, Thing> known) { _known = new Dictionary<string, Thing>(known); }
            protected override string? Id(Thing o) => _known.First(kv => ReferenceEquals(kv.Value, o)).Key;
            protected override void Members(MemberTable<Thing> m) => m.Display("name");
        }

        // Where any value is taken, also what is inside it: references, named types, and nothing that failed.
        [Fact]
        public void PartsOfAnyValue()
        {
            var (e, a, _) = Two();
            var zoo = new Zoo { C = new Dictionary<string, object> { ["d"] = new Dog { Age = 3 }, ["l"] = new object[] { new Dog(), 5, "x" } } };
            var shown = Shown(e, zoo);
            var back = (Zoo)Given(e, shown, typeof(Zoo))!;
            Assert.Equal(3, Assert.IsType<Dog>(((IDictionary<string, object?>)back.C!)["d"]).Age);
            Assert.IsType<Dog>(((List<object?>)((IDictionary<string, object?>)back.C!)["l"]!)[0]);
            Assert.Equal(shown, Shown(e, back));
            foreach (var text in new[] { "{Any: [{\"$ref\": \"Thing#12\", name: \"A\"}]}", "{Any: [Thing#12(A)]}" }) Assert.Same(a, ((List<object?>)((Slot)Given(e, text, typeof(Slot))!).Any!)[0]);
            foreach (var type in new[] { typeof(object), typeof(Dictionary<string, object>), typeof(System.Collections.IDictionary) })
                foreach (var text in new[] { "{a: Thing#99(A)}", "{a: [1, Thing#99(A)]}", "{a: {b: {\"$ref\": \"Thing#99\"}}}" }) Assert.Contains("does not resolve", Refused(e, text, type));
            foreach (var type in new[] { typeof(object), typeof(List<object>), typeof(object[]), typeof(System.Collections.IEnumerable) }) Assert.Contains("does not resolve", Refused(e, "[Thing#99(A)]", type));
            // A list of the host's is passed as it is, even one that holds itself.
            var own = new List<object?> { 1 };
            own.Add(own);
            Assert.True(e.TryConvertValue(own, typeof(object), out var same, out _));
            Assert.Same(own, same);
        }

        // What is beside a $ref is compared whole: an edit is never lost.
        public class Rich : Thing { public List<Thing> Kids = new List<Thing>(); public Dictionary<string, int> Tags = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }; public long Big = 9007199254740993; }

        [Theory]
        [InlineData("Kids: [{$ref: \"Thing#13\", Size: 99}]", false)] [InlineData("Kids: [{$ref: \"Thing#13\", name: \"B\"}]", true)] [InlineData("Kids: [Thing#13(B)]", true)] [InlineData("Kids: [{$ref: Thing#13, name: \"B\"}]", true)] [InlineData("Kids: []", false)] [InlineData("Kids: [{}]", false)]
        [InlineData("Tags: {}", false)] [InlineData("Tags: {a: 1}", false)] [InlineData("Tags: {a: 1, b: 2}", true)] [InlineData("Tags: {b: 2, a: 1}", true)] [InlineData("Big: 9007199254740993", true)] [InlineData("Big: 9007199254740992", false)]
        [InlineData("\"$type\": \"Rich\"", true)] [InlineData("\"$type\": \"Lamp\"", false)] [InlineData("Size: 1.0", true)] [InlineData("Size: \"1\"", false)]
        public void EverythingBesideAReferenceIsCompared(string keys, bool taken)
        {
            var b = new Thing { Number = 13, name = "B" };
            var rich = new Rich { Number = 12, name = "A", Kids = { b } };
            var (e, _) = Host(rich, b);
            var text = "{$ref: \"Rich#12\", " + keys + ", Size: 1}".Replace(", Size: 1}", keys.StartsWith("Size", StringComparison.Ordinal) ? "}" : ", Size: 1}");
            if (taken) Assert.Same(rich, Given(e, text, typeof(Thing)));
            else Refused(e, text, typeof(Thing));
        }

        // The host's lookup may fail; text that cannot be a reference never walks the sources.
        [Fact]
        public void TheHostsLookup()
        {
            var e = new RqlEngine { ResolveStableRef = (_, _) => throw new InvalidOperationException("boom") };
            e.AddAdapter(new Identity());
            Assert.Contains("boom", Refused(e, "\"Thing#1\"", typeof(Thing)));
            Assert.Contains("boom", Refused(e, "{$ref: \"Thing#1\"}", typeof(Thing)));
            var many = new RqlEngine();
            many.AddAdapter(new RefAdapter());
            many.AddSource("all", () => Enumerable.Range(0, 5000).Select(i => new Unlisted { Id = i }).ToList());
            var names = "[" + string.Join(",", Enumerable.Range(0, 400).Select(i => "\"issue#" + i + "\"")) + "]";
            Assert.Equal(400, ((List<ThingRef>)Given(many, names, typeof(List<ThingRef>))!).Count);
            Assert.Equal(3, ((Unlisted)Given(many, "\"Unlisted#3\"", typeof(Unlisted))!).Id);
            // Without a lookup a live object is found by its text, too, where an adapter would take it as a name.
            var thing = new Thing { Number = 7 };
            many.AddAdapter(new Identity());
            many.AddSource("thing", () => thing);
            Assert.Equal(7, ((ThingRef)Given(many, "\"Thing#7\"", typeof(ThingRef))!).Number);
            var boxed = new Boxed<int> { Id = 3 };
            many.AddSource("boxed", () => boxed);
            Assert.Same(boxed, Given(many, "\"Boxed#3\"", typeof(Boxed<int>)));
        }

        // A reference written as text once more, or a name where one belongs, is said so.
        [Theory]
        [InlineData("\"ref(\\\"Thing#12\\\")\"", "without quotes")] [InlineData("\"{$ref: \\\"Thing#12\\\"}\"", "without quotes")] [InlineData("{$ref: \"Lamp\"}", "malformed reference 'Lamp'")]
        public void ReferencesWrittenWrong(string text, string why)
        {
            var (e, _, _) = Two();
            Assert.Contains(why, Refused(e, text, typeof(Thing)));
            Assert.Contains(why, Refused(e, text, typeof(ThingRef)));
        }

        // A converter's own "$ref" is its own.
        public sealed class Dto { public int X; }
        public sealed class DtoConverter : JsonConverter<Dto>
        {
            public override Dto Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) { using var json = JsonDocument.ParseValue(ref r); return new Dto { X = json.RootElement.GetProperty("x").GetInt32() }; }
            public override void Write(Utf8JsonWriter w, Dto v, JsonSerializerOptions o) { w.WriteStartObject(); w.WriteString("$ref", "Thing#12"); w.WriteNumber("x", v.X); w.WriteEndObject(); }
        }
        public sealed class HasDto { [JsonConverter(typeof(DtoConverter))] public Dto? D { get; set; } }

        [Fact]
        public void AConvertersOwnRef()
        {
            var (e, _, _) = Two();
            var shown = Json(e.Present(new HasDto { D = new Dto { X = 4 } }).Items!.Single());
            Assert.Equal(4, ((HasDto)Given(e, shown, typeof(HasDto))!).D!.X);
        }

        // Names of any length are read in linear time.
        [Fact]
        public void LongChainsOfNames()
        {
            var text = string.Concat(Enumerable.Repeat("a.", 100_000)) + "a";
            InTime(() => Parsing.Lexer.Tokenize(text, references: true).Count);
        }

        // A map whose data looks like a summary is no reference.
        [Fact]
        public void MapsAreNoReferences()
        {
            var (e, _, _) = Two();
            var map = new Dictionary<string, object> { ["$ref"] = "Thing#12", ["x"] = 1, ["y"] = 2 };
            Assert.Equal("Thing#12", ((Dictionary<string, object>)Given(e, Json(e.Present(map).Items!.Single()), map.GetType())!)["$ref"]);
            Assert.Contains("is an object, not Dictionary", Refused(e, Shown(e, map), map.GetType()));
            Assert.Equal("{$ref:\"2020-01-02\"}", AgentFormat.Cell(new JsonObject { ["$ref"] = "2020-01-02" }));
        }

        // An object whose identity only its adapter knows: its reference in a value, with its members on its own and in a list.
        [Fact]
        public void AnObjectOnItsOwnHasBoth()
        {
            var one = new Thing { Number = 12, name = "A", Other = new Thing { Number = 13, name = "B" } };
            var (e, things) = Host(one, one.Other);
            const string whole = "{$ref:Thing#12,name:A,Other:{$ref:Thing#13,name:B,Other:null,Size:1},Size:1}";
            Assert.Equal(whole, Shown(e, one));
            Assert.Equal(whole, AgentFormat.Cell(e.Present(new[] { one }).Items!.Single()));
            Assert.Same(one, Given(e, whole, typeof(Thing)));
            Assert.Equal("{Target:Thing#12(A),Ref:null,Any:Thing#13(B),N:0}", Shown(e, new Slot { Target = one, Any = one.Other }));
            // One the host does not give back shows what it has, as before.
            things.Remove(13);
            Assert.Equal("{Target:{name:B,Other:null,Size:1},Ref:null,Any:null,N:0}", Shown(e, new Slot { Target = one.Other }));
            // Queries stay compact.
            e.AddSource("s", () => new Slot { Target = one });
            Assert.Equal("{\"Target\":{\"$ref\":\"Thing#12\",\"name\":\"A\"}}", Json(e.Execute("s").Items!.Single()).Replace(",\"Ref\":null,\"Any\":null,\"N\":0", ""));
        }

        // ------------------------------------------------------------ $type

        public interface IAnimal { }
        public abstract class Animal : IAnimal { public int Age { get; set; } }
        public class Dog : Animal { public string Bark { get; set; } = ""; }
        public class Puppy : Dog { public bool Small { get; set; } }
        public class Twice { public class Dog : IAnimal { public int Legs { get; set; } } }
        internal class Hidden : Animal { public int X { get; set; } }
        public class Of<T> : Animal { public T V { get; set; } = default!; }
        public struct Spot : IAnimal { public int X { get; set; } }
        public class Zoo { public IAnimal? A { get; set; } public Animal? B { get; set; } public object? C { get; set; } public Dog? D { get; set; } public List<Animal>? L { get; set; } }

        [Theory]
        [InlineData(typeof(Animal), "{$type:Dog,Age:33,Bark:woof}")]
        [InlineData(typeof(IAnimal), "{$type:\"Rql.Tests.GivenBackTests+Dog\",Age:33,Bark:woof}")] // two types have the short name
        [InlineData(typeof(object), "{$type:\"Rql.Tests.GivenBackTests+Dog\",Age:33,Bark:woof}")]
        [InlineData(typeof(Dog), "{Age:33,Bark:woof}")]
        [InlineData(null, "{Age:33,Bark:woof}")]
        public void AValueNamesItsTypeWhereThePlaceDoesNot(Type? declared, string shown)
        {
            var e = new RqlEngine();
            Assert.Equal(shown, Shown(e, new Dog { Age = 33, Bark = "woof" }, declared));
            var back = Assert.IsType<Dog>(Given(e, shown, declared ?? typeof(Dog)));
            Assert.Equal((33, "woof"), (back.Age, back.Bark));
        }

        [Fact]
        public void MembersElementsAndEntriesNameTheirTypes()
        {
            var e = new RqlEngine();
            var zoo = new Zoo { A = new Twice.Dog { Legs = 4 }, B = new Of<int> { V = 1 }, C = new Spot { X = 2 }, D = new Puppy { Small = true }, L = new List<Animal> { new Dog() } };
            var shown = Shown(e, zoo);
            Assert.Equal("{A:{$type:\"Rql.Tests.GivenBackTests+Twice+Dog\",Legs:4},B:{$type:\"Of<int>\",Age:0,V:1},C:{$type:\"Rql.Tests.GivenBackTests+Spot\",X:2},D:{$type:Puppy,Age:0,Bark:\"\",Small:true},L:[{$type:Dog,Age:0,Bark:\"\"}]}", shown);
            var back = Assert.IsType<Zoo>(Given(e, shown, typeof(Zoo)));
            Assert.Equal(shown, Shown(e, back));
            // What a literal cannot name shows none: not public, anonymous, of the runtime's libraries, lists and maps.
            foreach (var o in new object[] { new { a = 1 }, new Version(1, 2), (1, 2), Tuple.Create(1), new[] { 1 }, new Dictionary<string, int>(), new Exception("m") })
                Assert.DoesNotContain("$type", Shown(e, new Zoo { C = o }));
            Assert.DoesNotContain("$type", Shown(e, new Zoo { B = new Hidden() }));
            // Queries and the compact form stay.
            e.AddSource("z", () => zoo);
            Assert.DoesNotContain("$type", Json(e.Execute("z").Items!.Single()) + Json(e.Present(zoo, expand: 0).Items!.Single()));
        }

        public class B { public int A { get; set; } }
        public class D : B { }
        public class Lists { public IEnumerable<B>? E { get; set; } public B[]? Arr { get; set; } public IReadOnlyDictionary<string, B>? M { get; set; } public object? Any { get; set; } public D[]? Own { get; set; } }

        // A place of a base type may hold a list of another one.
        [Fact]
        public void ElementsAreOfThePlacesType()
        {
            var e = new RqlEngine();
            var shown = Shown(e, new Lists { E = new[] { new D() }, Arr = new D[] { new D() }, M = new Dictionary<string, B> { ["a"] = new D() }, Any = new List<D> { new D() }, Own = new[] { new D() } });
            Assert.Equal("{E:[{$type:D,A:0}],Arr:[{$type:D,A:0}],M:{a:{$type:D,A:0}},Any:[{$type:\"Rql.Tests.GivenBackTests+D\",A:0}],Own:[{A:0}]}", shown);
            Assert.Equal("{$type:D,A:0}", AgentFormat.Cell(e.Present(new[] { new D() }, typeof(IEnumerable<B>)).Items!.Single()));
            Assert.Equal("{A:0}", AgentFormat.Cell(e.Present(new[] { new D() }, typeof(D[])).Items!.Single()));
            Assert.Equal("{A:0}", AgentFormat.Cell(e.Present(new[] { new D() }).Items!.Single()));
            Assert.Equal("{A:0}", AgentFormat.Cell(e.Present(new[] { new D() }, typeof(int)).Items!.Single())); // no place of it
        }

        [JsonDerivedType(typeof(Two2), "One1")] [JsonDerivedType(typeof(One1), "one")] public abstract class Named { public int N { get; set; } }
        public class One1 : Named { }
        public class Two2 : Named { }

        // The author's discriminators come first when a name is read, so they do when one is shown.
        [Fact]
        public void NamesOfTheAuthor()
        {
            var e = new RqlEngine();
            Assert.IsType<One1>(Given(e, Shown(e, new One1(), typeof(Named)), typeof(Named)));
        }

        // A literal for any value is built only where its "$type" is data: else it is a map, as it was.
        [Theory]
        [InlineData("System.IO.FileInfo")] [InlineData("System.Diagnostics.Process")] [InlineData("Nothing.Such")] [InlineData("Dog")] [InlineData("")] [InlineData("[")] [InlineData("Rql.Tests.GivenBackTests+Dog&")] [InlineData("Rql.Tests.GivenBackTests+Of`1[[Rql.Tests.GivenBackTests+Dog, No.Such.Assembly]]")]
        public void AMapWithATypeKeyIsAMap(string name) =>
            Assert.Equal(name, ((IDictionary<string, object?>)Given(new RqlEngine(), "{\"$type\": " + Text(name) + "}", typeof(object))!)["$type"]);

        [Fact]
        public void TheHostsPolicyHoldsForAnyValue()
        {
            var (e, _) = Host();
            Assert.IsAssignableFrom<IDictionary<string, object?>>(Given(e, "{\"$type\": \"Rql.Tests.GivenBackTests+Thing\", Size: 2}", typeof(object)));
            Assert.IsAssignableFrom<IDictionary<string, object?>>(Given(new RqlEngine().ExcludeTypes(t => t == typeof(Dog)), "{\"$type\": \"Rql.Tests.GivenBackTests+Dog\"}", typeof(object)));
        }

        // ------------------------------------------------------------ delegates

        private static void Ring() { }
        private int _rung;
        private void Own() => _rung++;
        public class Events { public object? Clicked; public object? Make; public object? Any; public int N; }

        [Fact]
        public void ADelegateIsOneText()
        {
            var e = new RqlEngine();
            int captured = 3;
            void Local() => captured++;
            string Of(Delegate d) => Json(e.Present(d).Items!.Single());
            Assert.Equal("\"GivenBackTests.Ring\"", Of((Action)Ring));
            Assert.Equal("\"GivenBackTests.Own\"", Of((Action)Own));
            Assert.Equal("\"GivenBackTests.Local\"", Of((Action)Local));
            Assert.Equal("\"GivenBackTests.ADelegateIsOneText.lambda\"", Of((Func<int>)(() => captured)));
            Assert.Equal("\"GivenBackTests.Ring +1\"", Of((Action)Ring + Own));
            var events = new Events { Clicked = (Action)Own, Any = new object[] { (Action)Ring } };
            Assert.Equal("{Clicked:\"GivenBackTests.Own\",Make:null,Any:[\"GivenBackTests.Ring\"],N:0}", Shown(e, events));
            e.AddSource("e", () => events);
            Assert.Equal("{\"Clicked\":\"GivenBackTests.Own\",\"Make\":null,\"Any\":\"object[][1]\",\"N\":0}", Json(e.Execute("e").Items!.Single()));
            Assert.Equal("Own", Json(e.Execute("e | select Clicked.Method.Name").Rows![0][0]).Trim('"')); // still there when named
            Assert.Equal("expected Action", Refused(e, "\"GivenBackTests.Own\"", typeof(Action)));
        }

        // ------------------------------------------------------------ a member's converter, ordering with a text on the left

        public enum Speed { Slow, Fast }
        public sealed class Seconds : JsonConverter<TimeSpan>
        {
            public override TimeSpan Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => TimeSpan.FromSeconds(r.GetDouble());
            public override void Write(Utf8JsonWriter w, TimeSpan v, JsonSerializerOptions o) => w.WriteNumberValue(v.TotalSeconds);
        }
        public sealed class Timer { [JsonConverter(typeof(Seconds))] public TimeSpan Wait { get; set; } [JsonConverter(typeof(Seconds))] public TimeSpan? Maybe { get; set; } public Speed Speed { get; set; } }

        [Theory]
        [InlineData("Wait", "5", 5.0)] [InlineData("Wait", "\"00:00:07\"", 7.0)] [InlineData("Maybe", "2.5", 2.5)] [InlineData("Maybe", "null", null)]
        public void SetTakesWhatTheMembersConverterWrote(string member, string value, double? seconds)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            var timer = new Timer { Maybe = TimeSpan.Zero };
            e.AddSource("t", () => timer);
            var r = e.Execute($"t | set {member} = {value}", options: new QueryOptions { AllowMutation = true });
            Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
            Assert.Equal(seconds, (member == "Wait" ? timer.Wait : timer.Maybe)?.TotalSeconds);
        }

        [Fact]
        public void SetSaysWhyTheConverterRefused()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("t", () => new Timer());
            Assert.Contains("Seconds (JSON converter of TimeSpan) does not read it", e.Execute("t | set Wait = \"soon\"", options: new QueryOptions { AllowMutation = true }).Diagnostics.Single().Message);
        }

        [Theory]
        [InlineData("\"Fast\" <= Speed", false)] [InlineData("\"Slow\" <= Speed", true)] [InlineData("\"Fast\" > Speed", true)] [InlineData("\"Fast\" >= Speed", true)] [InlineData("Speed < \"Fast\"", true)] [InlineData("\"Slow\" < Speed", false)]
        public void ATextOnTheLeftOrdersWithAnEnum(string test, bool holds)
        {
            var e = new RqlEngine();
            e.AddSource("t", () => new Timer());
            Assert.Equal(holds ? 1 : 0, (long)e.Execute($"t | where {test} | count").Value!);
        }

        [Fact]
        public void ATextThatIsNoEntryDoesNotOrder()
        {
            var e = new RqlEngine();
            e.AddSource("t", () => new Timer());
            Assert.Equal(0, (long)e.Execute("t | where \"Never\" <= Speed or \"Never\" > Speed | count").Value!);
        }
    }
}
