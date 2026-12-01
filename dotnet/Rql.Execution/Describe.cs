using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Rql.Execution
{
    /// <summary>Type descriptors for `describe` and the host schema (capability-manifest.schema.json#typeDescriptor).</summary>
    internal static class Describe
    {
        public static QueryResult Run(Exec x, IEnumerable<object?> values)
        {
            var types = new List<Type>();
            foreach (var v in values)
            {
                if (v == null || V.IsAbsent(v)) continue;
                var t = v is RowValue ? typeof(RowValue) : v.GetType();
                if (!types.Contains(t)) types.Add(t);
                if (types.Count >= 8) break;
            }
            var arr = new JsonArray();
            foreach (var t in types) arr.Add(TypeDescriptor(x.Engine, t));
            return new QueryResult { Ok = true, Kind = ResultKind.Schema, Types = arr };
        }

        public static JsonObject TypeDescriptor(RqlEngine engine, Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            var model = engine.Types;
            bool showWritable = engine.Mutations.Enabled;
            var info = model.Info(t);
            var o = new JsonObject { ["name"] = info.ShortName };
            var baseType = t.BaseType;
            if (baseType != null && baseType != typeof(object) && baseType != typeof(ValueType) && baseType != typeof(Enum))
                o["base"] = model.NameOf(baseType);
            o["kind"] = info.Kind switch
            {
                TypeKind.Enum => "enum",
                TypeKind.Struct => "struct",
                TypeKind.Scalar => "scalar",
                _ => "object",
            };
            if (info.Description != null) o["description"] = info.Description;
            if (info.LiteralSchema != null) o["literal"] = info.LiteralSchema.DeepClone();
            else if (info.Kind == TypeKind.Scalar && ScalarLiteral(t) is JsonObject literal) o["literal"] = literal;
            // What a converter accepts is its own business: never the members.
            else if (info.ReadConversion != null && info.EnumTexts == null) o["literal"] = new JsonObject { ["description"] = ConverterLiteral + info.ReadConversion.Name + " reads" };
            else if (info.IsContent) o["literal"] = Content.Literal(t);
            if (info.Kind == TypeKind.Enum)
            {
                o["values"] = new JsonArray((info.EnumTexts ?? EnumNames.Names(t)).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
                o["members"] = new JsonArray();
                return o;
            }
            var members = new JsonArray();
            foreach (var m in info.Members)
            {
                var mo = new JsonObject { ["name"] = m.Name, ["type"] = model.FriendlyNameOf(m.Type) };
                if (showWritable && m.CanWrite) mo["writable"] = true;
                else if (showWritable && m.InitOnly && m.InLiterals) mo["initOnly"] = true;
                if (!m.CanRead) mo["writeOnly"] = true;
                if (m.ExplicitOnly) mo["explicitOnly"] = true;
                if (m.Description != null) mo["description"] = m.Description;
                members.Add(mo);
            }
            o["members"] = members;
            // How an object literal builds a type that has no settable form: its constructors (spec §4.5).
            if (showWritable && engine.BuiltByConstructor(info, out _))
                o["constructors"] = new JsonArray(info.Construction.Candidates.Select(c => (JsonNode)JsonValue.Create(c.Signature(model))!).ToArray());
            if (info.Callable.Count > 0)
                o["methods"] = new JsonArray(info.Callable.Select(mi =>
                    (JsonNode)JsonValue.Create(mi.Description == null ? mi.Signature : mi.Signature + " — " + mi.Description)!).ToArray());
            return o;
        }

        /// <summary>The start of what `literal` says of a type that a converter reads, which the text form shows too.</summary>
        internal const string ConverterLiteral = "JSON that its converter ";

        /// <summary>The JSON Schema of the literals a scalar type takes (spec §8); null for one that takes none (native integers).</summary>
        private static JsonObject? ScalarLiteral(Type t)
        {
            if (V.TextExample(t) is string example) return new JsonObject { ["type"] = "string", ["examples"] = new JsonArray(JsonValue.Create(example)) };
            if (t == typeof(string)) return new JsonObject { ["type"] = "string" };
            if (t == typeof(char)) return new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 1 };
            if (t == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
            if (!V.IsNumericType(t) && !V.IsWideNumber(t)) return null;
            var code = Type.GetTypeCode(t);
            bool fraction = code == TypeCode.Single || code == TypeCode.Double || code == TypeCode.Decimal || V.IsHalf(t);
            return new JsonObject { ["type"] = fraction ? "number" : "integer" };
        }

        /// <summary>
        /// A generic type nested deeper than this is not followed: <c>class N&lt;T&gt; { N&lt;(T, T)&gt; Next; }</c> reaches ever larger
        /// types, whose names double per step.
        /// </summary>
        private const int MaxGenericDepth = 6;

        /// <summary>A type whose name has more parts than anyone writes: one nested in itself (N&lt;T&gt; whose Next is an N&lt;(T, T)&gt;) has twice as many per level.</summary>
        internal static bool TooLong(Type t)
        {
            int left = 64;
            return t.IsGenericType && !Count(t, ref left);

            static bool Count(Type t, ref int left)
            {
                if (--left < 0) return false;
                if (t.HasElementType) return Count(t.GetElementType()!, ref left);
                if (!t.IsGenericType) return true;
                foreach (var a in t.GetGenericArguments()) if (!Count(a, ref left)) return false;
                return true;
            }
        }

        private static bool TooDeep(Type t, int depth = 0)
        {
            if (depth > MaxGenericDepth) return true;
            if (t.HasElementType) return TooDeep(t.GetElementType()!, depth);
            if (!t.IsGenericType) return false;
            foreach (var a in t.GetGenericArguments()) if (TooDeep(a, depth + 1)) return true;
            return false;
        }

        /// <summary>
        /// All types statically reachable from the given roots through member types, element types and
        /// concrete subclasses defined in the same assembly (polymorphic collections); and the parameters of the constructors
        /// literals bind, for the types <paramref name="byConstructor"/> says are built by one (null: none).
        /// </summary>
        public static List<Type> Reachable(TypeModel model, IEnumerable<Type> roots, int max = 200, Func<TypeInfo, bool>? byConstructor = null)
        {
            var result = new List<Type>();
            var seen = new HashSet<Type>();
            var queue = new Queue<Type>(roots);
            while (queue.Count > 0 && result.Count < max)
            {
                var t = queue.Dequeue();
                t = Nullable.GetUnderlyingType(t) ?? t;
                if (!seen.Add(t) || TooDeep(t)) continue;
                var info = model.Info(t);
                if (info.Kind == TypeKind.List || info.Kind == TypeKind.Map)
                {
                    if (info.KeyType != null) queue.Enqueue(info.KeyType);
                    if (info.ElementType != null) queue.Enqueue(info.ElementType);
                    continue;
                }
                if (info.Kind == TypeKind.Scalar || t == typeof(object)) continue;
                result.Add(t);
                foreach (var m in info.Members) queue.Enqueue(m.Type);
                if (byConstructor != null && byConstructor(info))
                    foreach (var p in info.Construction.Candidates.SelectMany(c => c.Parameters).Where(p => p.Nameable && !model.IsExcludedType(p.Type))) queue.Enqueue(p.Type);
                if (info.Kind == TypeKind.Object)
                {
                    foreach (var sub in TypeModel.LoadableTypes(t.Assembly))
                    {
                        if (sub != t && t.IsAssignableFrom(sub) && sub.IsPublic && !model.IsExcludedType(sub) && !sub.IsGenericTypeDefinition) queue.Enqueue(sub);
                    }
                }
            }
            return result;
        }
    }
}
