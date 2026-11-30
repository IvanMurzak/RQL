using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Rql.Execution
{
    /// <summary>
    /// The System.Text.Json converter an author put on a type or member (spec §13 "Serializer attributes"). It always runs
    /// inside the serializer, so it behaves as the author tested it (null, factories, too much or too little read), as the converter of a
    /// property: a host's converter for every enum or object would win over a type's own.
    /// </summary>
    internal sealed class JsonConversion
    {
        private readonly JsonConverterAttribute? _attribute; // null: unusable
        private readonly string? _unusable;
        private JsonConverter? _made;
        private Type? _as;

        private JsonConversion(Type type, string name, JsonConverterAttribute? attribute, string? unusable)
        {
            Type = type;
            Name = name;
            _attribute = attribute;
            _unusable = unusable;
        }

        /// <summary>The type that has the attribute; for a member its type.</summary>
        public Type Type { get; }

        /// <summary>The converter's class, as messages and texts name it.</summary>
        public string Name { get; }

        public string Text => $"{Name} (JSON converter of {TypeModel.FriendlyName(Type)})";

        // ------------------------------------------------------------ finding

        // Base classes and interfaces are asked for every type that has them.
        private static readonly ConditionalWeakTable<Type, JsonConversion?[]> Known = new ConditionalWeakTable<Type, JsonConversion?[]>();

        public static JsonConversion? OfType(Type type) => Known.GetValue(type, t => new[] { Find(t) })[0];

        private static JsonConversion? Find(Type type)
        {
            foreach (var a in SerializerMarks.Attributes(type))
            {
                if (a is JsonConverterAttribute c) return new JsonConversion(type, NameOf(c), c, null);
                if (IsForeign(a)) return OfForeign(type);
            }
            return null;
        }

        /// <summary>The converter that writes values of a class: its own, the nearest base class's, or that of the only interface with one.</summary>
        public static JsonConversion? OfValues(Type type, JsonConversion? own)
        {
            if (own != null) return own;
            for (var b = type.BaseType; b != null && b != typeof(object) && b != typeof(ValueType) && b != typeof(Enum); b = b.BaseType)
                if (OfType(b) is JsonConversion inherited) return inherited;
            JsonConversion? only = null;
            foreach (var i in type.GetInterfaces())
            {
                if (!(OfType(i) is JsonConversion c)) continue;
                if (only != null) return null;
                only = c;
            }
            return only;
        }

        /// <summary>The attribute of another copy of System.Text.Json: not run, and never built or read member by member without a word.</summary>
        public static bool IsForeign(Attribute a) => !(a is JsonConverterAttribute) && a.GetType().FullName == typeof(JsonConverterAttribute).FullName;

        public static JsonConversion OfForeign(Type type) => new JsonConversion(type, "its converter", null, "its attribute is of another System.Text.Json");

        public static JsonConversion OfMember(JsonConverterAttribute attribute, Type type) =>
            new JsonConversion(type, NameOf(attribute), attribute, null);

        private static string NameOf(JsonConverterAttribute a) => TypeModel.ShortName(a.ConverterType ?? a.GetType());

        // ------------------------------------------------------------ running

        // Not JsonSerializerOptions.Default: it has no types where reflection is switched off (NativeAOT), which a converter does not need.
        private static readonly JsonSerializerOptions Default = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

        /// <summary>The host's options, else the serializer's defaults.</summary>
        internal static JsonSerializerOptions Options(TypeModel model) => model.JsonOptions?.Invoke() ?? Default;

        /// <summary>The value a literal stands for; never called while a conversion is only checked (a probe).</summary>
        public bool TryRead(TypeModel model, object? value, Type target, out object? result, out string why)
        {
            result = null;
            if (!JsonForm.TryOf(model, value, out var json, out why)) return false;
            try
            {
                if (_unusable != null) { why = $"{Text} cannot be run: {_unusable}"; return false; }
                result = ((Holder)JsonSerializer.Deserialize(new JsonObject { ["v"] = json }, typeof(Holder), HolderOptions(model))!).Value;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                why = $"{Text} does not read it: {Reason(ex)}";
                return false;
            }
            if (result == null ? !target.IsValueType : target.IsInstanceOfType(result)) return true;
            why = $"{Text} made {(result == null ? "null" : "a " + TypeModel.FriendlyName(result.GetType()))}, not a {TypeModel.FriendlyName(target)}";
            result = null;
            return false;
        }

        /// <summary>The JSON its converter writes; a <see cref="RqlException"/> (<c>getter-threw</c>) when it fails.</summary>
        public JsonElement Write(TypeModel model, object value)
        {
            if (_unusable != null) throw new RqlException("getter-threw", $"{Text} cannot be run: {_unusable}");
            try
            {
                return JsonSerializer.SerializeToElement(new Holder { Value = value }, HolderOptions(model)).GetProperty("v");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                throw new RqlException("getter-threw", $"{Text} does not write it: {Reason(ex)}");
            }
        }

        private static string Reason(Exception ex)
        {
            // The serializer's "could not be converted" has the converter's own reason inside.
            while ((ex is TargetInvocationException || ex is JsonException) && ex.InnerException != null) ex = ex.InnerException;
            var text = ex.Message;
            // "… Path: $ | LineNumber: 0 | …" is about JSON the caller never saw.
            int path = text.IndexOf(" Path: $", StringComparison.Ordinal);
            if (path > 0) text = text.Substring(0, path);
            return ex is JsonException ? text : ex.GetType().Name + ": " + text;
        }

        private sealed class Holder { public object? Value; }

        private readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> _options = new ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions>();

        private JsonSerializerOptions HolderOptions(TypeModel model)
        {
            var options = Options(model);
            // Options that may still change are copied every time.
            return options.IsReadOnly ? _options.GetValue(options, Copy) : Copy(options);
        }

        // The serializer's own way to give one property a converter; generic helpers per type would not exist under AOT.
        // The converter itself gets the same options without it.
        private JsonSerializerOptions Copy(JsonSerializerOptions options) =>
            new JsonSerializerOptions(options) { TypeInfoResolver = new HolderResolver(this, options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()) };

        private sealed class HolderResolver : IJsonTypeInfoResolver
        {
            private readonly JsonConversion _conversion;
            private readonly IJsonTypeInfoResolver _next;

            public HolderResolver(JsonConversion conversion, IJsonTypeInfoResolver next) { _conversion = conversion; _next = next; }

            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            {
                if (type != typeof(Holder)) return _next.GetTypeInfo(type, options);
                var info = JsonTypeInfo.CreateJsonTypeInfo<Holder>(options);
                info.CreateObject = () => new Holder();
                var made = _conversion.Make();
                var p = info.CreateJsonPropertyInfo(_conversion._as!, "v");
                p.CustomConverter = made;
                p.Get = h => ((Holder)h).Value;
                p.Set = (h, v) => ((Holder)h).Value = v;
                p.ShouldSerialize = (_, __) => true;
                info.Properties.Add(p);
                return info;
            }
        }

        private JsonConverter Make()
        {
            if (_made != null) return _made;
            var made = _attribute!.ConverterType != null ? (JsonConverter)Activator.CreateInstance(_attribute.ConverterType)! : _attribute.CreateConverter(Type);
            if (made == null) throw new InvalidOperationException($"{Name} is not created");
            var under = Nullable.GetUnderlyingType(Type);
            _as = under == null || made.CanConvert(Type) ? Type : under;
            if (!made.CanConvert(_as)) throw new InvalidOperationException($"{Name} does not convert {TypeModel.FriendlyName(Type)}");
            return _made = made;
        }
    }

    /// <summary>RQL values as the JSON they stand for.</summary>
    internal static class JsonForm
    {
        /// <summary>False with a reason for values that are no JSON (live objects).</summary>
        public static bool TryOf(TypeModel model, object? value, out JsonNode? json, out string why)
        {
            why = "";
            json = null;
            try { json = Of(model, value, 0); return true; }
            catch (RqlException ex) { why = ex.Message; return false; }
        }

        private static JsonNode? Of(TypeModel model, object? v, int depth)
        {
            if (depth > Compiler.MaxCompareDepth) throw Refused($"values nested deeper than {Compiler.MaxCompareDepth} levels");
            switch (v)
            {
                case null: return null;
                case Missing _:
                case Unknown _:
                case RqlError _: throw Refused("value is " + V.Describe(v));
                case bool b: return JsonValue.Create(b);
                case string s: return JsonValue.Create(s);
                case char c: return JsonValue.Create(c.ToString());
                case JsonElement e: return JsonNode.Parse(e.GetRawText());
                case JsonDocument d: return JsonNode.Parse(d.RootElement.GetRawText());
                case JsonNode n: return n.DeepClone();
                case ObjectValue o:
                {
                    var obj = new JsonObject();
                    foreach (var kv in o) obj[kv.Key] = Of(model, kv.Value, depth + 1);
                    return obj;
                }
            }
            var info = model.Info(v.GetType());
            if (!(v is Enum) && info.WriteConversion == null)
            {
                if (V.Exact(v) is BigInteger exact) return JsonNode.Parse(exact.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (v is float f) return Encoder.Number(double.Parse(V.FormatNumber(f), System.Globalization.CultureInfo.InvariantCulture));
                if (V.TryNumber(v, out var d)) return Encoder.Number(d);
                if (V.ScalarText(v) is string text) return JsonValue.Create(text);
                if (info.IsMap)
                {
                    var obj = new JsonObject();
                    foreach (var e in V.EnumerateMap(v, info)) obj[Compiler.ToText(((MapEntry)e!).Key)] = Of(model, ((MapEntry)e).Value, depth + 1);
                    return obj;
                }
                if (info.IsList)
                {
                    var list = new JsonArray();
                    foreach (var e in V.Iterate(v)) list.Add(Of(model, e, depth + 1));
                    return list;
                }
                if (!info.IsStruct) throw Refused($"a {info.ShortName} is no JSON value");
            }
            if (v is Enum && info.WriteConversion == null) return JsonValue.Create(v.ToString());
            try { return JsonSerializer.SerializeToNode(v, v.GetType(), JsonConversion.Options(model)); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { throw Refused($"a {info.ShortName} is no JSON value: {ex.Message}"); }
        }

        private static RqlException Refused(string why) => new RqlException("coercion-failed", why);
    }
}
