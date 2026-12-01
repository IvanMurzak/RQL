using System;
using System.Collections.Concurrent;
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
        private readonly bool _ofType;
        private Tuple<JsonConverter, Type>? _made; // and the type it converts, which may be the one a Nullable wraps

        private JsonConversion(Type type, string name, JsonConverterAttribute? attribute, string? unusable, bool ofType = false)
        {
            _ofType = ofType;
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
        private static readonly TypeCache<JsonConversion?[]> Known = new TypeCache<JsonConversion?[]>();

        public static JsonConversion? OfType(Type type) => Known.GetOrAdd(type, t => new[] { Find(t) })[0];

        private static JsonConversion? Find(Type type)
        {
            foreach (var a in SerializerMarks.Attributes(type))
            {
                if (a is JsonConverterAttribute c) return new JsonConversion(type, NameOf(c), c, null, ofType: true);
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
        private static readonly JsonSerializerOptions Default = MakeDefault();

        private static JsonSerializerOptions MakeDefault()
        {
            var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            options.MakeReadOnly();
            return options;
        }

        /// <summary>The host's options, else the serializer's defaults.</summary>
        internal static JsonSerializerOptions Options(TypeModel model) => model.JsonOptions?.Invoke() ?? Default;

        /// <summary>The value a literal stands for; never called while a conversion is only checked (a probe).</summary>
        /// <param name="nullable">Whether null is a value of what is read.</param>
        public bool TryRead(TypeModel model, object? value, Type target, bool nullable, out object? result, out string why)
        {
            result = null;
            if (!JsonForm.TryOf(model, value, false, out var json, out why)) return false;
            try
            {
                if (_unusable != null) { why = $"{Text} cannot be run: {_unusable}"; return false; }
                result = ((Holder)JsonSerializer.Deserialize(new JsonObject { ["v"] = json }, typeof(Holder), HolderOptions(Options(model), model))!).Value;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                why = $"{Text} does not read it: {Reason(ex)}";
                return false;
            }
            if (result == null ? nullable || !target.IsValueType : target.IsInstanceOfType(result)) return true;
            why = $"{Text} made {(result == null ? "null" : "a " + TypeModel.FriendlyName(result.GetType()))}, not a {TypeModel.FriendlyName(target)}";
            result = null;
            return false;
        }

        /// <summary>The JSON its converter writes; a <see cref="RqlException"/> (<c>getter-threw</c>) when it fails.</summary>
        public JsonElement Write(TypeModel model, object value)
        {
            JsonSerializerOptions options;
            try { options = Options(model); }
            catch (Exception ex) when (V.Host(ex)) { throw new RqlException("getter-threw", $"{Text} does not write it: {Reason(ex)}"); }
            return Write(options, value, model);
        }

        /// <param name="model">The model whose options they are; null: the caller's own.</param>
        public JsonElement Write(JsonSerializerOptions options, object value, TypeModel? model = null)
        {
            if (_unusable != null) throw new RqlException("getter-threw", $"{Text} cannot be run: {_unusable}");
            try
            {
                var json = JsonSerializer.SerializeToElement(new Holder { Value = value }, HolderOptions(options, model)).GetProperty("v");
                Check(json);
                return json;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                throw new RqlException("getter-threw", $"{Text} does not write it: {Reason(ex)}");
            }
        }

        // Text written raw may be no text at all (half a surrogate pair): found here, not while a result is made.
        private static void Check(JsonElement json)
        {
            switch (json.ValueKind)
            {
                case JsonValueKind.String: json.GetString(); break;
                case JsonValueKind.Array: foreach (var e in json.EnumerateArray()) Check(e); break;
                case JsonValueKind.Object:
                    foreach (var p in json.EnumerateObject()) { _ = p.Name; Check(p.Value); }
                    break;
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

        /// <summary>A copy of options with this converter's holder, and what it was made of: options may change until the serializer itself used them.</summary>
        internal sealed class Copied
        {
            public Copied(JsonSerializerOptions from, JsonSerializerOptions options, object?[] of) { From = from; Options = options; Of = of; }
            public readonly JsonSerializerOptions From, Options;
            public readonly object?[] Of;
        }

        // A member's converter may be of a context that is unloaded before its type: double in a plugin's class.
        private Type Owner => (_attribute?.ConverterType ?? _attribute?.GetType()) is Type converter && Collectible.IsForeign(converter) ? converter : Type;

        // The last copy for a caller's own options. Weak: the options are the caller's, a conversion may live as long as RQL.
        private WeakReference<Copied>? _last;

        private JsonSerializerOptions HolderOptions(JsonSerializerOptions options, TypeModel? model)
        {
            // A model's options live as long as it does; its copies are kept there, per type (never by the options, which may be
            // the process's own and outlive every converter).
            var copies = model?.ConverterOptions.GetOrAdd(Owner, _ => new ConcurrentDictionary<JsonConversion, Copied>());
            Copied? known = null;
            if (copies != null) copies.TryGetValue(this, out known);
            else _last?.TryGetTarget(out known);
            if (known != null && ReferenceEquals(known.From, options) && (options.IsReadOnly || known.Of.SequenceEqual(Contents(options)))) return known.Options;
            var made = new Copied(options, Copy(options), Contents(options));
            if (copies != null) copies[this] = made;
            else _last = new WeakReference<Copied>(made);
            return made.Options;
        }

        // Boxed values, so that they compare by value.
        private static object?[] Contents(JsonSerializerOptions o) => o.Converters.Concat(new object?[]
        {
            o.TypeInfoResolver, o.PropertyNamingPolicy, o.DictionaryKeyPolicy, o.Encoder, o.ReferenceHandler, o.DefaultIgnoreCondition, o.NumberHandling, o.PropertyNameCaseInsensitive,
            o.IncludeFields, o.IgnoreReadOnlyFields, o.IgnoreReadOnlyProperties, o.AllowTrailingCommas, o.ReadCommentHandling, o.UnmappedMemberHandling, o.PreferredObjectCreationHandling,
            o.UnknownTypeHandling, o.MaxDepth, o.DefaultBufferSize, o.WriteIndented,
        }).ToArray();

        // The serializer's own way to give one property a converter; generic helpers per type would not exist under AOT.
        // The converter itself gets the same options without it.
        private JsonSerializerOptions Copy(JsonSerializerOptions options)
        {
            var copy = new JsonSerializerOptions(options) { TypeInfoResolver = new HolderResolver(this, options.TypeInfoResolver ?? Default.TypeInfoResolver!) };
            // A converter that claims every class claims neither the holder nor the author's type, nested in itself either.
            var own = _ofType ? Type : typeof(Holder);
            for (int i = 0; i < copy.Converters.Count; i++)
                if (copy.Converters[i].CanConvert(typeof(Holder)) || copy.Converters[i].CanConvert(own)) copy.Converters[i] = new Except(copy.Converters[i], own);
            return copy;
        }

        private sealed class Except : JsonConverterFactory
        {
            private readonly JsonConverter _inner;
            private readonly Type _own;
            public Except(JsonConverter inner, Type own) { _inner = inner; _own = own; }
            public override bool CanConvert(Type type) => type != typeof(Holder) && type != _own && _inner.CanConvert(type);
            public override JsonConverter? CreateConverter(Type type, JsonSerializerOptions options) =>
                _inner is JsonConverterFactory factory ? factory.CreateConverter(type, options) : _inner;
        }

        private sealed class HolderResolver : IJsonTypeInfoResolver
        {
            private readonly JsonConversion _conversion;
            private readonly IJsonTypeInfoResolver _next;

            public HolderResolver(JsonConversion conversion, IJsonTypeInfoResolver next) { _conversion = conversion; _next = next; }

            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            {
                var (converter, converted) = _conversion.Make();
#if NET5_0_OR_GREATER
                // The serializer keeps what it finds by reflection in process-wide caches, which would keep a collectible context alive.
                // A type with a converter of its own needs none of it.
                if (type == converted && _conversion._ofType && (Collectible.Is(type) || Collectible.Is(converter.GetType())) && ValueInfo(type, converter, options) is JsonTypeInfo own) return own;
#endif
                // Generated metadata may not have the type; its converter needs none.
                if (type != typeof(Holder)) return _next.GetTypeInfo(type, options) ?? (type == converted ? Default.TypeInfoResolver!.GetTypeInfo(type, options) : null);
                var info = JsonTypeInfo.CreateJsonTypeInfo<Holder>(options);
                info.CreateObject = () => new Holder();
                var p = info.CreateJsonPropertyInfo(converted, "v");
                p.CustomConverter = converter;
                p.Get = h => ((Holder)h).Value;
                p.Set = (h, v) => ((Holder)h).Value = v;
                p.ShouldSerialize = (_, __) => true;
                info.Properties.Add(p);
                return info;
            }
        }

#if NET5_0_OR_GREATER
        private static JsonTypeInfo? ValueInfo(Type type, JsonConverter converter, JsonSerializerOptions options)
        {
            if (converter is JsonConverterFactory factory) converter = factory.CreateConverter(type, options) ?? converter;
            try { return (JsonTypeInfo?)typeof(JsonMetadataServices).GetMethod(nameof(JsonMetadataServices.CreateValueInfo))!.MakeGenericMethod(type).Invoke(null, new object[] { options, converter }); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; } // the serializer's own way
        }
#endif

        private Tuple<JsonConverter, Type> Make()
        {
            if (_made != null) return _made;
            var made = _attribute!.ConverterType != null ? (JsonConverter)Activator.CreateInstance(_attribute.ConverterType)! : _attribute.CreateConverter(Type);
            if (made == null) throw new InvalidOperationException($"{Name} is not created");
            var under = Nullable.GetUnderlyingType(Type);
            var type = under == null || made.CanConvert(Type) ? Type : under;
            if (!made.CanConvert(type)) throw new InvalidOperationException($"{Name} does not convert {TypeModel.FriendlyName(Type)}");
            return _made = Tuple.Create(made, type);
        }
    }

    /// <summary>RQL values as the JSON they stand for.</summary>
    internal static class JsonForm
    {
        /// <summary>False with a reason for values that are no JSON (live objects).</summary>
        /// <param name="probe">Whether the value is only checked: converters are not run.</param>
        public static bool TryOf(TypeModel model, object? value, bool probe, out JsonNode? json, out string why)
        {
            why = "";
            json = null;
            try { json = Of(model, value, probe, 0); return true; }
            catch (RqlException ex) { why = ex.Message; return false; }
            catch (Exception ex) when (V.Host(ex)) { why = "its JSON cannot be read: " + ex.Message; return false; } // a disposed document
        }

        private static JsonNode? Of(TypeModel model, object? v, bool probe, int depth)
        {
            if (depth > Compiler.MaxCompareDepth) throw Refused($"values nested deeper than {Compiler.MaxCompareDepth} levels");
            v = model.Live(v);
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
                case JsonDocument document: return JsonNode.Parse(document.RootElement.GetRawText());
                case JsonNode n: return JsonNode.Parse(n.ToJsonString(), documentOptions: new JsonDocumentOptions { MaxDepth = 512 }); // not a copy level by level: it may be of any depth
                case ObjectValue o:
                {
                    var obj = new JsonObject();
                    foreach (var kv in o) obj[kv.Key] = Of(model, kv.Value, probe, depth + 1);
                    return obj;
                }
            }
            var info = model.Info(v.GetType());
            if (info.WriteConversion != null && !(v is Enum && EnumNames.IsFromFields(v.GetType()))) return probe ? null : JsonNode.Parse(info.WriteConversion.Write(model, v).GetRawText());
            if (v is Enum named) return JsonValue.Create(EnumNames.Text(named));
            if (PlanCodec.DigitsOf(v) is string digits) return JsonNode.Parse(digits);
            if (Encoder.NumberNode(v) is JsonNode number) return number;
            if (V.ScalarText(v) is string text) return JsonValue.Create(text);
            if (Content.TextOf(v, int.MaxValue, out _) is string buffer) return JsonValue.Create(buffer);
            if (info.IsMap)
            {
                var obj = new JsonObject();
                // A key's converter or adapter is not run for a check.
                foreach (MapEntry e in V.EnumerateMap(v, info)!)
                    obj[probe ? obj.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : Encoder.KeyOf(model, e.Key)] = Of(model, e.Value, probe, depth + 1);
                return obj;
            }
            if (info.IsList)
            {
                var list = new JsonArray();
                foreach (var e in RqlKernel.Elements(v))
                {
                    Exec.Running?.ReadTick(); // lists of the host's may hold each other many times
                    list.Add(Of(model, e, probe, depth + 1));
                }
                return list;
            }
            throw Refused($"a {info.ShortName} is no JSON value"); // never by its members, which the host or its author may have hidden
        }

        /// <summary>JSON as the literal it is (spec §4.5).</summary>
        public static object? Literal(JsonElement e) => Literal(e, 0);

        private static object? Literal(JsonElement e, int depth)
        {
            if (depth > RqlParser.MaxValueNesting) throw Refused($"JSON nested deeper than {RqlParser.MaxValueNesting} levels");
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var o = new ObjectValue();
                    foreach (var p in e.EnumerateObject()) o[p.Name] = Literal(p.Value, depth + 1);
                    return o;
                }
                case JsonValueKind.Array: return e.EnumerateArray().Select(part => Literal(part, depth + 1)).ToList();
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number: return e.TryGetDouble(out var d) && !double.IsInfinity(d) ? PlanCodec.NumberLiteral(e.GetRawText(), d) : e.GetRawText();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }

        private static RqlException Refused(string why) => new RqlException("coercion-failed", why);
    }
}
