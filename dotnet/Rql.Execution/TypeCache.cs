using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
#if NET5_0_OR_GREATER
using System.Reflection;
using System.Runtime.Loader;
#endif

namespace Rql.Execution
{
    internal interface ITypeCache
    {
        /// <summary>Keeps no type alive that <paramref name="gone"/> says is unloaded.</summary>
        void Remove(Func<Type, bool> gone);
    }

    /// <summary>
    /// What RQL knows per type, for as long as it knows anything, without keeping a collectible AssemblyLoadContext alive (ADR-0020).
    /// It is kept in a dictionary, from which the types of another collectible context are taken when that one unloads. Not in a
    /// <see cref="ConditionalWeakTable{TKey,TValue}"/>: a value of it is alive as long as its <i>key</i> is, whether or not the table is.
    /// For <c>int</c> that is forever, so RQL itself in a collectible context would never unload (the value keeps RQL's context, that the
    /// table, and only the table's finalizer frees the entry); for a plugin's type it keeps every engine that met it.
    /// </summary>
    internal sealed class TypeCache<T> : ITypeCache where T : class
    {
        private readonly ConcurrentDictionary<Type, T> _known = new ConcurrentDictionary<Type, T>();

        /// <summary>Types of contexts that are unloading already, or that say nothing when they do: entries go with them.</summary>
        private readonly ConditionalWeakTable<Type, T> _leaving = new ConditionalWeakTable<Type, T>();

        private readonly WeakReference<ITypeCache> _self;

        public TypeCache() { _self = new WeakReference<ITypeCache>(this); }

        public bool TryGetValue(Type t, out T value) => _known.TryGetValue(t, out value!) || (Collectible.Is(t) && _leaving.TryGetValue(t, out value!));

        public T GetOrAdd(Type t, Func<Type, T> make)
        {
            if (TryGetValue(t, out var known)) return known;
            Add(t, make(t), replace: false, out var kept);
            return kept;
        }

        public void Set(Type t, T value) => Add(t, value, replace: true, out _);

        /// <summary>False: it had one already.</summary>
        public bool TryAdd(Type t, T value) => Add(t, value, replace: false, out _);

        private bool Add(Type t, T value, bool replace, out T kept)
        {
            kept = value;
            if (!Collectible.IsForeign(t) || Collectible.Watch(t, _self))
            {
                bool added = true;
                if (replace) _known[t] = value;
                else if (!_known.TryAdd(t, value)) (added, kept) = (false, _known.GetOrAdd(t, value));
                // It may have begun to unload meanwhile.
                if (Collectible.IsForeign(t) && !Collectible.Watch(t, _self)) Leave(t);
                return added;
            }
            lock (_leaving)
            {
                if (!replace && _leaving.TryGetValue(t, out var known))
                {
                    kept = known;
                    return false;
                }
                _leaving.Remove(t);
                _leaving.Add(t, value);
                return true;
            }
        }

        // From the dictionary to the table: what is known of a type stays known as long as something still uses it.
        private void Leave(Type t)
        {
            lock (_leaving)
            {
                if (!_known.TryRemove(t, out var value)) return;
                _leaving.Remove(t);
                _leaving.Add(t, value);
            }
        }

        public void Remove(Func<Type, bool> gone)
        {
            foreach (var t in _known.Keys)
                if (gone(t)) Leave(t);
        }

        public void Clear()
        {
            _known.Clear();
            lock (_leaving) _leaving.Clear();
        }

        public List<Type> Keys => _known.Keys.Concat(((IEnumerable<KeyValuePair<Type, T>>)_leaving).Select(e => e.Key)).ToList();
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
        public static bool IsForeign(Type t) => t.IsCollectible && (!Mine.IsCollectible || Others(t).Any());

        /// <summary>
        /// Has the cache drop the type when it is unloaded; false: that has begun, or nothing will tell (an assembly that is
        /// collectible itself, without a context).
        /// </summary>
        public static bool Watch(Type t, WeakReference<ITypeCache> cache)
        {
            foreach (var assembly in Others(t))
            {
                var context = AssemblyLoadContext.GetLoadContext(assembly);
                if (context == null || !context.IsCollectible || assembly.IsDynamic || !Watchers.GetValue(context, Started).Add(cache)) return false;
            }
            return true;
        }

        // By context, which only the runtime and its owner hold: RQL's own data refers to its types, never to it.
        private static readonly ConditionalWeakTable<AssemblyLoadContext, Watcher> Watchers = new ConditionalWeakTable<AssemblyLoadContext, Watcher>();

        private static Watcher Started(AssemblyLoadContext context)
        {
            var watcher = new Watcher(context);
            // One that was unloading before this says so no more; nor one that was met while it said so. Contexts are few, new ones rare.
            var loaded = new HashSet<AssemblyLoadContext>(AssemblyLoadContext.All);
            if (!loaded.Contains(context)) watcher.Unload(context);
            foreach (var known in Watchers)
                if (!loaded.Contains(known.Key)) known.Value.Unload(known.Key);
            return watcher;
        }

        private sealed class Watcher
        {
            private readonly HashSet<WeakReference<ITypeCache>> _caches = new HashSet<WeakReference<ITypeCache>>();
            private bool _unloading;

            public Watcher(AssemblyLoadContext context) => context.Unloading += Unload;

            public bool Add(WeakReference<ITypeCache> cache)
            {
                lock (_caches)
                {
                    if (_unloading) return false;
                    if (_caches.Add(cache) && _caches.Count % 64 == 0) _caches.RemoveWhere(c => !c.TryGetTarget(out _));
                    return true;
                }
            }

            public void Unload(AssemblyLoadContext context)
            {
                List<WeakReference<ITypeCache>> caches;
                lock (_caches)
                {
                    if (_unloading) return;
                    _unloading = true;
                    caches = _caches.ToList();
                    _caches.Clear();
                }
                foreach (var c in caches)
                    if (c.TryGetTarget(out var cache)) cache.Remove(t => t.IsCollectible && Others(t).Any(a => AssemblyLoadContext.GetLoadContext(a) == context));
            }
        }

        // The assemblies a constructed type is unloaded with, other than those of RQL's own context.
        private static IEnumerable<Assembly> Others(Type t)
        {
            if (!t.IsCollectible) return Array.Empty<Assembly>();
            if (t.HasElementType) return Others(t.GetElementType()!);
            var arguments = t.IsConstructedGenericType ? t.GetGenericArguments().SelectMany(Others) : Array.Empty<Assembly>();
            bool other = t.Assembly.IsCollectible && !(Mine.IsCollectible && AssemblyLoadContext.GetLoadContext(t.Assembly) == AssemblyLoadContext.GetLoadContext(Mine));
            return other ? arguments.Prepend(t.Assembly) : arguments;
        }
#else
        public static bool Is(Type t) => false;

        public static bool IsForeign(Type t) => false;

        public static bool Watch(Type t, WeakReference<ITypeCache> cache) => false;
#endif
    }
}
