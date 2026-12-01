using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>An excluded type is made by the host's own code only (spec §4.5), whatever kind of type it is.</summary>
    public class ExcludedTypesTests
    {
        public class OwnMap : Dictionary<string, int> { }
        public class OwnList : List<int> { }
        public class ModeMap : Dictionary<Mode, int> { }
        public class GuidMap : Dictionary<Guid, int> { }
        public class KeyMap : Dictionary<Key, int> { }
        public enum Mode { Off, On }

        [JsonConverter(typeof(Converter<Parsed>))] public class Parsed { public string? Text; }
        [JsonConverter(typeof(Converter<ParsedStruct>))] public struct ParsedStruct { public string? Text; }
        [JsonConverter(typeof(Converter<Key>))] public struct Key { public string? Text; }

        public static int Reads;

        public sealed class Converter<T> : JsonConverter<T> where T : new()
        {
            public override bool HandleNull => true;
            public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            {
                Reads++;
                object made = new T();
                typeof(T).GetField("Text")!.SetValue(made, JsonElement.ParseValue(ref reader).ToString());
                return (T)made;
            }
            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue((string?)typeof(T).GetField("Text")!.GetValue(value));
        }

        private static readonly Type[] Excluded =
            { typeof(OwnMap), typeof(OwnList), typeof(Parsed), typeof(ParsedStruct), typeof(Key), typeof(JsonElement), typeof(JsonObject), typeof(StringBuilder), typeof(Mode), typeof(Uri) };

        private static RqlEngine Engine(params Type[] more) => new RqlEngine().ExcludeTypes(t => Excluded.Contains(t) || more.Contains(t));

        [Theory]
        [InlineData(typeof(OwnMap), "{a: 1}")] [InlineData(typeof(OwnMap), "{}")] [InlineData(typeof(OwnList), "[1]")] [InlineData(typeof(OwnList), "[]")]
        [InlineData(typeof(Parsed), "{a: 1}")] [InlineData(typeof(Parsed), "\"x\"")] [InlineData(typeof(Parsed), "5")] [InlineData(typeof(Parsed), "[1]")]
        [InlineData(typeof(ParsedStruct), "\"x\"")] [InlineData(typeof(ParsedStruct?), "\"x\"")]
        [InlineData(typeof(List<Parsed>), "[]")] [InlineData(typeof(Parsed[]), "[\"x\"]")] [InlineData(typeof(IReadOnlyList<Parsed>), "[\"x\"]")] [InlineData(typeof(HashSet<Parsed>), "[\"x\"]")]
        [InlineData(typeof(ImmutableArray<Parsed>), "[\"x\"]")] [InlineData(typeof(Parsed[,]), "[[\"x\"]]")] [InlineData(typeof(ReadOnlyMemory<Parsed>), "[\"x\"]")]
        [InlineData(typeof(Dictionary<string, Parsed>), "{k: \"x\"}")] [InlineData(typeof(IDictionary<Parsed, int>), "{k: 1}")]
        [InlineData(typeof(KeyValuePair<string, Parsed>), "{Key: \"k\", Value: \"x\"}")] [InlineData(typeof((int, Parsed)), "{Item1: 1, Item2: \"x\"}")]
        [InlineData(typeof(JsonElement), "{a: 1}")] [InlineData(typeof(JsonObject), "{a: 1}")] [InlineData(typeof(StringBuilder), "\"x\"")]
        [InlineData(typeof(Mode), "On")] [InlineData(typeof(Mode), "1")] [InlineData(typeof(Uri), "\"https://example.com/\"")]
        public void NoLiteralBuildsOne(Type type, string literal)
        {
            var refused = Nullable.GetUnderlyingType(type) ?? type;
            var e = Engine();
            e.Mutations.LiteralRefusalHint = t => t == refused ? "name it" : null;
            int reads = Reads;
            Assert.False(e.TryEvaluateValue(literal, type, out var v, out var error));
            Assert.Null(v);
            Assert.Equal(TypeModel.FriendlyName(refused) + " is excluded by the host; name it", error);
            Assert.Equal(reads, Reads);
            Assert.True(new RqlEngine().TryEvaluateValue(literal, type, out _, out _) || refused.Name.StartsWith("ImmutableArray") || type == typeof(IDictionary<Parsed, int>));
        }

        [Fact]
        public void NoValueOfTheHostsBuildsOne()
        {
            var json = JsonDocument.Parse("{\"a\": 1}").RootElement;
            foreach (var (value, type) in new (object, Type)[] { (json, typeof(Parsed)), (json, typeof(OwnMap)), (new[] { 1 }, typeof(OwnList)), ("On", typeof(Mode)), ("x", typeof(Parsed)) })
            {
                Assert.False(Engine().TryConvertValue(value, type, out _, out var error));
                Assert.Equal(TypeModel.FriendlyName(type) + " is excluded by the host", error);
            }
        }

        [Fact]
        public void StandInsForInterfacesAndKeysAreRefused()
        {
            var e = Engine(typeof(Dictionary<string, int>), typeof(List<int>));
            Assert.False(e.TryEvaluateValue("{a: 1}", typeof(IDictionary<string, int>), out _, out var error));
            Assert.Equal("Dictionary<string, int> is excluded by the host", error);
            Assert.False(e.TryEvaluateValue("[1]", typeof(IList<int>), out _, out error));
            Assert.Equal("List<int> is excluded by the host", error);
            Assert.False(e.TryEvaluateValue("{On: 1}", typeof(ModeMap), out _, out error));
            Assert.Equal("Mode is excluded by the host", error);
            int reads = Reads;
            Assert.False(e.TryEvaluateValue("{x: 1}", typeof(KeyMap), out _, out error));
            Assert.Equal("Key is excluded by the host", error);
            // Reading by a key finds the one that is shown so and makes none.
            e.AddSource("m", () => new[] { new KeyMap { [new Key { Text = "x" }] = 7 } });
            Assert.Equal("7", e.Execute("m | select $[\"x\"] as v").Rows![0][0]!.ToJsonString());
            // Nor does a path write a new one.
            var modes = new ModeMap { [Mode.Off] = 1 };
            e.Mutations.Enabled = true;
            e.AddSource("h", () => new MapHolder { Modes = modes });
            Assert.True(e.Mutate("h | set Modes[\"Off\"] = 2").Ok);
            Assert.Equal("coercion-failed", e.Mutate("h | set Modes[\"On\"] = 2").Diagnostics[0].Code);
            Assert.Equal(2, Assert.Single(modes).Value);
            // An adapter makes one, though the type has a converter.
            e.AddAdapter(new KeyAdapter());
            Assert.True(e.TryEvaluateValue("{x: 1}", typeof(KeyMap), out var made, out _));
            Assert.Equal("adapter x", Assert.Single((KeyMap)made!).Key.Text);
            Assert.Equal(reads, Reads);
        }

        private sealed class ModeAdapter : RqlTypeAdapter<Mode>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                (result, reason) = (Mode.On, null);
                return value is string ? AdapterOutcome.Ok : AdapterOutcome.NotHandled;
            }
        }

        [Fact]
        public void TheHostsOwnCodeMakesAScalarKey()
        {
            var e = Engine(typeof(Guid));
            var id = Guid.NewGuid();
            Assert.False(e.TryEvaluateValue($"{{\"{id}\": 1}}", typeof(GuidMap), out _, out _));
            e.Mutations.CoerceText = (t, s) => t == typeof(Guid) ? Guid.Parse(s) : (object?)null;
            Assert.True(e.TryEvaluateValue($"{{\"{id}\": 1}}", typeof(GuidMap), out var ids, out _));
            Assert.Equal(id, Assert.Single((GuidMap)ids!).Key);
            e.AddAdapter(new ModeAdapter());
            Assert.True(e.TryEvaluateValue("{On: 1}", typeof(ModeMap), out var made, out _));
            Assert.Equal(Mode.On, Assert.Single((ModeMap)made!).Key);
            var modes = new ModeMap();
            e.Mutations.Enabled = true;
            e.AddSource("h", () => new MapHolder { Modes = modes });
            Assert.True(e.Mutate("h | set Modes[\"On\"] = 2").Ok);
            Assert.Equal(2, modes[Mode.On]);
        }

        public class MapHolder { public ModeMap Modes { get; set; } = new ModeMap(); }

        private sealed class KeyAdapter : RqlTypeAdapter<Key>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                (result, reason) = (new Key { Text = "adapter " + value }, null);
                return AdapterOutcome.Ok;
            }
        }

        [JsonConverter(typeof(BaseConverter))] public class Base { }
        public class Derived : Base { }
        public sealed class BaseConverter : JsonConverter<Base>
        {
            public override Base Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetInt32() == 1 ? new Derived() : new Base();
            public override void Write(Utf8JsonWriter writer, Base value, JsonSerializerOptions options) => writer.WriteNumberValue(0);
        }

        [Fact]
        public void AConverterGivesNoneOfADerivedType()
        {
            var e = Engine(typeof(Derived));
            Assert.True(e.TryEvaluateValue("0", typeof(Base), out _, out _));
            Assert.False(e.TryEvaluateValue("1", typeof(Base), out var v, out var error));
            Assert.Null(v);
            Assert.Equal("Derived is excluded by the host", error);
        }

        private sealed class ParsedAdapter : RqlTypeAdapter<Parsed>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                reason = null;
                result = value is string s ? new Parsed { Text = "adapter " + s } : null;
                return result == null ? AdapterOutcome.NotHandled : AdapterOutcome.Ok;
            }
        }

        [Fact]
        public void TheHostsOwnCodeMakesOne()
        {
            var e = Engine();
            e.AddAdapter(new ParsedAdapter());
            Assert.True(e.TryEvaluateValue("\"x\"", typeof(Parsed), out var v, out _));
            Assert.Equal("adapter x", ((Parsed)v!).Text);
            Assert.False(e.TryEvaluateValue("5", typeof(Parsed), out _, out _));
            e = Engine();
            e.Mutations.CoerceText = (t, s) => t == typeof(Parsed) ? new Parsed { Text = "host " + s } : null;
            Assert.True(e.TryEvaluateValue("\"x\"", typeof(Parsed), out v, out _));
            Assert.Equal("host x", ((Parsed)v!).Text);
            Assert.True(e.TryConvertValue(v, typeof(Parsed), out var same, out _)); // it is one already
            Assert.Same(v, same);
            Assert.True(e.TryEvaluateValue("null", typeof(Parsed), out v, out _));
            Assert.False(e.TryEvaluateValue("null", typeof(ParsedStruct), out _, out _)); // its converter would take it
            Assert.True(e.TryEvaluateValue("null", typeof(ParsedStruct?), out _, out _));
        }
    }
}
