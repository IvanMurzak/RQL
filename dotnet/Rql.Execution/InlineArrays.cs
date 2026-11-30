using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Rql.Execution
{
    /// <summary>
    /// <c>[InlineArray(n)]</c> structs: lists of n elements (spec §1.1), though reflection sees a struct with one field. Their elements
    /// are read and written where the runtime can; elsewhere they are shown as their size.
    /// </summary>
    internal static class InlineArrays
    {
        // By name: the attribute is newer than the oldest target framework.
        private const string Attribute = "System.Runtime.CompilerServices.InlineArrayAttribute";

        private static readonly ConcurrentDictionary<Type, int> Lengths = new ConcurrentDictionary<Type, int>();

        /// <summary>The number of elements; 0: no inline array.</summary>
        public static int Length(Type t) => !t.IsValueType || t.IsPrimitive || t.IsEnum || t.ContainsGenericParameters ? 0 : Lengths.GetOrAdd(t, Find);

        private static int Find(Type t)
        {
            try
            {
                if (Construction.IsByRefLike(t)) return 0; // no value of it can be boxed
                foreach (var a in t.GetCustomAttributesData())
                    if (a.AttributeType.FullName == Attribute && a.ConstructorArguments[0].Value is int n) return n;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // attributes that do not load: as a struct
            return 0;
        }

        /// <summary>The type of the elements: that of the only field.</summary>
        public static Type Element(Type t) => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single().FieldType;

        private static readonly ConcurrentDictionary<Type, bool> Readables = new ConcurrentDictionary<Type, bool>();

        /// <summary>Whether this runtime can read the elements.</summary>
        public static bool IsReadable(Type t) => Readables.GetOrAdd(t, type =>
        {
#if NET8_0_OR_GREATER
            try { Read(Make(type)); return true; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // generic code that was not compiled ahead of time
#endif
            return false;
        });

        public static object Make(Type t) => Activator.CreateInstance(t)!;

#if NET8_0_OR_GREATER
        public static object?[] Read(object value) => (object?[])Call(nameof(ReadElements), value.GetType(), value, null)!;

        /// <summary>Puts the elements, as many as it has, into a boxed value.</summary>
        public static void Write(object value, object?[] elements) => Call(nameof(WriteElements), value.GetType(), value, elements);

        private static object? Call(string method, Type t, object value, object?[]? elements)
        {
            try
            {
                return typeof(InlineArrays).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(t, Element(t))
                    .Invoke(null, new object?[] { value, elements ?? new object?[Length(t)] });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }

        private static object?[] ReadElements<TArray, T>(object value, object?[] into) where TArray : struct
        {
            ref T first = ref Unsafe.As<TArray, T>(ref Unsafe.Unbox<TArray>(value));
            for (int i = 0; i < into.Length; i++) into[i] = Unsafe.Add(ref first, i);
            return into;
        }

        private static void WriteElements<TArray, T>(object value, object?[] from) where TArray : struct
        {
            ref T first = ref Unsafe.As<TArray, T>(ref Unsafe.Unbox<TArray>(value));
            for (int i = 0; i < from.Length; i++) Unsafe.Add(ref first, i) = (T)from[i]!;
        }
#else
        // Never a list there (IsReadable).
        public static object?[] Read(object value) => throw new NotSupportedException();

        public static void Write(object value, object?[] elements) => throw new NotSupportedException();
#endif
    }
}
