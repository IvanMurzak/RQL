using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
#if NET5_0_OR_GREATER
using System.Reflection;
using System.Runtime.Loader;
#endif
using System.Runtime.CompilerServices;

namespace Rql.Execution
{
    /// <summary>
    /// What RQL knows per type, for as long as it knows anything, without keeping a collectible AssemblyLoadContext alive (ADR-0020).
    /// Two ways to keep it are needed, because each is a leak where the other is right:
    /// <list type="bullet">
    /// <item>A type that lives at least as long as RQL (not collectible, or of RQL's own context) is kept in a dictionary. In a
    /// <see cref="ConditionalWeakTable{TKey,TValue}"/> the value would be alive as long as the <i>key</i> is, whether or not the table is:
    /// for <c>int</c>, forever. RQL in a collectible context would then never unload: the value keeps RQL's context, which keeps the
    /// table, whose finalizer frees the entry.</item>
    /// <item>A collectible type of another context (a plugin, a snippet, RQL itself living outside) is kept in such a table: a
    /// dictionary would keep the type, and its context, as long as RQL is there.</item>
    /// </list>
    /// </summary>
    internal sealed class TypeCache<T> where T : class
    {
        private readonly ConcurrentDictionary<Type, T> _own = new ConcurrentDictionary<Type, T>();
        private readonly ConditionalWeakTable<Type, T> _foreign = new ConditionalWeakTable<Type, T>();

        public bool TryGetValue(Type t, out T value) => _own.TryGetValue(t, out value!) || (Collectible.Is(t) && _foreign.TryGetValue(t, out value!));

        public T GetOrAdd(Type t, Func<Type, T> make)
        {
            if (TryGetValue(t, out var known)) return known;
            if (!Collectible.IsForeign(t)) return _own.GetOrAdd(t, make);
            var made = make(t);
            return _foreign.GetValue(t, _ => made);
        }

        public void Set(Type t, T value)
        {
            if (!Collectible.IsForeign(t)) { _own[t] = value; return; }
            lock (_foreign)
            {
                _foreign.Remove(t);
                _foreign.Add(t, value);
            }
        }

        public bool TryAdd(Type t, T value)
        {
            if (!Collectible.IsForeign(t)) return _own.TryAdd(t, value);
            lock (_foreign)
            {
                if (_foreign.TryGetValue(t, out _)) return false;
                _foreign.Add(t, value);
                return true;
            }
        }

        public void Clear()
        {
            _own.Clear();
            lock (_foreign) _foreign.Clear();
        }

        public List<Type> Keys => _own.Keys.Concat(((IEnumerable<KeyValuePair<Type, T>>)_foreign).Select(e => e.Key)).ToList();
    }

    /// <summary>A type held without keeping a collectible context of others alive.</summary>
    internal readonly struct TypeRef
    {
        private readonly object _type;
        public TypeRef(Type t) { _type = Collectible.IsForeign(t) ? (object)new WeakReference<Type>(t) : t; }

        /// <summary>Null: it was unloaded.</summary>
        public Type? Type => _type as Type ?? (((WeakReference<Type>)_type).TryGetTarget(out var t) ? t : null);
    }

    /// <summary>Runtimes of the netstandard build (Unity's Mono and IL2CPP) have no collectible contexts: there every type lives as long as RQL.</summary>
    internal static class Collectible
    {
#if NET5_0_OR_GREATER
        private static readonly Assembly Mine = typeof(Collectible).Assembly;

        public static bool Is(Type t) => t.IsCollectible;

        /// <summary>A type that may be unloaded while RQL stays.</summary>
        public static bool IsForeign(Type t) => t.IsCollectible && (!Mine.IsCollectible || IsOfAnother(t, AssemblyLoadContext.GetLoadContext(Mine)));

        // A constructed type is unloaded with any of its parts.
        private static bool IsOfAnother(Type t, AssemblyLoadContext? mine)
        {
            if (!t.IsCollectible) return false;
            if (t.HasElementType) return IsOfAnother(t.GetElementType()!, mine);
            if (t.Assembly.IsCollectible && AssemblyLoadContext.GetLoadContext(t.Assembly) != mine) return true;
            return t.IsConstructedGenericType && t.GetGenericArguments().Any(a => IsOfAnother(a, mine));
        }
#else
        public static bool Is(Type t) => false;

        public static bool IsForeign(Type t) => false;
#endif
    }
}
