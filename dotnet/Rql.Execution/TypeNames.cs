using System;
using System.Collections.Generic;
using System.Linq;

namespace Rql.Execution
{
    /// <summary>Types by the names schemas show: <c>Pair&lt;int, Vector3&gt;</c>, <c>List&lt;Item&gt;[]</c>, <c>float?</c>, short or full (spec §4.5 "$type").</summary>
    internal static class TypeNames
    {
        private const int MaxDepth = 8;

        /// <summary>The types a name stands for; several: it is ambiguous.</summary>
        public static List<Type> Find(TypeModel model, string name) => Find(model, name.Trim(), 0);

        private static List<Type> Find(TypeModel model, string name, int depth)
        {
            var none = new List<Type>();
            if (name.Length == 0 || depth > MaxDepth) return none;
            if (name.EndsWith("[]", StringComparison.Ordinal)) return Make(Find(model, Rest(name, 2), depth + 1), t => t.MakeArrayType());
            if (name[name.Length - 1] == '?') return Make(Find(model, Rest(name, 1), depth + 1), t => t.IsValueType ? typeof(Nullable<>).MakeGenericType(t) : t);
            int open = name.IndexOf('<');
            if (open < 0) return TypeModel.AliasOf(name) is Type alias ? new List<Type> { alias } : Loaded(model, name, 0);
            if (open == 0 || name[name.Length - 1] != '>') return none;
            var parts = Split(name.Substring(open + 1, name.Length - open - 2));
            if (parts == null) return none;
            var definitions = Loaded(model, name.Substring(0, open).TrimEnd(), parts.Count);
            if (definitions.Count == 0) return none;
            var arguments = new List<Type[]> { new Type[parts.Count] };
            for (int i = 0; i < parts.Count; i++)
            {
                var found = Find(model, parts[i], depth + 1);
                // Several readings of one argument stay several, up to the two that make the name ambiguous.
                arguments = arguments.SelectMany(a => found.Take(2).Select(t => { var next = (Type[])a.Clone(); next[i] = t; return next; })).Take(2).ToList();
            }
            return definitions.SelectMany(d => arguments.SelectMany(a => Make(new List<Type> { d }, t => t.MakeGenericType(a)))).Distinct().ToList();
        }

        private static string Rest(string name, int suffix) => name.Substring(0, name.Length - suffix).TrimEnd();

        private static List<Type> Make(List<Type> types, Func<Type, Type> make)
        {
            var made = new List<Type>();
            foreach (var t in types)
            {
                try { made.Add(make(t)); }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is TypeLoadException || ex is InvalidOperationException) { } // a constraint
            }
            return made;
        }

        private static List<string>? Split(string list)
        {
            var parts = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i <= list.Length; i++)
            {
                if (i < list.Length && list[i] == '<') depth++;
                else if (i < list.Length && list[i] == '>' && --depth < 0) return null;
                else if (i == list.Length || (list[i] == ',' && depth == 0))
                {
                    parts.Add(list.Substring(start, i - start).Trim());
                    start = i + 1;
                }
            }
            return depth == 0 ? parts : null;
        }

        private static List<Type> Loaded(TypeModel model, string name, int arity)
        {
            var found = new HashSet<Type>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (Exec.Running is Exec { ReadTimeUp: true } x) throw x.TimedOut();
                foreach (var t in TypeModel.LoadableTypes(assembly))
                {
                    if (!t.IsVisible || (arity == 0 ? t.ContainsGenericParameters : !t.IsGenericTypeDefinition || t.GetGenericArguments().Length != arity)) continue;
                    if (TypeModel.ShortName(t) == name || FullName(t) == name || (model.TypeDisplayName != null && model.NameOf(t) == name)) found.Add(t);
                }
            }
            return found.ToList();
        }

        private static string? FullName(Type t)
        {
            var full = t.FullName;
            if (full == null) return null;
            int tick = full.IndexOf('`');
            // A type nested in a generic one has no name of this form: its own would be its outer's.
            return tick < 0 ? full : full.IndexOf('+', tick) < 0 ? full.Substring(0, tick) : null;
        }
    }
}
