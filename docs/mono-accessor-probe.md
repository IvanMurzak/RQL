# Probe: which getter crashes Mono

For a Unity worker. Unity 6000.6 crashed inside `TypeModel.Compile` while internal UnityEngine types were enumerated. Since
ADR-0016 describing types compiles nothing, so first check that the crash is gone, then find the member that caused it.

A native crash leaves no managed exception, so each step writes its name before it runs; the last line of the file is the
culprit. Put the file in an `Editor` folder and run each menu item in a fresh editor (`-batchmode -executeMethod
RqlAccessorProbe.Describe -quit` works too).

```csharp
using System; using System.IO; using System.Linq; using System.Linq.Expressions; using System.Reflection; using UnityEditor;

public static class RqlAccessorProbe
{
    const BindingFlags Own = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    static void Each(string file, Action<Type, StreamWriter> step)
    {
        using var log = new StreamWriter(Path.Combine(Path.GetTempPath(), file)) { AutoFlush = true };
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name.StartsWith("UnityE")))
        {
            Type[] types; try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            foreach (var t in types) { log.WriteLine(t.AssemblyQualifiedName); try { step(t, log); } catch (Exception e) { log.WriteLine("  managed: " + e.GetType().Name + " " + e.Message); } }
        }
        log.WriteLine("DONE");
    }

    // 1. Must reach DONE: RQL itself over every engine type, internal ones included.
    [MenuItem("Tools/RQL probe/1 describe")] public static void Describe()
    {
        var model = new Rql.Execution.TypeModel(Rql.Execution.AccessorMode.Compiled);
        Each("rql-probe-1.txt", (t, _) => model.Info(t));
    }

    // 2. The old behaviour (compile everything): crashes on the affected editor; the last "  C" line names the member.
    [MenuItem("Tools/RQL probe/2 compile all")] public static void CompileAll() => Each("rql-probe-2.txt", (t, log) => Compile(t, log, _ => true));

    // 3. What RQL still compiles on a first read (visible, closed): must reach DONE. If it crashes, report the last line.
    [MenuItem("Tools/RQL probe/3 compile visible")] public static void CompileVisible() => Each("rql-probe-3.txt", (t, log) =>
        Compile(t, log, m => m.DeclaringType.IsVisible && TypeOf(m).IsVisible && !m.DeclaringType.ContainsGenericParameters && !IsRefLike(m.DeclaringType)
            && !TypeOf(m).IsByRef && !TypeOf(m).IsPointer && !IsRefLike(TypeOf(m)) && !typeof(Delegate).IsAssignableFrom(TypeOf(m))));

    static bool IsRefLike(Type t) => t.IsByRefLike || t.IsGenericType && t.GetGenericTypeDefinition().IsByRefLike;
    static Type TypeOf(MemberInfo m) => m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType;

    static void Compile(Type t, StreamWriter log, Func<MemberInfo, bool> take)
    {
        var members = t.GetFields(Own).Cast<MemberInfo>().Concat(t.GetProperties(Own).Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod != null && p.GetMethod.IsPublic));
        foreach (var m in members.Where(take))
        {
            log.WriteLine("  C " + m.Name + " : " + TypeOf(m));
            try
            {
                var o = Expression.Parameter(typeof(object));
                var d = m.DeclaringType;
                var target = d.IsValueType ? Expression.Unbox(o, d) : (Expression)Expression.Convert(o, d);
                var access = m is PropertyInfo p ? Expression.Property(target, p) : Expression.Field(target, (FieldInfo)m);
                Expression.Lambda<Func<object, object>>(Expression.Convert(access, typeof(object)), o).Compile();
            }
            catch (Exception e) { log.WriteLine("    managed: " + e.GetType().Name); }
        }
    }
}
```

Report: the last line of each file, the Unity version, the API compatibility level, and for the member of probe 2 its
declaration (accessibility, `ref`, `unsafe`, struct / class, generic) from a decompiler. If probe 3 crashes, the host can read
everything by reflection (`new RqlEngine(AccessorMode.Reflection)`, 3–10 % slower, ADR-0005) until RQL excludes the shape.
