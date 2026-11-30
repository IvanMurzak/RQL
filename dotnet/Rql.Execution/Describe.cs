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
                _ => "object",
            };
            if (info.Description != null) o["description"] = info.Description;
            if (info.LiteralSchema != null) o["literal"] = info.LiteralSchema.DeepClone();
            if (info.Kind == TypeKind.Enum)
            {
                o["values"] = new JsonArray(Enum.GetNames(t).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
                o["members"] = new JsonArray();
                return o;
            }
            var members = new JsonArray();
            foreach (var m in info.Members)
            {
                var mo = new JsonObject { ["name"] = m.Name, ["type"] = model.FriendlyNameOf(m.Type) };
                if (showWritable && m.CanWrite) mo["writable"] = true;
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
                if (!seen.Add(t)) continue;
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
                    foreach (var p in info.Construction.Candidates.SelectMany(c => c.Parameters).Where(p => p.Nameable)) queue.Enqueue(p.Type);
                if (info.Kind == TypeKind.Object)
                {
                    foreach (var sub in TypeModel.LoadableTypes(t.Assembly))
                    {
                        if (sub != t && t.IsAssignableFrom(sub) && sub.IsPublic && !sub.IsGenericTypeDefinition) queue.Enqueue(sub);
                    }
                }
            }
            return result;
        }
    }
}
