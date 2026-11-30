using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>Spec §13 "Serializer attributes" (ADR-0017).</summary>
    public class SerializerAttributeTests
    {
        // ------------------------------------------------------------ types

        public static int Runs;

        /// <summary>Text "5 USD", a number or {"amount": 5}; written "5 USD". Members would show and set something else.</summary>
        public sealed class MoneyConverter : JsonConverter<Money>
        {
            public override Money Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            {
                Runs++;
                if (reader.TokenType == JsonTokenType.Number) return new Money { Amount = reader.GetInt64(), Currency = "EUR" };
                if (reader.TokenType == JsonTokenType.Null) return new Money { Currency = "none" };
                if (reader.TokenType == JsonTokenType.StartObject)
                    return new Money { Amount = JsonElement.ParseValue(ref reader).GetProperty("amount").GetInt64(), Currency = "JPY" };
                var parts = reader.GetString()!.Split(' ');
                if (parts.Length != 2) throw new FormatException("give it as \"5 USD\"");
                return new Money { Amount = long.Parse(parts[0]), Currency = parts[1] };
            }
            public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options)
            {
                Runs++;
                if (value.Amount < 0) throw new InvalidOperationException("no negative money");
                writer.WriteStringValue(value.Amount + " " + value.Currency);
            }
        }

        [JsonConverter(typeof(MoneyConverter))]
        public struct Money
        {
            public long Amount;
            public string? Currency;
            public long Doubled => Amount < 99 ? Amount * 2 : throw new InvalidOperationException("read behind the converter's back");
        }

        public sealed class TempConverter : JsonConverter<Temp>
        {
            public override Temp? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new Temp(reader.GetDouble()) { Scale = options.PropertyNamingPolicy == JsonNamingPolicy.CamelCase ? "host" : "default" };
            public override void Write(Utf8JsonWriter writer, Temp value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                writer.WriteNumber(options.PropertyNamingPolicy == JsonNamingPolicy.CamelCase ? "c" : "C", value.Celsius);
                writer.WriteEndObject();
            }
        }

        [JsonConverter(typeof(TempConverter))]
        public class Temp { public Temp(double celsius) { Celsius = celsius; } public double Celsius { get; } public string Scale { get; set; } = ""; public List<Temp>? Others { get; set; } }

        [JsonConverter(typeof(JsonStringEnumConverter))] public enum Plain { Fast, Slow }

        public sealed class CodeConverter : JsonConverter<Code>
        {
            public override Code Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                reader.TokenType == JsonTokenType.Number ? (Code)(reader.GetInt32() / 10) : reader.GetString() switch { "code-red" => Code.Red, "code-blue" => Code.Blue, var s => throw new JsonException($"no code {s}") };
            public override void Write(Utf8JsonWriter writer, Code value, JsonSerializerOptions options) => writer.WriteStringValue(value == Code.Red ? "code-red" : "code-blue");
        }

        [JsonConverter(typeof(CodeConverter))] public enum Code { Red, Blue }
        public sealed class NoWriteConverter : JsonConverter<NoWrite>
        {
            public override NoWrite Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => (NoWrite)reader.GetInt32();
            public override void Write(Utf8JsonWriter writer, NoWrite value, JsonSerializerOptions options) => throw new NotImplementedException();
        }
        [JsonConverter(typeof(NoWriteConverter))] public enum NoWrite { A, B }

        // A base class's converter writes its subclasses; only the class itself is read by it (as System.Text.Json has it).
        public sealed class ShapeConverter : JsonConverter<Shape>
        {
            public override Shape? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetString() is var s && s == "bad" ? null : new Circle { R = double.Parse(s!) };
            public override void Write(Utf8JsonWriter writer, Shape value, JsonSerializerOptions options) => writer.WriteStringValue("circle " + ((Circle)value).R);
        }
        [JsonConverter(typeof(ShapeConverter))] public abstract class Shape { }
        public class Circle : Shape { public double R { get; set; } }

        public sealed class MarkedConverter : JsonConverter<IMarked>
        {
            public override bool CanConvert(Type type) => typeof(IMarked).IsAssignableFrom(type);
            public override IMarked? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) { reader.Skip(); return new Flag(); }
            public override void Write(Utf8JsonWriter writer, IMarked value, JsonSerializerOptions options) => writer.WriteStringValue("marked");
        }
        [JsonConverter(typeof(MarkedConverter))] public interface IMarked { }
        public class Flag : IMarked { public int X { get; set; } }

        // A factory, an attribute that makes its converter, one that cannot be made, a list, one that writes a lot.
        public sealed class Maker : JsonConverterAttribute { public override JsonConverter CreateConverter(Type type) => new AnyConverter<ByAttribute>("attribute"); }
        [Maker] public class ByAttribute { public int X { get; set; } }
        public sealed class FactoryConverter : JsonConverterFactory
        {
            public override bool CanConvert(Type type) => type == typeof(ByFactory);
            public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) => new AnyConverter<ByFactory>("factory");
        }
        [JsonConverter(typeof(FactoryConverter))] public class ByFactory { public int X { get; set; } }
        public sealed class AnyConverter<T> : JsonConverter<T> where T : new()
        {
            private readonly string _text;
            public AnyConverter(string text) { _text = text; }
            public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) { reader.Skip(); return new T(); }
            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(_text);
        }
        [JsonConverter(typeof(AnyConverter<NeedsArgument>))] public class NeedsArgument { public int X { get; set; } }
        public sealed class PathConverter : JsonConverter<PathList>
        {
            public override PathList Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) { var p = new PathList(); p.AddRange(reader.GetString()!.Split('/')); return p; }
            public override void Write(Utf8JsonWriter writer, PathList value, JsonSerializerOptions options) => writer.WriteStringValue(string.Join("/", value));
        }
        [JsonConverter(typeof(PathConverter))] public class PathList : List<string> { }
        public sealed class LongConverter : JsonConverter<Long>
        {
            public override Long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
            public override void Write(Utf8JsonWriter writer, Long value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, Enumerable.Range(0, 1000));
        }
        [JsonConverter(typeof(LongConverter))] public class Long { }

        // Members with a converter of their own.
        public sealed class HexConverter : JsonConverter<int>
        {
            public override int Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Convert.ToInt32(reader.GetString()!, 16);
            public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("x"));
        }
        public sealed class UpperConverter : JsonConverter<string>
        {
            // With the options it is given: it must not meet itself in them.
            public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => JsonSerializer.Deserialize<string>(ref reader, options)!.ToUpperInvariant();
            public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value.ToLowerInvariant(), options);
        }

        public class Order
        {
            public Money Price { get; set; }
            public Money? Tip { get; set; }
            public List<Money>? Parts { get; set; }
            public Money[]? Array { get; set; }
            public Dictionary<string, Money>? ByName { get; set; }
            public Dictionary<Money, int>? ByMoney { get; set; }
            public Dictionary<Code, int>? ByCode { get; set; }
            public Temp? Temp { get; set; }
            public Plain Plain { get; set; }
            public Code Code { get; set; }
            public Shape? Shape { get; set; }
            public Circle? Circle { get; set; }
            public IMarked? Marked { get; set; }
            public ByAttribute? ByAttribute { get; set; }
            public ByFactory? ByFactory { get; set; }
            public NeedsArgument? NeedsArgument { get; set; }
            public PathList? Path { get; set; }
            public object? Any { get; set; }
            public Box<Money>? Box { get; set; }
            public Priced? Priced { get; set; }
            public Place? Place { get; set; }
            public Parcel? Parcel { get; set; }
        }

        public class Box<T> { public T? Value { get; set; } }
        public class Priced { public Priced(Money price, int count = 1) { Price = price; Count = count; } public Money Price { get; } public int Count { get; } }
        public class Place
        {
            [JsonConverter(typeof(HexConverter))] public int Color { get; set; }
            [JsonConverter(typeof(HexConverter))] public int? Maybe { get; set; }
            [JsonConverter(typeof(HexConverter))] public int Field;
            [JsonConverter(typeof(UpperConverter))] public string? Name { get; set; }
            [JsonConverter(typeof(JsonStringEnumConverter))] public Plain Mode { get; set; }
            [JsonConverter(typeof(AnyConverter<int>))] public int Broken { get; set; }
        }
        public class Parcel { public Parcel(int color) { Color = color; } [JsonConverter(typeof(HexConverter))] public int Color { get; } }

        // ------------------------------------------------------------ helpers

        private static readonly AccessorMode[] Modes = { AccessorMode.Compiled, AccessorMode.Reflection };

        private static RqlEngine Engine(object? root = null, AccessorMode mode = AccessorMode.Compiled)
        {
            var e = new RqlEngine(mode);
            e.Mutations.Enabled = true;
            e.AddSource("o", () => root);
            return e;
        }

        private static string Show(object? value, RqlEngine? e = null)
        {
            var r = (e ?? Engine()).Present(value);
            return !r.Ok ? "!" + r.Diagnostics[0].Message : r.HasValue ? Shown.Json(r.Value) : string.Join(" ", r.Items!.Select(Shown.Json));
        }

        private static (string value, string error) Read(string text, Type type, RqlEngine? e = null) =>
            (e ?? Engine()).TryEvaluateValue(text, type, out var v, out var error) ? (Show(v, e), "") : ("", error!);

        private static string Only(string json, string member) => Shown.Json(JsonNode.Parse(json)!["" + member]);

        // ------------------------------------------------------------ converters

        // Order's member, the literal, how the member is shown afterwards ("!": the refusal).
        public static IEnumerable<object[]> Literals => new (string member, string literal, string expected)[]
        {
            ("Price", "\"5 USD\"", "\"5 USD\""), ("Price", "7", "\"7 EUR\""), ("Price", "{amount: 3}", "\"3 JPY\""), ("Price", "null", "\"0 none\""),
            ("Price", "\"5\"", "!'Price': MoneyConverter (JSON converter of Money) does not read it: FormatException: give it as \"5 USD\""),
            ("Price", "{Amount: 3, Currency: \"USD\"}", "!'Price': MoneyConverter (JSON converter of Money) does not read it: KeyNotFoundException: The given key was not present in the dictionary."),
            ("Price", "[1]", "!'Price': MoneyConverter (JSON converter of Money) does not read it: InvalidOperationException: Cannot get the value of a token type 'StartArray' as a string."),
            ("Price", "1.5", "!'Price': MoneyConverter (JSON converter of Money) does not read it: FormatException: Either the JSON value is not in a supported format, or is out of bounds for an Int64."),
            ("Tip", "\"5 USD\"", "\"5 USD\""), ("Tip", "null", "null"),
            ("Parts", "[\"1 A\", 2, {amount: 3}]", "[\"1 A\",\"2 EUR\",\"3 JPY\"]"), ("Parts", "[\"1 A\", \"x\"]", "!'Parts': [1]: MoneyConverter (JSON converter of Money) does not read it: FormatException: give it as \"5 USD\""),
            ("Array", "[1]", "[\"1 EUR\"]"), ("ByName", "{a: \"1 A\"}", "{\"a\":\"1 A\"}"), ("ByMoney", "{\"1 A\": 2}", "{\"1 A\":2}"), ("ByMoney", "{\"x\": 2}", "!'ByMoney': invalid key 'x' for Dictionary<Money, int>"),
            ("ByCode", "{\"code-blue\": 1, Red: 2}", "{\"code-blue\":1,\"code-red\":2}"), ("ByCode", "{nope: 1}", "!'ByCode': invalid key 'nope' for Dictionary<Code, int>"),
            ("Temp", "36.5", "{\"C\":36.5}"), ("Temp", "{Celsius: 1}", "!'Temp': TempConverter (JSON converter of Temp) does not read it: InvalidOperationException: Cannot get the value of a token type 'StartObject' as a number."),
            ("Temp", "null", "null"),
            ("Plain", "\"Slow\"", "\"Slow\""), ("Plain", "\"slow\"", "\"Slow\""), ("Plain", "\"Plain.Slow\"", "\"Slow\""), ("Plain", "1", "\"Slow\""), ("Plain", "7", "7"), ("Plain", "\"x\"", "!'Plain': expected one of Fast, Slow"),
            // The converter's numbers (10, 20), then entries; its texts are what it takes.
            ("Code", "\"code-blue\"", "\"code-blue\""), ("Code", "\"Blue\"", "\"code-blue\""), ("Code", "10", "\"code-blue\""), ("Code", "\"x\"", "!'Code': expected one of code-red, code-blue"), ("Code", "90", "!'Code': expected one of code-red, code-blue"),
            ("Shape", "\"2\"", "\"circle 2\""), ("Shape", "\"bad\"", "null"), ("Shape", "{$type: \"Circle\", R: 1}", "!'Shape': ShapeConverter (JSON converter of Shape) does not read it: InvalidOperationException: Cannot get the value of a token type 'StartObject' as a string."),
            ("Circle", "{R: 4}", "\"circle 4\""), ("Marked", "true", "\"marked\""),
            ("ByAttribute", "{X: 1}", "\"attribute\""), ("ByFactory", "1", "\"factory\""),
            ("NeedsArgument", "{X: 1}", "!'NeedsArgument': AnyConverter (JSON converter of NeedsArgument) does not read it: MissingMethodException: Cannot dynamically create an instance of type 'Rql.Tests.SerializerAttributeTests+AnyConverter`1[Rql.Tests.SerializerAttributeTests+NeedsArgument]'. Reason: No parameterless constructor defined."),
            ("Path", "\"a/b\"", "\"a/b\""), ("Path", "[\"a\"]", "!'Path': PathConverter (JSON converter of PathList) does not read it: InvalidOperationException: Cannot get the value of a token type 'StartArray' as a string."),
            ("Box", "{Value: \"5 USD\"}", "{\"Value\":\"5 USD\"}"), ("Priced", "{Price: \"5 USD\", Count: 2}", "{\"Price\":\"5 USD\",\"Count\":2}"), ("Priced", "{Price: \"5\"}", "!'Priced': 'Price': MoneyConverter (JSON converter of Money) does not read it: FormatException: give it as \"5 USD\""),
            ("Any", "{Amount: 1}", "{\"Amount\":1}"), // an object member takes any value as it is
            // members with their own converter
            ("Place", "{Color: \"ff\", Maybe: \"10\", Field: \"a\", Name: \"Bob\", Mode: \"slow\"}", "{\"Field\":\"a\",\"Color\":\"ff\",\"Maybe\":\"10\",\"Name\":\"bob\",\"Mode\":\"Slow\",\"Broken\":{\"$error\":\"getter-threw\"}}"),
            ("Place", "{Maybe: null}", "{\"Field\":\"0\",\"Color\":\"0\",\"Maybe\":null,\"Name\":null,\"Mode\":\"Fast\",\"Broken\":{\"$error\":\"getter-threw\"}}"),
            ("Place", "{Color: 255}", "!'Place': 'Color': HexConverter (JSON converter of int) does not read it: InvalidOperationException: Cannot get the value of a token type 'Number' as a string."),
            ("Place", "{Broken: 1}", "!'Place': 'Broken': AnyConverter (JSON converter of int) does not read it: MissingMethodException: Cannot dynamically create an instance of type 'Rql.Tests.SerializerAttributeTests+AnyConverter`1[System.Int32]'. Reason: No parameterless constructor defined."),
            ("Parcel", "{Color: \"ff\"}", "{\"Color\":\"ff\"}"), // through the constructor parameter of the member
        }.SelectMany(c => Modes.Select(m => new object[] { m, c.member, c.literal, c.expected }));

        [Theory]
        [MemberData(nameof(Literals))]
        public void ALiteralIsReadAndAValueWrittenByTheConverter(AccessorMode mode, string member, string literal, string expected)
        {
            var order = new Order();
            // As a key of a literal (a tool's argument) …
            var e = Engine(order, mode);
            bool read = e.TryEvaluateValue($"{{{member}: {literal}}}", typeof(Order), out var made, out var error);
            Assert.Equal(expected, read ? Only(Show(made, e), member) : "!" + error);
            // … and as a value set by path.
            var r = e.Execute($"o | set {member} = {literal}", options: new QueryOptions { AllowMutation = true });
            if (read) Assert.Equal(expected, Only(Show(order, e), member));
            else Assert.Contains(expected.Substring(expected.IndexOf("': ", StringComparison.Ordinal) + 3), r.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error).Message);
        }

        [Fact]
        public void AResultIsWhatTheConverterWrites()
        {
            var five = new Money { Amount = 5, Currency = "USD" };
            foreach (var (value, expected) in new (object?, string)[]
            {
                (five, "\"5 USD\""), (new[] { five, five }, "\"5 USD\" \"5 USD\""), (new List<Money?> { five, null }, "\"5 USD\" null"), (new Dictionary<string, Money> { ["a"] = five }, "{\"a\":\"5 USD\"}"),
                (new { five, inner = new[] { five } }, "{\"five\":\"5 USD\",\"inner\":[\"5 USD\"]}"), (Code.Blue, "\"code-blue\""), (Plain.Slow, "\"Slow\""), (NoWrite.B, "\"B\""), (new[] { NoWrite.B }, "\"B\""), (new Dictionary<NoWrite, int> { [NoWrite.B] = 1 }, "{\"B\":1}"), (new Circle { R = 2 }, "\"circle 2\""), (new Flag(), "\"marked\""),
                (new PathList { "a", "b" }, "\"a/b\""), (new Dictionary<string, object> { ["p"] = new PathList { "a" } }, "{\"p\":\"a\"}"), (new { p = new PathList { "a" } }, "{\"p\":\"a\"}"),
                // Never by its members, whatever they would say; bounded.
                (new Money { Amount = -1 }, "!MoneyConverter (JSON converter of Money) does not write it: InvalidOperationException: no negative money"),
                (new[] { new Money { Amount = -1 }, five }, "{\"$error\":\"getter-threw\"} \"5 USD\""),
                (new Long(), "[" + string.Join(",", Enumerable.Range(0, 1000)) + "]"),
            })
                Assert.Equal(expected, Show(value));
            Assert.Equal(new[] { "getter-threw: MoneyConverter (JSON converter of Money) does not write it: InvalidOperationException: no negative money" }, Engine().Present(new { m = new Money { Amount = -1 } }).CellErrors);
        }

        [Fact]
        public void QueriesShowTheConvertersForm()
        {
            var order = new Order { Price = new Money { Amount = 500, Currency = "USD" }, Code = Code.Blue, Temp = new Temp(1), Place = new Place { Color = 255 } };
            var e = Engine(order);
            string Cell(string q) { var r = e.Execute(q); return r.Ok ? r.Rows != null ? Shown.Json(r.Rows.Single()[0]) : Shown.Json(r.Items!.Single()) : "!" + r.Diagnostics[0].Message; }
            foreach (var (query, expected) in new[]
            {
                ("o | select Price", "\"500 USD\""), ("o | get Price", "\"500 USD\""), ("o | select Temp", "{\"C\":1}"), ("o | select Code", "\"code-blue\""), ("o | where Code == \"code-blue\" | select Code", "\"code-blue\""), ("o | where Code == \"Blue\" | select Code", "\"code-blue\""),
                ("o | where Code in [\"code-red\", \"code-blue\"] | select Code", "\"code-blue\""),
                // A path names the member itself.
                ("o | select Price.Amount", "500"), ("o | select Place.Color", "255"), ("o | where Place.Color == 255 | select $type", "\"Order\""),
                ("o | recurse Temp | where $ is Temp | select Celsius", "1"),
            }) Assert.Equal(expected, Cell(query));
            Assert.True(e.Execute("o | set Place.Color = 16, Temp.Scale = \"K\"", options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal((16, "K"), (order.Place.Color, order.Temp.Scale));
            // Nothing walks into it on its own: no recursion (Others), no id of a member, no member-wise ==.
            order.Temp.Others = new List<Temp> { new Temp(2) };
            Assert.Equal(2, e.Execute("o | recurse | where $ is Temp or $ is Order").Items!.Count);
            Assert.Equal("\"Order\"", Cell("o | where Price == Price | select $type"));
        }

        [Fact]
        public void DescribeSaysThatTheConverterDecides()
        {
            var e = Engine(new Order());
            string D(Type t) { var d = e.DescribeTypes().Single(o => (string?)o["name"] == t.Name); return Shown.Json(d["literal"] ?? d["values"]) + " " + string.Join(",", d["members"]!.AsArray().Select(m => (string?)m!["name"] + (m["explicitOnly"] != null ? "!" : ""))) + " " + d.ContainsKey("constructors"); }
            Assert.Equal("{\"description\":\"JSON that its converter MoneyConverter reads\"} Amount!,Currency!,Doubled! False", D(typeof(Money)));
            Assert.Equal("{\"description\":\"JSON that its converter TempConverter reads\"} Celsius!,Scale!,Others! False", D(typeof(Temp)));
            Assert.Equal("[\"code-red\",\"code-blue\"]  False", D(typeof(Code)));
            Assert.Equal("[\"Fast\",\"Slow\"]  False", D(typeof(Plain)));
            Assert.Equal("struct Money {Amount long, Currency string, Doubled long ro} literal: JSON that its converter MoneyConverter reads", AgentFormat.TypeSchema(e, typeof(Money)));
            Assert.Empty(e.LiteralShapes(typeof(Money)));
            Assert.Empty(e.LiteralShapes(typeof(Temp)));
            Assert.Equal(("MoneyConverter", null), (e.Types.Info(typeof(Money)).JsonConverterName, e.Types.Info(typeof(Order)).JsonConverterName));
            Assert.Equal(new[] { "HexConverter", "HexConverter", "HexConverter", "UpperConverter", "JsonStringEnumConverter", "AnyConverter" }, e.LiteralShapes(typeof(Place))[0].Select(k => k.JsonConverterName));
        }

        [Fact]
        public void TheConverterGetsTheHostsOptions()
        {
            var e = Engine();
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            e.JsonOptions = () => options;
            Assert.Equal("{\"c\":1}", Show(new Temp(1), e));
            Assert.True(e.TryEvaluateValue("1", typeof(Temp), out var temp, out _));
            Assert.Equal("host", ((Temp)temp!).Scale);
            // The author's converter wins over those of the options, also where they claim every enum (System.Text.Json prefers those to a type's own).
            options = new JsonSerializerOptions { Converters = { new AnyConverter<Money>("options"), new AnyConverter<int>("options"), new JsonStringEnumConverter() } };
            Assert.Equal(("\"1 \"", "\"code-blue\"", "\"code-blue\""), (Show(new Money { Amount = 1 }, e), Show(Code.Blue, e), Read("\"code-blue\"", typeof(Code), e).value));
            Assert.Equal("\"ff\"", Only(Show(new Place { Color = 255 }, e), "Color"));
            Assert.Null(new RqlEngine().JsonOptions);
        }

        [Fact]
        public void AHostSwitchesSerializerAttributesOff()
        {
            var e = Engine();
            e.SerializerAttributes = false;
            Assert.Equal("{\"Celsius\":1,\"Scale\":\"\",\"Others\":null}", Show(new Temp(1), e));
            Assert.Equal("{\"Amount\":3,\"Currency\":null,\"Doubled\":6}", Read("{Amount: 3}", typeof(Money), e).value);
            Assert.Equal("{\"Transient\":0,\"Shown\":0,\"Hidden\":1,\"Written\":0,\"Read\":0,\"Never\":0,\"ByNewtonsoft\":0,\"ByContract\":0,\"Nested\":{\"Hidden\":0}}", Read("{Hidden: 1}", typeof(Marks), e).value);
            Assert.True(Engine().SerializerAttributes);
        }

        public sealed class MoneyAdapter : RqlTypeAdapter<Money>
        {
            protected override JsonNode? Encode(Money value, EncodeContext context) => value.Amount == 0 ? null : "adapter";
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                (result, reason) = (value is "a" ? new Money { Amount = 1 } : (object?)null, null);
                return result == null ? AdapterOutcome.NotHandled : AdapterOutcome.Ok;
            }
        }
        public sealed class TempIdentity : RqlTypeAdapter<Temp> { protected override string? Id(Temp value) => "1"; }
        public sealed class ColorAdapter : RqlTypeAdapter<int> { protected override JsonNode? Encode(int value, EncodeContext context) => "int " + value; }
        public sealed class FlagAdapter : RqlTypeAdapter<ByFactory> { public override object? CreateForLiteral(Type type, object? outer) => new ByFactory { X = 5 }; }
        public sealed class PathAdapter : RqlTypeAdapter<ByAttribute> { public override LiteralKind? LiteralKindOf(Type type) => LiteralKind.Engine; }

        [Fact]
        public void AdaptersAndEngineObjectsWin()
        {
            var e = Engine();
            foreach (var a in new RqlTypeAdapter[] { new MoneyAdapter(), new TempIdentity(), new ColorAdapter(), new FlagAdapter(), new PathAdapter() }) e.AddAdapter(a);
            Assert.Equal("\"adapter\" \"0 X\"", Show(new[] { new Money { Amount = 1 }, new Money { Currency = "X" } }, e)); // it defers for zero
            Assert.Equal("\"adapter\"", Read("a", typeof(Money), e).value);
            Assert.Equal("\"adapter\"", Read("\"5 USD\"", typeof(Money), e).value); // it defers
            Assert.Equal("{\"Celsius\":1,\"Scale\":\"\",\"Others\":null}", Show(new Temp(1), e));
            Assert.Equal("Temp is an engine object and cannot be built from an object literal; pass an existing one (e.g. ref(\"…\"))", Read("{Scale: 1}", typeof(Temp), e).error);
            Assert.Equal("\"int 255\"", Only(Show(new Place { Color = 255 }, e), "Color"));
            Assert.True(e.TryEvaluateValue("{}", typeof(ByFactory), out var made, out _)); // the adapter's factory
            Assert.Equal(5, ((ByFactory)made!).X);
            Assert.Contains("is an engine object", Read("{X: 1}", typeof(ByAttribute), e).error);
            // The host's kind of a type, too.
            e.Mutations.LiteralKindOf = t => t == typeof(Money) ? LiteralKind.Engine : (LiteralKind?)null;
            Assert.Contains("Money is an engine object", Read("{Amount: 1}", typeof(Money), e).error);
            e.Mutations.CoerceText = (t, s) => t == typeof(Shape) && s == "host" ? new Circle { R = 9 } : null;
            Assert.Equal(("\"circle 9\"", "\"circle 1\""), (Read("\"host\"", typeof(Shape), e).value, Read("\"1\"", typeof(Shape), e).value));
        }

        // Entries written as each other's names, as digits, as bools.
        public sealed class SwapConverter : JsonConverter<Swap>
        {
            public override Swap Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetString() switch { "Blue" => Swap.Red, "Red" => Swap.Blue, _ => throw new JsonException("?") };
            public override void Write(Utf8JsonWriter writer, Swap value, JsonSerializerOptions options) => writer.WriteStringValue(value == Swap.Red ? "Blue" : "Red");
        }
        [JsonConverter(typeof(SwapConverter))] public enum Swap { Red, Blue }
        public sealed class VersionConverter : JsonConverter<Ver>
        {
            public override Ver Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetString() switch { "1" => Ver.First, "2" => Ver.Second, "true" => Ver.Third, _ => throw new JsonException("?") };
            public override void Write(Utf8JsonWriter writer, Ver value, JsonSerializerOptions options) => writer.WriteStringValue(value == Ver.Third ? "true" : ((int)value + 1).ToString());
        }
        [JsonConverter(typeof(VersionConverter))] public enum Ver { First, Second, Third }
        public class Enums { public Swap Swap { get; set; } public Dictionary<Swap, int> Map { get; set; } = new Dictionary<Swap, int> { [Swap.Red] = 5 }; }

        [Fact]
        public void AnEnumIsWhatItsConverterWritesEverywhere()
        {
            var e = Engine(new Enums());
            string Cell(string q) { var r = e.Execute(q); return r.Rows!.Count == 0 ? "none" : Shown.Json(r.Rows.Single()[0]); }
            Assert.Equal(("\"Blue\"", "\"Blue\"", "none"), (Cell("o | select Swap"), Cell("o | where Swap == \"Blue\" | select Swap"), Cell("o | where Swap == \"Red\" | select Swap")));
            Assert.Equal(("{\"Blue\":5}", "5"), (Cell("o | select Map"), Cell("o | select Map[\"Blue\"]")));
            Assert.Equal("{\"Blue\":1}", Read("{Blue: 1}", typeof(Dictionary<Swap, int>)).value);
            Assert.Equal("\"Blue\"", Read("\"Blue\"", typeof(Swap)).value);
            foreach (var (text, expected) in new[] { ("\"1\"", Ver.First), ("1", Ver.First), ("\"2\"", Ver.Second), ("true", Ver.Third), ("\"Third\"", Ver.Third) })
            {
                Assert.True(e.TryEvaluateValue(text, typeof(Ver), out var v, out _));
                Assert.Equal(expected, v);
            }
            Assert.Equal("expected one of 1, 2, true", Read("7", typeof(Ver)).error);
        }

        [Flags, JsonConverter(typeof(Kebab))] public enum Speeds { VerySlow = 1, VeryFast = 2 }
        public class Kebab : JsonStringEnumConverter<Speeds> { public Kebab() : base(JsonNamingPolicy.KebabCaseLower) { } }
        [JsonConverter(typeof(Twenty))] public enum Coded { Slow = 0, Fast = 1 }
        public class Twenty : JsonConverter<Coded>
        {
            public override Coded Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.Number && reader.GetInt32() is var n && n % 20 == 0 ? (Coded)(n / 20) : throw new JsonException("?");
            public override void Write(Utf8JsonWriter writer, Coded value, JsonSerializerOptions options) => writer.WriteNumberValue((int)value * 20);
        }
        [JsonConverter(typeof(ThrowerConverter))] public class Thrower { public override bool Equals(object? o) => throw new InvalidOperationException(); public override int GetHashCode() => throw new InvalidOperationException(); }
        public class ThrowerConverter : JsonConverter<Thrower>
        {
            public override Thrower Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new Thrower();
            public override void Write(Utf8JsonWriter writer, Thrower value, JsonSerializerOptions options) => writer.WriteStringValue("t");
        }
        public class OptInt : JsonConverter<int?>
        {
            public override int? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.String ? null : reader.GetInt32();
            public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options) => writer.WriteStringValue(value?.ToString() ?? "");
        }
        [JsonConverter(typeof(RecConverter))] public record Rec(int A);
        public class RecConverter : JsonConverter<Rec>
        {
            public override Rec Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new Rec(reader.GetInt32());
            public override void Write(Utf8JsonWriter writer, Rec value, JsonSerializerOptions options) => writer.WriteNumberValue(value.A);
        }
        public class Shows
        {
            public Speeds F { get; set; } = Speeds.VerySlow | Speeds.VeryFast;
            public Coded S { get; set; } = Coded.Fast;
            public Dictionary<Coded, int> Map { get; } = new Dictionary<Coded, int> { [Coded.Fast] = 2 };
            [JsonConverter(typeof(OptInt))] public int? A { get; set; } = 1;
            public Rec R1 { get; } = new Rec(1);
            public Rec R2 { get; } = new Rec(1);
            public JsonElement JA { get; } = JsonDocument.Parse("[1,2,2]").RootElement;
            public List<JsonElement> Js { get; } = JsonDocument.Parse("[2,1,2]").RootElement.EnumerateArray().ToList();
            public List<JsonElement> Mixed { get; } = JsonDocument.Parse("[10,9,null,\"1x\",2]").RootElement.EnumerateArray().ToList();
            public List<Thrower> Throwing { get; } = new List<Thrower> { new Thrower(), new Thrower() };
            public JsonElement JO { get; } = JsonDocument.Parse("{\"a\":1,\"t\":\"x\"}").RootElement;
            public JsonElement JP { get; } = JsonDocument.Parse("{\"t\": \"x\", \"a\": 1}").RootElement;
            public Dictionary<DateTime, int> At { get; } = new Dictionary<DateTime, int> { [new DateTime(2020, 1, 1, 22, 0, 0, DateTimeKind.Utc)] = 9 };
        }

        // What is shown of a converter's value or of JSON is what it compares with and is indexed by.
        [Theory]
        [InlineData("F == \"very-slow, very-fast\""), InlineData("F == \"VerySlow, VeryFast\""), InlineData("S == 20"), InlineData("S == \"20\""), InlineData("S == \"Fast\""), InlineData("Map[20] == 2"), InlineData("Map[\"20\"] == 2"), InlineData("R1 == R2"), InlineData("JO == JP"), InlineData("JA == JA"), InlineData("At[\"2020-01-02T00:00:00+02:00\"] == 9"), InlineData("At[\"2020-01-01T22:00:00Z\"] == 9")]
        public void ShownIsComparedWith(string condition)
        {
            var e = Engine(new Shows());
            Assert.Equal("1", Shown.Json(e.Execute($"o | where {condition} | count").Value));
        }

        [Fact]
        public void JsonIsItsContent()
        {
            var e = Engine(new Shows());
            Assert.Equal("2 1", string.Join(" ", e.Execute("o | get Js | distinct").Items!.Select(Shown.Json)));
            Assert.Equal("2", Shown.Json(e.Execute("o | get Js | where $ == 2 and $ > 1 | count").Value));
            Assert.Equal("1 2 2", string.Join(" ", e.Execute("o | get Js | sort $").Items!.Select(Shown.Json)));
            Assert.Equal("10 9 null \"1x\" 2", string.Join(" ", e.Execute("o | get Mixed | distinct").Items!.Select(Shown.Json)));
            Assert.Equal("2 9 10 \"1x\" null", string.Join(" ", e.Execute("o | get Mixed | sort $").Items!.Select(Shown.Json)));
            Assert.Equal("1", Shown.Json(e.Execute("o | get Mixed | where $ == null | count").Value));
            foreach (var q in new[] { "o | get Throwing | distinct", "o | where Throwing[0] == Throwing[1]", "o | get Throwing | group-by $" }) Assert.True(e.Execute(q).Ok, q);
            Assert.Equal("{\"J\":{" + string.Join(",", Enumerable.Range(0, 20).Select(i => $"\"k{i}\":{i}")) + ",\"…\":\"+2980\"}}", Shown.Json(e.Present(new { J = JsonSerializer.SerializeToElement(Enumerable.Range(0, 3000).ToDictionary(i => "k" + i)) }).Items![0]));
            Assert.Equal("{\"A\":null}", Read("{A: \"\"}", typeof(Opt)).value);
        }

        public class Opt { [JsonConverter(typeof(OptInt))] public int? A { get; set; } }

        // The options may change: so do the texts of enums. A hook that throws is the converter's failure.
        [Fact]
        public void OptionsAreAskedAnew()
        {
            var e = Engine(new Shows());
            Assert.Equal("1", Shown.Json(e.Execute("o | where F == \"very-slow, very-fast\" | count").Value));
            e.JsonOptions = () => throw new InvalidOperationException("no options");
            Assert.Contains("\"$error\":\"getter-threw\"", Shown.Json(e.Execute("o | select R1").Rows![0][0]));
            Assert.False(e.Present(new Rec(1)).Ok);
            e.JsonOptions = null;
            Assert.Equal("1", Shown.Json(e.Execute("o | select R1").Rows![0][0]));
        }

        public class Picks
        {
            [RqlCallable] public string A(JsonElement v) => "new"; [RqlCallable] public string A(DateTime v) => "old";
            [RqlCallable] public string B(System.Text.StringBuilder v) => "new"; [RqlCallable] public string B(DateTime v) => "old";
            [RqlCallable] public string C(Memory<char> v) => "new"; [RqlCallable] public string C(Uri v) => "old";
            [RqlCallable] public string D(Money v) => "new"; [RqlCallable] public string D(DateTime v) => "old";
            [RqlCallable] public string E(JsonElement v) => "new"; [RqlCallable] public string E(Point2 v) => "old";
            [RqlCallable] public string F(JsonElement v) => "new"; [RqlCallable] public string G(Of v) => v.Which;
        }
        public record Point2(int X);
        public class Of { public string Which { get; } public Of(Plain v) { Which = "new"; } public Of(DateTime v) { Which = "old"; } }

        // Dates, ids and constructors were there before converters and JSON: what resolved with them still does.
        [Theory]
        [InlineData("A(\"2020-01-02\")", "old"), InlineData("B(\"2020-01-02\")", "old"), InlineData("C(\"2020-01-02\")", "old"), InlineData("D(\"2020-01-02\")", "old"), InlineData("E({X: 1})", "old"), InlineData("G({v: \"2020-01-02\"})", "old")]
        [InlineData("A(\"x\")", "new"), InlineData("B(\"x\")", "new"), InlineData("D(\"5 USD\")", "new"), InlineData("E([1])", "new"), InlineData("F({X: 1})", "new"), InlineData("G({v: \"Slow\"})", "new")]
        public void LaterConversionsChooseLater(string call, string got)
        {
            var r = Engine(new Picks()).Execute("o | call " + call, options: new QueryOptions { AllowMutation = true });
            Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
            Assert.Equal(got, (string?)r.Rows![0][2]);
        }

        public class Values
        {
            public JsonElement El { get; set; }
            public JsonNode? Node { get; set; }
            public Shape Shape { get; set; } = new Circle { R = 2 };
            public Parts Parts { get; set; }
            public (int, int) Pair { get; set; } = (1, 2);
            public Order Order { get; set; } = new Order();
            public decimal Exact { get; set; } = 1.234567890123456789m;
            public List<Money> List { get; set; } = new List<Money> { new Money { Amount = 1, Currency = "A" } };
            public System.Text.StringBuilder Text { get; set; } = new System.Text.StringBuilder("sb");
            public JsonElement Undefined { get; set; }
            public Place Place { get; set; } = new Place { Color = 255 };
            public JsonDocument Closed { get { var d = JsonDocument.Parse("1"); d.Dispose(); return d; } }
            public DateTime Day { get; set; } = new DateTime(2020, 1, 2);
            public Plain Plain { get; set; }
        }
        public struct Parts { [RqlIgnore] public int Hidden { get; set; } public int Shown { get; set; } }

        [Theory]
        // A value as JSON: what it is shown as, never its members (the host or its author may have hidden them).
        [InlineData("Shape", "\"circle 2\"")]
        [InlineData("List", "[\"1 A\"]")]
        [InlineData("Exact", "1.234567890123456789")]
        [InlineData("Text", "\"sb\"")]
        [InlineData("Day", "\"2020-01-02T00:00:00.0000000\"")]
        [InlineData("Plain", "\"Fast\"")]
        [InlineData("{a: Shape, b: [Exact]}", "{\"a\":\"circle 2\",\"b\":[1.234567890123456789]}")]
        [InlineData("Parts", "!a Parts is no JSON value")]
        [InlineData("Pair", "!a ValueTuple is no JSON value")]
        [InlineData("[Order]", "!a Order is no JSON value")]
        [InlineData("Closed", "!its JSON cannot be read: Cannot access a disposed object.")]
        public void AValueAsJson(string value, string expected)
        {
            foreach (var member in new[] { "El", "Node" })
            {
                var values = new Values();
                var r = Engine(values).Execute($"o | set {member} = {value}", options: new QueryOptions { AllowMutation = true });
                if (expected[0] == '!') Assert.Contains(expected.Substring(1), r.Diagnostics.Single().Message);
                else Assert.Equal((true, expected), (r.Ok, member == "El" ? values.El.GetRawText() : Shown.Json(values.Node)));
            }
            Assert.Contains("its JSON cannot be read", Engine(new Values()).Execute("o | set Node = Undefined", options: new QueryOptions { AllowMutation = true }).Diagnostics.Single().Message);
        }

        [Fact]
        public void ALiveValueForAMemberWithAConverterIsThatValue()
        {
            var values = new Values();
            Assert.True(Engine(values).Execute("o | set Place = {Color: Place.Color, Field: \"10\"}", options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal((255, 16), (values.Place.Color, values.Place.Field));
        }

        [Fact]
        public void AHostValueReachesTheConverterAsItIs()
        {
            var e = Engine();
            Assert.True(e.TryConvertValue(JsonDocument.Parse("{\"a\": 100000000000000000000001, \"b\": 0.1234567890123456789}").RootElement, typeof(JsonNode), out var node, out _));
            Assert.Equal("{\"a\":100000000000000000000001,\"b\":0.1234567890123456789}", Shown.Json((JsonNode)node!));
            Assert.True(e.TryConvertValue(JsonDocument.Parse("{\"amount\": 5}").RootElement, typeof(Money), out var money, out _));
            Assert.Equal("\"5 JPY\"", Show(money));
            Assert.False(e.TryConvertValue("x", typeof(Money), out _, out var error));
            Assert.Equal("MoneyConverter (JSON converter of Money) does not read it: FormatException: give it as \"5 USD\"", error);
        }

        public sealed class CatchAll : JsonConverterFactory
        {
            public override bool CanConvert(Type type) => !type.IsPrimitive && type != typeof(string);
            public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) => throw new InvalidOperationException("claimed " + type.Name);
        }
        public sealed class NoTypes : System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver { public System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => null; }
        public sealed class HalfTextConverter : JsonConverter<HalfText>
        {
            public override HalfText Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new HalfText();
            public override void Write(Utf8JsonWriter writer, HalfText value, JsonSerializerOptions options) => writer.WriteRawValue("{\"a\":[\"\\ud800\"]}");
        }
        [JsonConverter(typeof(HalfTextConverter))] public class HalfText { }

        [Fact]
        public void OptionsAndConvertersThatMisbehave()
        {
            var e = Engine();
            var money = new Money { Amount = 5, Currency = "A" };
            foreach (var options in new[] { new JsonSerializerOptions { Converters = { new CatchAll() } }, new JsonSerializerOptions { TypeInfoResolver = new NoTypes() }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, ReferenceHandler = ReferenceHandler.Preserve } })
            {
                e.JsonOptions = () => options;
                Assert.Equal(("\"5 A\"", "\"6 B\""), (Show(money, e), Read("\"6 B\"", typeof(Money), e).value));
                Assert.Equal("\"0\"", Only(Show(new Place(), e), "Color"));
            }
            // Options that change before the serializer used them.
            var changing = new JsonSerializerOptions();
            e.JsonOptions = () => changing;
            Assert.Equal("{\"C\":1}", Show(new Temp(1), e));
            changing.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            Assert.Equal("{\"c\":1}", Show(new Temp(1), e));
            Assert.False(changing.IsReadOnly); // the host may go on
            Assert.StartsWith("!HalfTextConverter (JSON converter of HalfText) does not write it: InvalidOperationException: ", Show(new HalfText(), e));
            Assert.Equal("{\"V\":{\"$error\":\"getter-threw\"}}", Show(new { V = new HalfText() }, e));
        }

        public sealed class LiveTemp : RqlTypeAdapter<Temp> { protected override bool? Alive(Temp value) => true; }
        [JsonConverter(typeof(MarkedConverter))] public interface IOther { }
        public class TwoInterfaces : IMarked, IOther { public int X { get; set; } }

        [Fact]
        public void WhatIsNotWrittenOrReadByAConverter()
        {
            Assert.Equal("{\"X\":0}", Show(new TwoInterfaces())); // neither
            var e = Engine();
            e.AddAdapter(new LiveTemp());
            Assert.Equal("{\"Celsius\":1,\"Scale\":\"\",\"Others\":null}", Show(new Temp(1), e));
            // The host's kind of a key's type.
            e.Mutations.LiteralKindOf = t => t == typeof(Money) ? LiteralKind.Engine : (LiteralKind?)null;
            Assert.Equal("invalid key '1 A' for Dictionary<Money, int>", Read("{\"1 A\": 2}", typeof(Dictionary<Money, int>), e).error);
        }

        [Fact]
        public void AnotherCopyOfTheSerializerIsAnError()
        {
            var module = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName("Foreign"), System.Reflection.Emit.AssemblyBuilderAccess.Run).DefineDynamicModule("m");
            var attribute = module.DefineType("System.Text.Json.Serialization.JsonConverterAttribute", System.Reflection.TypeAttributes.Public, typeof(Attribute)).CreateType()!;
            var mark = new System.Reflection.Emit.CustomAttributeBuilder(attribute.GetConstructor(Type.EmptyTypes)!, Array.Empty<object>());
            var ofType = module.DefineType("OfType", System.Reflection.TypeAttributes.Public);
            ofType.DefineField("X", typeof(int), System.Reflection.FieldAttributes.Public);
            ofType.SetCustomAttribute(mark);
            var ofMember = module.DefineType("OfMember", System.Reflection.TypeAttributes.Public);
            ofMember.DefineField("X", typeof(int), System.Reflection.FieldAttributes.Public).SetCustomAttribute(mark);
            var (a, b) = (ofType.CreateType()!, ofMember.CreateType()!);
            Assert.Equal("its converter (JSON converter of OfType) cannot be run: its attribute is of another System.Text.Json", Read("{X: 1}", a).error);
            Assert.Equal("!its converter (JSON converter of OfType) cannot be run: its attribute is of another System.Text.Json", Show(Activator.CreateInstance(a)));
            Assert.Equal("'X': its converter (JSON converter of int) cannot be run: its attribute is of another System.Text.Json", Read("{X: 1}", b).error);
            Assert.Equal("{\"X\":{\"$error\":\"getter-threw\"}}", Show(Activator.CreateInstance(b)));
        }

        public sealed class BadAttribute : Attribute { public BadAttribute() { throw new InvalidOperationException("bad"); } }
        [Bad, JsonConverter(typeof(AnyConverterOfBad))] public class BesideBad { public int X { get; set; } }
        public sealed class AnyConverterOfBad : JsonConverter<BesideBad>
        {
            public override BesideBad Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) { reader.Skip(); return new BesideBad(); }
            public override void Write(Utf8JsonWriter writer, BesideBad value, JsonSerializerOptions options) => writer.WriteStringValue("converted");
        }
        public class BadMembers { [Bad, JsonIgnore] public int Hidden { get; set; } public int Shown { get; set; } }

        [Fact]
        public void AnAttributeThatThrowsDoesNotHideTheOthers()
        {
            Assert.Equal("\"converted\"", Show(new BesideBad()));
            Assert.Equal("{\"Shown\":0}", Show(new BadMembers()));
        }

        // ------------------------------------------------------------ overloads and dry runs

        public class Shop
        {
            public string Last = "";
            public Money Price { get; set; }
            [RqlCallable] public void Pay(Money m) => Last = "money " + m.Amount;
            [RqlCallable] public void Pay(string s) => Last = "text " + s;
            [RqlCallable] public void Add(Money m) => Last = "money " + m.Amount;
            [RqlCallable] public void Add(int count, string name = "") => Last = "count " + count;
            [RqlCallable] public void Mark(Code c) => Last = "code " + c;
            [RqlCallable] public void Mark(string s, int n = 0) => Last = "text " + s;
            [RqlCallable] public void Keep(Dictionary<Money, int> m) => Last = "map " + m.Count;
            [RqlCallable] public void Json(JsonElement j) => Last = "json " + j.GetRawText();
            [RqlCallable] public void Json(string s, int n = 0) => Last = "text " + s;
            [RqlCallable] public void Keys(Dictionary<Code, int> m) => Last = "codes " + m.Count;
            [RqlCallable] public void Keys(Dictionary<string, int> m, int n = 0) => Last = "texts " + m.Count;
            [RqlCallable] public void Codes(Dictionary<Code, int> m) => Last = "codes " + string.Join(",", m.Keys);
            [RqlCallable] public void Any(JsonElement j, int a, int b = 0) => Last = "never";
            [RqlCallable] public void Any(Money m) => Last = "money " + m.Amount;
            public Money Own { get; set; } = new Money { Amount = 9, Currency = "X" };
        }

        [Theory]
        // An overload that takes the value without a converter keeps the call; nothing is run for one that is only checked.
        [InlineData("Pay(\"5 USD\")", "text 5 USD", 0)]
        [InlineData("Pay({amount: 5})", "money 5", 1)]
        [InlineData("Add(7)", "count 7", 0)]
        [InlineData("Add(\"5 USD\")", "money 5", 1)]
        [InlineData("Add({m: \"5 USD\"})", "money 5", 2)] // the literal itself first (refused by the converter), then by name
        [InlineData("Add(\"5\")", "!", 1)]
        [InlineData("Mark(\"Blue\")", "code Blue", 0)]
        [InlineData("Mark(\"code-blue\")", "text code-blue", 0)]
        [InlineData("Mark(10)", "code Blue", 0)]
        [InlineData("Keep({\"1 A\": 2})", "map 1", 1)]
        [InlineData("Json(\"a\")", "text a", 0)]
        [InlineData("Json({a: 1})", "json {\"a\":1}", 0)]
        [InlineData("Json(null)", "text ", 0)]
        [InlineData("Json(Own)", "json \"9 X\"", 1)] // what its converter writes, once
        [InlineData("Keys({\"code-blue\": 1})", "texts 1", 0)]
        [InlineData("Keys({Blue: 1})", "codes 1", 0)]
        [InlineData("Codes({\"code-blue\": 1, Red: 2})", "codes Blue,Red", 0)]
        [InlineData("Any(Own)", "money 9", 0)]
        public void OverloadsAreChosenWithoutRunningConverters(string call, string expected, int runs)
        {
            var shop = new Shop();
            var e = Engine(shop);
            foreach (var dry in new[] { true, false })
            {
                Runs = 0;
                var r = e.Execute("o | call " + call, options: new QueryOptions { AllowMutation = true, DryRun = dry });
                Assert.Equal((expected != "!", runs), (r.Ok, Runs));
                Assert.Equal(dry || expected == "!" ? "" : expected, shop.Last);
            }
            Runs = 0;
            Assert.True(e.Execute("o | set Price = \"5 USD\"", options: new QueryOptions { AllowMutation = true, DryRun = true }).Ok);
            Assert.Equal((3, 0L), (Runs, shop.Price.Amount)); // read once, the receipt's old and new values written
        }

        // ------------------------------------------------------------ members

        public class Marks
        {
            public int Shown { get; set; }
            [JsonIgnore] public int Hidden { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int Written { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Read { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int Never { get; set; }
            [Newtonsoft.Json.JsonIgnore] public int ByNewtonsoft { get; set; }
            [IgnoreDataMember] public int ByContract { get; set; }
            [NonSerialized] public int Transient;
            public Nested Nested { get; set; } = new Nested();
        }
        public class Nested { [JsonIgnore] public int Hidden { get; set; } }
        public record Secret(string Name, [property: JsonIgnore] string Key = "none");
        public class OnlyCtor { public OnlyCtor(string name, string key = "k") { Name = name; Seen = key; } public string Name { get; } [JsonIgnore] public string? Key { get; } public string Seen { get; } }
        public class Ids { [JsonIgnore] public int Id { get; set; } = 3; [JsonIgnore] public string Name { get; set; } = "n"; public int X { get; set; } }
        public class MarkedIds { [JsonIgnore, RqlId] public int Key { get; set; } = 3; [JsonIgnore, RqlDisplay] public string Title { get; set; } = "t"; }

        [Fact]
        public void IgnoredMembersAreReadAndSetByPathOnly()
        {
            var marks = new Marks { Hidden = 1, ByNewtonsoft = 2, ByContract = 3, Transient = 4 };
            foreach (var mode in Modes)
            {
                var e = Engine(marks, mode);
                Assert.Equal("{\"Shown\":0,\"Written\":0,\"Read\":0,\"Never\":0,\"Nested\":{}}", Show(marks, e));
                foreach (var (key, mark) in new[] { ("Hidden", "[JsonIgnore]"), ("ByNewtonsoft", "[JsonIgnore]"), ("ByContract", "[IgnoreDataMember]") })
                    Assert.Equal($"member '{key}' of Marks is marked {mark}: a literal cannot set it", Read($"{{{key}: 1}}", typeof(Marks), e).error);
                Assert.Equal("'Nested': member 'Hidden' of Nested is marked [JsonIgnore]: a literal cannot set it", Read("{Nested: {Hidden: 1}}", typeof(Marks), e).error);
                Assert.Equal("no member 'Transient' on Marks", Read("{Transient: 1}", typeof(Marks), e).error);
                Assert.Equal("{\"Shown\":1,\"Written\":2,\"Read\":3,\"Never\":4,\"Nested\":{}}", Read("{Shown: 1, Written: 2, Read: 3, Never: 4}", typeof(Marks), e).value);
                Assert.Equal(new[] { "Shown", "Written", "Read", "Never", "Nested" }, e.LiteralShapes(typeof(Marks))[0].Select(k => k.Name));
                Assert.Equal("[1,2,3,null]", "[" + string.Join(",", e.Execute("o | select Hidden ByNewtonsoft ByContract Transient").Rows!.Single().Select(Shown.Json)) + "]");
                Assert.Equal("{\"name\":\"Hidden\",\"type\":\"int\",\"writable\":true,\"explicitOnly\":true}", Shown.Json(e.DescribeTypes().First(t => (string?)t["name"] == "Marks")["members"]!.AsArray().First(m => (string?)m!["name"] == "Hidden")));
                var set = e.Execute("o | set Hidden = Hidden + 1", options: new QueryOptions { AllowMutation = true });
                Assert.True(set.Ok);
                marks.Hidden--;
                Assert.Equal("{\"Name\":\"a\"}", Read("{Name: \"a\"}", typeof(Secret), e).value);
                foreach (var (type, key) in new[] { (typeof(Secret), "{Name: \"a\", Key: \"b\"}"), (typeof(OnlyCtor), "{name: \"a\", key: \"b\"}") })
                    Assert.StartsWith($"member 'Key' of {type.Name} is marked [JsonIgnore]: a literal cannot set it; constructors: {type.Name}(string ", Read(key, type, e).error);
                Assert.Equal("{\"Name\":\"a\",\"Seen\":\"k\"}", Read("{name: \"a\"}", typeof(OnlyCtor), e).value);
                // Neither identity nor display member, unless RQL's own attribute says so.
                Assert.Equal(("Ids@", "{\"X\":0}"), (e.RefOf(new Ids()).Substring(0, 4), Show(new Ids(), e)));
                Assert.Equal("{\"$ref\":\"MarkedIds#3\",\"name\":\"t\"}", Show(new MarkedIds(), e));
            }
        }

        public class Named
        {
            [JsonPropertyName("klass")] public string? Class { get; set; }
            [Newtonsoft.Json.JsonProperty("n")] public int Count { get; set; }
            [JsonPropertyName("other")] public int A { get; set; }
            [JsonPropertyName("OTHER")] public int B { get; set; }
            [JsonPropertyName("Count")] public int C { get; set; }
            [JsonPropertyName("secret"), JsonIgnore] public int Hidden { get; set; }
        }
        public class NamedOver { public NamedOver(string n) { Label = n; } public string Label { get; } [JsonPropertyName("n")] public int Count { get; set; } }
        public class IncludedId { [JsonInclude] public int Id { get; private set; } }
        public class NamedCtor { public NamedCtor(string title) { Title = title; } [JsonPropertyName("t")] public string Title { get; } }

        [Theory]
        [InlineData(typeof(Named), "{klass: \"a\", n: 1}", "{\"Class\":\"a\",\"Count\":1,\"A\":0,\"B\":0,\"C\":0}")]
        [InlineData(typeof(Named), "{KLASS: \"a\", Count: 2}", "{\"Class\":\"a\",\"Count\":2,\"A\":0,\"B\":0,\"C\":0}")] // a member's own name first
        [InlineData(typeof(Named), "{Class: \"a\"}", "{\"Class\":\"a\",\"Count\":0,\"A\":0,\"B\":0,\"C\":0}")]
        [InlineData(typeof(Named), "{other: 1}", "!no member 'other' on Named")] // two have it
        [InlineData(typeof(Named), "{secret: 1}", "!member 'Hidden' of Named is marked [JsonIgnore]: a literal cannot set it")]
        [InlineData(typeof(NamedOver), "{n: \"a\"}", "{\"Label\":\"a\",\"Count\":0}")] // a parameter's own name first
        [InlineData(typeof(IncludedId), "{Id: 5}", "{\"Id\":5}")] // a new object has no identity yet
        [InlineData(typeof(NamedCtor), "{t: \"a\"}", "{\"Title\":\"a\"}")]
        [InlineData(typeof(NamedCtor), "{Title: \"a\"}", "{\"Title\":\"a\"}")]
        [InlineData(typeof(Included), "{Size: 5}", "{\"Size\":5,\"Plain\":0,\"Locked\":0}")]
        [InlineData(typeof(Included), "{Plain: 5}", "!member 'Plain' of Included is read-only")]
        [InlineData(typeof(Included), "{Locked: 5}", "!member 'Locked' of Included is read-only")]
        [InlineData(typeof(Extended), "{Known: 1}", "{\"Known\":1,\"Must\":0,\"Rest\":null}")] // [JsonRequired] is not enforced
        [InlineData(typeof(Extended), "{Nope: 1}", "!no member 'Nope' on Extended")]
        [InlineData(typeof(Extended), "{Rest: {a: [1]}}", "{\"Known\":0,\"Must\":0,\"Rest\":{\"a\":[1]}}")]
        [InlineData(typeof(Animal), "{$type: \"dog\", Barks: 2}", "{\"Barks\":2}")]
        [InlineData(typeof(Animal), "{$type: 7, Lives: 9}", "{\"Lives\":9}")]
        [InlineData(typeof(Animal), "{$type: \"Dog\", Barks: 2}", "{\"Barks\":2}")] // the class's name too
        [InlineData(typeof(Animal), "{kind: \"dog\", Barks: 2}", "{\"Barks\":2}")]
        [InlineData(typeof(Animal), "{kind: \"money\", amount: 5}", "!no concrete type named 'money' derives from Animal (did you mean 'Monkey'?)")]
        [InlineData(typeof(Animal), "{kind: \"fish\", Any: 5}", "\"fish\"")] // its own converter gets the rest
        [InlineData(typeof(Animal), "{Barks: 2}", "!Animal is abstract; add \"$type\" to choose a concrete type")]
        [InlineData(typeof(Dog), "{Barks: 3}", "{\"Barks\":3}")]
        public void KeysMayBeTheSerializersNames(Type type, string literal, string expected)
        {
            foreach (var mode in Modes)
            {
                var (value, error) = Read(literal, type, Engine(null, mode));
                Assert.Equal(expected, error == "" ? value : "!" + error.Split("; constr")[0]);
            }
        }

        public class Included { [JsonInclude] public int Size { get; private set; } public int Plain { get; private set; } [JsonInclude, RqlReadOnly] public int Locked { get; private set; } }
        public class Extended { public int Known { get; set; } [JsonRequired] public int Must { get; set; } [JsonExtensionData] public Dictionary<string, JsonElement>? Rest { get; set; } }
        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(Dog), "dog"), JsonDerivedType(typeof(Cat), 7), JsonDerivedType(typeof(Fish), "fish")]
        public abstract class Animal { }
        public class Dog : Animal { public int Barks { get; set; } }
        public class Cat : Animal { public int Lives { get; set; } }
        public class Monkey : Animal { }
        [JsonConverter(typeof(AnyConverterOfFish))] public class Fish : Animal { }
        public sealed class AnyConverterOfFish : JsonConverter<Fish>
        {
            public override Fish Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => JsonElement.ParseValue(ref reader).EnumerateObject().Single().Name == "Any" ? new Fish() : throw new JsonException("?");
            public override void Write(Utf8JsonWriter writer, Fish value, JsonSerializerOptions options) => writer.WriteStringValue("fish");
        }

        [Fact]
        public void IncludedMembersAreNotSetByPath()
        {
            var r = Engine(new Included()).Execute("o | set Size = 1", options: new QueryOptions { AllowMutation = true });
            Assert.Equal("readonly-member", r.Diagnostics.Single().Code);
        }

        // ------------------------------------------------------------ Newtonsoft

        [Newtonsoft.Json.JsonConverter(typeof(MoneyConverter))] public class ByNewtonsoft { public int X { get; set; } }
        [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))] public enum NewtonsoftEnum { A }
        [Newtonsoft.Json.JsonConverter(typeof(MoneyConverter))] public class Adapted { public int X { get; set; } }
        public sealed class AdaptedAdapter : RqlTypeAdapter<Adapted> { }
        public class NewtonsoftHolder { public ByNewtonsoft? A { get; set; } public NewtonsoftEnum B { get; set; } public Adapted? C { get; set; } }

        [Fact]
        public void ANewtonsoftConverterIsNotRunAndTheHostIsToldOnce()
        {
            var told = new List<string>();
            var e = Engine();
            e.AddAdapter(new AdaptedAdapter());
            Assert.Equal("{\"X\":1}", Read("{X: 1}", typeof(ByNewtonsoft), e).value);
            for (int i = 0; i < 2; i++) // types met before the hook, and after
            {
                e.TypeWarning = (t, text) => { told.Add(t.Name + ": " + text); throw new InvalidOperationException("ignored"); };
                Show(new NewtonsoftHolder { A = new ByNewtonsoft(), C = new Adapted() }, e);
                Show(NewtonsoftEnum.A, e);
            }
            Assert.Equal(new[] { "ByNewtonsoft: ByNewtonsoft has the Newtonsoft.Json converter MoneyConverter, which is not run: its values are read and shown by their members. Add an RQL adapter for the type, or a System.Text.Json converter, to read and show it another way." }, told);
        }
    }
}
