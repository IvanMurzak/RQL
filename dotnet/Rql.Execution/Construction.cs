using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Rql.Execution
{
    /// <summary>A key an object literal of a type may name (spec §4.5), for schemas and tool descriptions.</summary>
    public sealed class LiteralKey
    {
        internal LiteralKey(string name, Type type, MemberAccessor? member, ParameterInfo? parameter)
        {
            Name = name; Type = type; Member = member; Parameter = parameter;
        }

        /// <summary>The member's name, or the parameter's when no member corresponds to it.</summary>
        public string Name { get; }
        /// <summary>The type the key's value is coerced to.</summary>
        public Type Type { get; }
        /// <summary>The member the key sets, directly or through a constructor; null for a parameter without one.</summary>
        public MemberAccessor? Member { get; }
        /// <summary>The constructor parameter the key is passed to; null for a member that is assigned.</summary>
        public ParameterInfo? Parameter { get; }
    }

    /// <summary>One parameter of a constructor that object literals may bind (spec §4.5 "Constructors").</summary>
    internal sealed class ConstructorParameter
    {
        internal ConstructorParameter(ParameterInfo info, TypeModel model, TypeInfo owner)
        {
            Info = info;
            Name = info.Name ?? "";
            Type = info.ParameterType.IsByRef ? info.ParameterType.GetElementType()! : info.ParameterType;
            Member = owner.Find(Name);
            // A member the host made read-only or hid stays unwritable, and one it defined (an adapter's virtual member) is set by
            // its own setter and validator; a name that does not say which member it stands for cannot be checked. Delegates and
            // excluded types are never values.
            Nameable = Name.Length > 0 && !typeof(Delegate).IsAssignableFrom(Type) && !model.IsExcludedType(Type)
                && (Member != null ? Member.Member != null && !Member.WriteDenied : !owner.ByNameCI.ContainsKey(Name) && !IsHidden(owner.Type, Name));
            Default = DefaultOf(info, Type);
        }

        public ParameterInfo Info { get; }
        public string Name { get; }
        public Type Type { get; }
        /// <summary>The member of the same name (exact, else the single case-insensitive one).</summary>
        public MemberAccessor? Member { get; }
        /// <summary>Whether a literal key may name it; the others always take their default.</summary>
        public bool Nameable { get; internal set; }
        /// <summary>The C# default; null (for a value type its zero value) without one.</summary>
        public object? Default { get; }
        public bool HasDefault => Info.HasDefaultValue;
        public string Label => Member?.Name ?? Name;

        private MemberAccessor? _policyMember;

        /// <summary>What the host's write policy is asked about: the member, or for a parameter without one a stand-in with its name and type.</summary>
        public MemberAccessor PolicyMember => Member ?? (_policyMember ??= MemberAccessor.Virtual(Name, Type, Info.Member.DeclaringType!,
            _ => null, (_, __) => { }, null, null, false, 0));

        /// <summary>A public member of this name (any case) that is not in the member table.</summary>
        private static bool IsHidden(Type t, string name) =>
            t.GetMember(name, MemberTypes.Field | MemberTypes.Property, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase).Length > 0;

        private static object? DefaultOf(ParameterInfo info, Type type)
        {
            object? value;
            // Some runtimes throw for defaults they cannot represent (a struct's `= default`): that default is the zero value.
            try { value = info.HasDefaultValue ? info.DefaultValue : null; }
            catch (FormatException) { return null; }
            if (value == null || value is DBNull || value == Type.Missing) return null;
            var under = Nullable.GetUnderlyingType(type) ?? type;
            return under.IsEnum && !under.IsInstanceOfType(value) ? Enum.ToObject(under, value) : value;
        }
    }

    /// <summary>A public constructor object literals may bind by parameter name.</summary>
    internal sealed class ConstructorCandidate
    {
        internal ConstructorCandidate(ConstructorInfo info, ConstructorParameter[] parameters)
        {
            Info = info;
            Parameters = parameters;
            foreach (var same in parameters.Where(p => p.Member != null).GroupBy(p => p.Member))
                foreach (var p in same.Where(p => same.Count() > 1 && p.Name != same.Key!.Name)) p.Nameable = false;
        }

        public ConstructorInfo Info { get; }
        public ConstructorParameter[] Parameters { get; }

        /// <summary>The parameter a literal key names: the one of the member the key names, else the one of that name.</summary>
        public int Find(string key, MemberAccessor? member)
        {
            if (member != null) return Array.FindIndex(Parameters, p => p.Nameable && ReferenceEquals(p.Member, member));
            int found = Array.FindIndex(Parameters, p => p.Nameable && p.Name == key);
            if (found >= 0) return found;
            for (int i = 0; i < Parameters.Length; i++)
            {
                if (!Parameters[i].Nameable || !string.Equals(Parameters[i].Name, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        /// <summary>C#-like text: <c>Marker(Vector3 position, Color tint = …)</c>; parameters a literal cannot name are left out.</summary>
        public string Signature(TypeModel model) => model.NameOf(Info.DeclaringType!) + "("
            + string.Join(", ", Parameters.Where(p => p.Nameable).Select(p => model.FriendlyNameOf(p.Type) + " " + p.Name + (p.HasDefault ? " = " + DefaultText(p.Default) : ""))) + ")";

        private static string DefaultText(object? value) => value switch
        {
            null => "default",
            string s => "\"" + s + "\"",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "default",
        };

        public object Invoke(object?[] args)
        {
            try { return Info.Invoke(args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }
    }

    /// <summary>How values of one type are constructed for object literals (spec §4.5), computed once per type and model.</summary>
    internal sealed class Construction
    {
        internal Construction(TypeModel model, TypeInfo info)
        {
            var t = info.Type;
            Parameterless = t.IsValueType || t.GetConstructor(Type.EmptyTypes) != null;
            if (!Allowed(t) || model.IsExcludedType(t)) return;
            var found = new List<ConstructorCandidate>();
            foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).OrderBy(c => c.MetadataToken))
            {
                try
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 0 || ps.Any(Unbindable)) continue;
                    // The copy constructor; a parameter that is a member's value (a linked node's `next`) is not one.
                    if (ps.Length == 1 && ps[0].ParameterType == t && info.Find(ps[0].Name ?? "") == null) continue;
                    found.Add(new ConstructorCandidate(c, ps.Select(p => new ConstructorParameter(p, model, info)).ToArray()));
                }
                // A signature that does not load (a missing assembly) must not stop a type built without this constructor.
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            }
            // A type that tells System.Text.Json / Newtonsoft which constructor to use means the same one here. By name: no dependency.
            var marked = found.Where(c => c.Info.GetCustomAttributes(false).Any(a => a.GetType().Name == "JsonConstructorAttribute")).ToList();
            Candidates = (marked.Count == 1 ? marked : found).ToArray();
            TakesReadOnly = Candidates.Any(c => c.Parameters.Any(p => p.Nameable && p.Member != null && !p.Member.CanWrite));
        }

        /// <summary>Built without a constructor argument (value types, a public parameterless constructor).</summary>
        public bool Parameterless { get; }
        /// <summary>The constructors a literal may bind, in declaration order; empty: the type is never built by one.</summary>
        public ConstructorCandidate[] Candidates { get; } = Array.Empty<ConstructorCandidate>();
        /// <summary>Some candidate sets a member that cannot be assigned.</summary>
        public bool TakesReadOnly { get; }

        /// <summary>Whether a literal builds (some values of) the type through a constructor with parameters.</summary>
        public bool ByConstructor => Candidates.Length > 0 && (!Parameterless || TakesReadOnly);

        private static bool Unbindable(ParameterInfo p)
        {
            var type = p.ParameterType;
            if (type.IsByRef)
            {
                if (!p.IsIn || p.IsOut) return true; // ref / out; `in` is passed like a value
                type = type.GetElementType()!;
            }
            return type.IsPointer || type.IsByRefLike;
        }

        /// <summary>
        /// Constructors with arguments may acquire resources while a mutation is only planned (<c>new FileStream(path, mode)</c>),
        /// so disposable types and the base class library's classes are never built by one, "$type" included.
        /// </summary>
        private static bool Allowed(Type t)
        {
            if (t.IsAbstract || t.IsInterface || t.IsByRefLike || t.ContainsGenericParameters || typeof(IDisposable).IsAssignableFrom(t)) return false;
            if (t.IsValueType || (t.IsGenericType && t.FullName!.StartsWith("System.Tuple`", StringComparison.Ordinal))) return true;
            var asm = t.Assembly;
            if (asm == typeof(object).Assembly) return false;
            var name = asm.GetName().Name ?? "";
            return name != "System" && name != "mscorlib" && name != "netstandard"
                && !name.StartsWith("System.", StringComparison.Ordinal) && !name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal);
        }
    }
}
