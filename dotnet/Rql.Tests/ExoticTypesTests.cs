using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>
    /// Values of unusual types as results and as arguments: nothing hangs, crashes, runs a getter nobody asked for or silently
    /// shows or writes a wrong value. One table per direction; both accessor modes.
    /// </summary>
    public class ExoticTypesTests
    {
        public class Box { public object? V { get; set; } }
        public class Of<T> { public T V { get; set; } = default!; public List<T>? L { get; set; } }
        public record Rec(int A, string? B = "b");
        public record struct RecStruct(int X, int Y);
        public readonly record struct Frozen(int X);
        public class Self { public Self? Me { get; set; } public int N { get; set; } = 1; }
        public class Throwing { public int Get => throw new InvalidOperationException("get"); public int Set { get => 1; set => throw new InvalidOperationException("set"); } }
        public class ThrowingCtor { public ThrowingCtor() { throw new InvalidOperationException("ctor"); } }
        public class ThrowingArgs { public ThrowingArgs(int a) { throw new InvalidOperationException("args"); } }
        public class ReadOnly { public int A { get; } = 1; public readonly int B = 2; public int C { get; private set; } = 3; }
        public class BadKey { public override string ToString() => throw new InvalidOperationException("key"); }
        [Flags] public enum Bits { None = 0, A = 1, B = 2 }
        public enum Small : byte { X = 200 }
        public interface IHas { int X { get; } int Computed => 9; }
        public abstract class Abstract : IHas { public int X { get; set; } public abstract int Y { get; set; } }
        public class Concrete : Abstract { public override int Y { get; set; } = 2; }
        public class Explicit : IHas { int IHas.X => 4; public int N { get; set; } = 1; }
        public class Nullables { public int? A = 1; public int? B; public RecStruct? S = new RecStruct(1, 2); public Bits? E = Bits.A; public DateTime? D; public (int, int)? T = (1, 2); public BigInteger? I; }
        public class Old { [Obsolete] public int O = 1; [Obsolete("x", true)] public int P => 2; }

        /// <summary>Counts every read: none happens unasked (describing, references, schemas, refused literals).</summary>
        public class Watched
        {
            public static int Reads;
            public int Id { get { Reads++; return 1; } }
            public int Value { get { Reads++; return 2; } set { } }
            public Watched? Next { get { Reads++; return null; } set { } }
        }

        private static readonly Type Opened = typeof(Of<>);
        private static dynamic Expando() { dynamic d = new ExpandoObject(); d.a = 1; d.b = "x"; return d; }
        private static object Cyclic(Func<object> make, Action<object> close) { var o = make(); close(o); return o; }
        private static Exception Thrown() { try { throw new InvalidOperationException("x"); } catch (Exception e) { return e; } }
        private static unsafe object Pointer() { int x = 1; return System.Reflection.Pointer.Box(&x, typeof(int*)); }

        /// <summary>Values and how they are shown as a member of an object (Present).</summary>
        private static readonly (string name, Func<object?> make, string json)[] Results =
        {
            ("char", () => 'c', "\"c\""), ("decimal", () => 1.5m, "1.5"), ("decimal max", () => decimal.MaxValue, "79228162514264337593543950335"),
            ("DateTime", () => new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), "\"2020-01-02T03:04:05.0000000Z\""),
            ("DateTimeOffset", () => new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), "\"2020-01-02T03:04:05.0000000+02:00\""),
            ("TimeSpan", () => TimeSpan.FromSeconds(61), "\"00:01:01\""), ("Guid", () => Guid.Empty, "\"00000000-0000-0000-0000-000000000000\""), ("Uri", () => new Uri("http://a/b"), "\"http://a/b\""),
            ("Version", () => new Version(1, 2, 3), "\"1.2.3\""), ("DateOnly", () => new DateOnly(2020, 1, 2), "\"2020-01-02\""), ("TimeOnly", () => new TimeOnly(3, 4, 5), "\"03:04:05.0000000\""),
            ("relative Uri", () => new Uri("a b/c", UriKind.Relative), "\"a b/c\""), ("scalar keys", () => new Dictionary<DateOnly, int> { [new DateOnly(2020, 1, 2)] = 3 }, "{\"2020-01-02\":3}"),
            ("BigInteger", () => BigInteger.Pow(10, 30), "1" + new string('0', 30)), ("small BigInteger", () => new BigInteger(5), "5"),
            ("Half", () => (Half)1.5, "1.5"), ("Half NaN", () => Half.NaN, "\"NaN\""), ("Int128", () => Int128.MaxValue, Int128.MaxValue.ToString()), ("UInt128", () => UInt128.MaxValue, UInt128.MaxValue.ToString()),
            ("long", () => long.MinValue, "-9223372036854775808"), ("ulong", () => ulong.MaxValue, "18446744073709551615"), ("long past 2^53", () => 9007199254740993L, "9007199254740993"),
            ("NaN", () => double.NaN, "\"NaN\""), ("-0", () => -0.0, "0"), ("IntPtr", () => (IntPtr)7, "\"7\""), ("UIntPtr", () => (UIntPtr)7, "\"7\""),
            ("flags", () => Bits.A | Bits.B, "\"A, B\""), ("undefined enum", () => (Bits)64, "\"64\""), ("byte enum", () => Small.X, "\"X\""),
            ("jagged", () => new[] { new[] { 1, 2 }, new[] { 3 } }, "[[1,2],[3]]"), ("2-d", () => new[,] { { 1, 2 }, { 3, 4 } }, "[[1,2],[3,4]]"),
            ("3-d", () => new[,,] { { { 1 }, { 2 } } }, "[[[1],[2]]]"), ("empty 2-d", () => new int[2, 0], "[[],[]]"), ("non-zero based", () => Array.CreateInstance(typeof(int), new[] { 1, 2 }, new[] { 5, 5 }), "[[0,0]]"),
            ("struct keys", () => new Dictionary<RecStruct, int> { [new RecStruct(1, 2)] = 3 }, "{\"RecStruct { X = 1, Y = 2 }\":3}"), ("enum keys", () => new Dictionary<Bits, int> { [Bits.A] = 3 }, "{\"A\":3}"),
            ("object keys", () => new Dictionary<object, int> { [1] = 4, [new BadKey()] = 5 }, "{\"1\":4,\"BadKey\":5}"),
            ("HashSet", () => new HashSet<int> { 1, 2 }, "[1,2]"), ("Queue", () => new Queue<int>(new[] { 1, 2 }), "[1,2]"), ("LinkedList", () => new LinkedList<int>(new[] { 1 }), "[1]"),
            ("ImmutableArray", () => ImmutableArray.Create(1, 2), "[1,2]"), ("default ImmutableArray", () => default(ImmutableArray<int>), "{\"$error\":\"getter-threw\"}"),
            ("ReadOnlyCollection", () => new ReadOnlyCollection<int>(new[] { 1 }), "[1]"), ("ArraySegment", () => new ArraySegment<int>(new[] { 1, 2, 3 }, 1, 2), "[2,3]"), ("default ArraySegment", () => default(ArraySegment<int>), "{\"$error\":\"getter-threw\"}"),
            // Text, JSON and memory by their content, bounded.
            ("JsonElement", () => JsonDocument.Parse("{\"a\":[1,null,true,{\"b\":1.50}],\"c\":\"x\"}").RootElement, "{\"a\":[1,null,true,{\"b\":1.50}],\"c\":\"x\"}"), ("default JsonElement", () => default(JsonElement), "null"), ("JSON number", () => JsonDocument.Parse("1e999").RootElement, "\"1e999\""),
            ("long JSON", () => JsonDocument.Parse("{\"a\":[" + string.Join(",", Enumerable.Repeat("1", 25)) + "]}"), "{\"a\":[" + string.Join(",", Enumerable.Repeat("1", 25)) + "]}"),
            ("wide JSON", () => JsonSerializer.SerializeToElement(Enumerable.Range(0, 22).ToDictionary(i => "k" + i)), "{" + string.Join(",", Enumerable.Range(0, 22).Select(i => $"\"k{i}\":{i}")) + "}"), ("wide JsonObject", () => JsonSerializer.SerializeToNode(Enumerable.Range(0, 22).ToDictionary(i => "k" + i)), "{" + string.Join(",", Enumerable.Range(0, 22).Select(i => $"\"k{i}\":{i}")) + "}"),
            ("deep JSON", () => JsonDocument.Parse(new string('[', 40) + new string(']', 40)), new string('[', 32) + "\"…\"" + new string(']', 32)),
            ("closed JsonDocument", () => Cyclic(() => JsonDocument.Parse("1"), o => ((IDisposable)o).Dispose()), "{\"$error\":\"getter-threw\"}"), ("JsonValue", () => JsonValue.Create(5), "5"), ("JsonNode", () => JsonNode.Parse("{\"a\":[\"x\",2]}"), "{\"a\":[\"x\",2]}"), ("JsonArray", () => new JsonArray(1, null), "[1,null]"),
            ("StringBuilder", () => new StringBuilder("a\"b"), "\"a\\\"b\""), ("long text", () => new StringBuilder(new string('x', 70_000)), "\"" + new string('x', 65_536) + "…\""), ("chars", () => "abc".AsMemory(1), "\"bc\""), ("Memory of chars", () => new Memory<char>(new[] { 'a' }), "\"a\""), ("bytes", () => new ReadOnlyMemory<byte>(Enumerable.Repeat((byte)7, 25).ToArray()), "[" + string.Join(",", Enumerable.Repeat("7", 25)) + "]"), ("default Memory", () => default(Memory<int>), "[]"),
            ("Memory", () => new Memory<int>(new[] { 1 }), "[1]"), ("lookup", () => new[] { 1, 2, 3 }.ToLookup(x => x % 2), "[[1,3],[2]]"), ("BitArray", () => new BitArray(2), "[false,false]"),
            ("Expando", () => Expando(), "{\"a\":1,\"b\":\"x\"}"), ("anonymous", () => new { a = 1, b = new { c = 2 } }, "{\"a\":1,\"b\":{\"c\":2}}"),
            ("record", () => new Rec(1), "{\"A\":1,\"B\":\"b\"}"), ("record struct", () => new RecStruct(1, 2), "{\"X\":1,\"Y\":2}"), ("Tuple", () => Tuple.Create(1, "a"), "{\"Item1\":1,\"Item2\":\"a\"}"), ("ValueTuple", () => (1, (2, "x")), "{\"Item1\":1,\"Item2\":{\"Item1\":2,\"Item2\":\"x\"}}"),
            ("nullables", () => new Nullables(), "{\"A\":1,\"B\":null,\"S\":{\"X\":1,\"Y\":2},\"E\":\"A\",\"D\":null,\"T\":{\"Item1\":1,\"Item2\":2},\"I\":null}"),
            ("nested generics", () => new Of<Of<int>> { V = new Of<int> { V = 3, L = new List<int> { 1 } } }, "{\"V\":{\"V\":3,\"L\":[1]},\"L\":null}"),
            ("interface and base", () => new Concrete { X = 1 }, "{\"X\":1,\"Y\":2}"), ("explicit interface", () => new Explicit(), "{\"N\":1}"), ("obsolete", () => new Old(), "{\"O\":1,\"P\":2}"),
            ("throwing getter", () => new Throwing(), "{\"Get\":{\"$error\":\"getter-threw\"},\"Set\":1}"), ("read-only", () => new ReadOnly(), "{\"B\":2,\"A\":1,\"C\":3}"),
            ("cyclic list", () => Cyclic(() => new List<object>(), o => ((List<object>)o).Add(o)), "[\"…\"]"), ("cyclic map", () => Cyclic(() => new Dictionary<string, object>(), o => ((Dictionary<string, object>)o).Add("a", o)), "{\"a\":\"…\"}"),
            // Getters of the base library that run code, wait or allocate are read only when named; reflection is shown as text.
            ("Lazy", () => new Lazy<int>(() => throw new InvalidOperationException("ran")), "{\"IsValueCreated\":false}"), ("ThreadLocal", () => new ThreadLocal<int>(() => throw new InvalidOperationException("ran")), "{\"Values\":{\"$error\":\"getter-threw\"},\"IsValueCreated\":false}"),
            ("ValueTask", () => new ValueTask<int>(new TaskCompletionSource<int>().Task), "{\"IsCompleted\":false,\"IsCompletedSuccessfully\":false,\"IsFaulted\":false,\"IsCanceled\":false}"),
            ("CancellationToken", () => CancellationToken.None, "{\"IsCancellationRequested\":false,\"CanBeCanceled\":false}"), ("WeakReference", () => new WeakReference("x"), "{\"TrackResurrection\":false,\"IsAlive\":true,\"Target\":\"x\"}"),
            ("Type", () => typeof(string), "\"System.String\""), ("open type", () => Opened, "\"Rql.Tests.ExoticTypesTests+Of`1\""), ("MethodInfo", () => typeof(object).GetMethod("ToString"), "\"System.String ToString()\""), ("Assembly", () => typeof(Enumerable).Assembly, "\"" + typeof(Enumerable).Assembly.FullName + "\""),
            ("Exception", () => new Exception("m"), "{\"TargetSite\":null,\"Message\":\"m\",\"Data\":{},\"InnerException\":null,\"HelpLink\":null,\"Source\":null,\"HResult\":-2146233088,\"StackTrace\":null}"),
            ("SafeHandle", () => new SafeFileHandle(), "{\"IsClosed\":false,\"IsInvalid\":true,\"IsAsync\":false}"), ("pointer", () => Pointer(), "{}"),
            ("closed stream", () => Cyclic(() => new MemoryStream(), o => ((IDisposable)o).Dispose()), "{\"CanRead\":false,\"CanWrite\":false,\"CanSeek\":false,\"CanTimeout\":false,\"Length\":{\"$error\":\"getter-threw\"},\"Position\":{\"$error\":\"getter-threw\"},\"ReadTimeout\":{\"$error\":\"getter-threw\"},\"WriteTimeout\":{\"$error\":\"getter-threw\"},\"Capacity\":{\"$error\":\"getter-threw\"}}"),
            ("4 wrappers", () => new Of<Of<Of<int>>> { V = new Of<Of<int>> { V = new Of<int> { V = 1 } } }, "{\"V\":{\"V\":{\"V\":1,\"L\":null},\"L\":null},\"L\":null}"),
        };

        [Fact]
        public void AsResults()
        {
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
                foreach (var (name, make, json) in Results)
                {
                    var e = new RqlEngine(mode);
                    Assert.Equal((name, $"{{\"V\":{json}}}"), (name, InTime(() => Json(e.Present(new Box { V = make() }, 5).Items![0]))));
                    // As a query result, streamed, as a key, described and compared: no crash, whatever the answer.
                    e.AddSource("b", () => new Box { V = make() });
                    foreach (var query in new[] { "b | select V", "b | get V", "b | distinct V", "b | group-by V", "b | describe", "b | get V | describe", "b | where V == V", "b | sort V", "b | recurse", "b | select V.Count V[0] len(V)", "b | where V > 1" })
                    {
                        var r = InTime(() => e.Execute(query));
                        Assert.True(r.Ok || r.Diagnostics[0].Code == "getter-threw", $"{name}: {query}: {r.Diagnostics.FirstOrDefault()?.Message}");
                    }
                }
        }

        /// <summary>
        /// Text given for a type and the value it makes as Present shows it, or "!" and the start of the refusal.
        /// </summary>
        private static readonly (Type type, string text, string expected)[] Arguments =
        {
            (typeof(long), "9007199254740993", "9007199254740993"), (typeof(long), "-9223372036854775808", "-9223372036854775808"), (typeof(long), "9223372036854775808", "!out of range for long"), (typeof(long), "1e18", "1000000000000000000"),
            (typeof(ulong), "18446744073709551615", "18446744073709551615"), (typeof(ulong), "-1", "!out of range for ulong"), (typeof(int), "1.5", "!expected an integer"), (typeof(int), "3000000000", "!out of range for int"), (typeof(int), "9007199254740993", "!out of range for int"), (typeof(byte), "256", "!out of range"),
            (typeof(BigInteger), "9007199254740993", "9007199254740993"), (typeof(BigInteger), "\"100000000000000000000000\"", "100000000000000000000000"), (typeof(BigInteger), "1.5", "!expected an integer"), (typeof(BigInteger), "\"x\"", "!expected an integer (or its digits as text)"),
            (typeof(Int128), "\"170141183460469231731687303715884105727\"", "170141183460469231731687303715884105727"), (typeof(Int128), "\"170141183460469231731687303715884105728\"", "!out of range for Int128"), (typeof(UInt128), "-1", "!out of range"), (typeof(Half), "1.5", "1.5"), (typeof(Half), "\"1\"", "!expected a number"),
            (typeof(char), "\"a\"", "\"a\""), (typeof(char), "\"ab\"", "!expected char"), (typeof(decimal), "0.1", "0.1"),
            (typeof(DateTime), "\"2020-01-02T03:04:05Z\"", "\"2020-01-02T03:04:05.0000000Z\""), (typeof(DateTime), "\"2020-01-02T03:04:05.5\"", "\"2020-01-02T03:04:05.5000000\""), (typeof(DateTime), "\"2020-01-02\"", "\"2020-01-02T00:00:00.0000000\""), (typeof(DateTime), "\"01/02/2020\"", "!expected DateTime as text, e.g. "), (typeof(DateTime?), "null", "null"),
            (typeof(DateTimeOffset), "\"2020-01-02T03:04:05+02:00\"", "\"2020-01-02T03:04:05.0000000+02:00\""), (typeof(DateTimeOffset), "\"2020-01-02T03:04:05Z\"", "\"2020-01-02T03:04:05.0000000+00:00\""), (typeof(DateTimeOffset), "\"2020-01-02T03:04:05\"", "!expected DateTimeOffset"),
            (typeof(TimeSpan), "\"1.00:01:01.5\"", "\"1.00:01:01.5000000\""), (typeof(TimeSpan), "61", "!expected TimeSpan"), (typeof(TimeSpan), "\"30\"", "!expected TimeSpan as text"), (typeof(Guid), "\"00000000-0000-0000-0000-000000000001\"", "\"00000000-0000-0000-0000-000000000001\""), (typeof(Guid), "\"x\"", "!expected Guid"), (typeof(Uri), "\"http://a/b\"", "\"http://a/b\""), (typeof(Uri), "\"\"", "!expected Uri"),
            (typeof(Version), "\"1.2.3\"", "\"1.2.3\""), (typeof(Version), "\"1\"", "!expected Version as text, e.g. \"1.2.3\""), (typeof(Version), "1.2", "!expected Version"), (typeof(DateOnly), "\"2020-01-02\"", "\"2020-01-02\""), (typeof(DateOnly), "\"01/02/2020\"", "!expected DateOnly"), (typeof(DateOnly?), "null", "null"),
            (typeof(TimeOnly), "\"03:04\"", "\"03:04:00.0000000\""), (typeof(TimeOnly), "\"3 pm\"", "!expected TimeOnly"), (typeof(Guid[]), "[\"00000000-0000-0000-0000-000000000001\"]", "[\"00000000-0000-0000-0000-000000000001\"]"),
            (typeof(Dictionary<Guid, int>), "{\"00000000-0000-0000-0000-000000000001\": 2}", "{\"00000000-0000-0000-0000-000000000001\":2}"), (typeof(Dictionary<Guid, int>), "{x: 2}", "!invalid key 'x'"),
            (typeof(int[,]), "[[1, 2], [3, 4]]", "[[1,2],[3,4]]"), (typeof(int[,]), "[[1], [2, 3]]", "!the rows differ in length"), (typeof(int[,]), "[1]", "![0]: expected int[]"), (typeof(int[,]), "[]", "[]"), (typeof(int[,,]), "[[[1], [2]]]", "[[[1],[2]]]"), (typeof(int[][]), "[[1], [2, 3]]", "[[1],[2,3]]"),
            (typeof(HashSet<int>), "[1, 1]", "[1]"), (typeof(IReadOnlyList<int>), "[1]", "[1]"), (typeof(Collection<int>), "[1]", "[1]"), (typeof(Queue<int>), "[1]", "!collection has no Add"), (typeof(ISet<int>), "[1]", "!unsupported collection type"), (typeof(ImmutableArray<int>), "[1]", "!adding to ImmutableArray<int> failed"), (typeof(ImmutableList<int>), "[1]", "!cannot construct ImmutableList<int>"),
            (typeof(ReadOnlyCollection<int>), "[1]", "!cannot construct"), (typeof(ArraySegment<int>), "[1]", "!collection has no Add"), (typeof(Memory<int>), "[1]", "[1]"),
            (typeof(Memory<int>), "[\"x\"]", "![0]: expected a number"), (typeof(Memory<int>), "{a: 1}", "!an object literal cannot become int[]"), (typeof(ReadOnlyMemory<Guid>), "[\"00000000-0000-0000-0000-000000000001\"]", "[\"00000000-0000-0000-0000-000000000001\"]"), (typeof(ReadOnlyMemory<char>), "\"abc\"", "\"abc\""), (typeof(Memory<char>), "\"abc\"", "\"abc\""), (typeof(Memory<char>), "[\"a\"]", "!expected a text"),
            (typeof(StringBuilder), "\"abc\"", "\"abc\""), (typeof(StringBuilder), "{Capacity: 5}", "!expected a text"), (typeof(StringBuilder), "5", "!expected a text"), (typeof(List<StringBuilder>), "[\"a\", null]", "[\"a\",null]"),
            (typeof(JsonElement), "{a: [1, 2.5, \"x\", null, true]}", "{\"a\":[1,2.5,\"x\",null,true]}"), (typeof(JsonElement), "null", "null"), (typeof(JsonElement?), "null", "null"), (typeof(JsonElement), "9007199254740993", "9007199254740993"), (typeof(JsonNode), "[1]", "[1]"), (typeof(JsonNode), "\"x\"", "\"x\""), (typeof(JsonObject), "{a: 1}", "{\"a\":1}"), (typeof(JsonObject), "[1]", "!expected JsonObject"), (typeof(JsonArray), "[{a: 1}]", "[{\"a\":1}]"), (typeof(JsonArray), "1", "!expected JsonArray"), (typeof(JsonDocument), "{a: 1}", "{\"a\":1}"), (typeof(Dictionary<string, JsonElement>), "{a: [1]}", "{\"a\":[1]}"), (typeof(JsonElement[]), "[1, \"a\"]", "[1,\"a\"]"),
            (typeof(JsonElement), "range(0, 3)", "[0,1,2]"), (typeof(ConcurrentBag<int>), "[1]", "[1]"), (typeof(List<List<List<List<int>>>>), "[[[[1]]]]", "[[[[1]]]]"),
            (typeof(Dictionary<RecStruct, int>), "{a: 1}", "!invalid key 'a'"), (typeof(Dictionary<Bits, int>), "{A: 1}", "{\"A\":1}"), (typeof(Dictionary<Bits, int>), "{Z: 1}", "!invalid key 'Z'"), (typeof(Dictionary<int, int>), "{\"1\": 2}", "{\"1\":2}"), (typeof(SortedDictionary<object, int>), "{a: 1, b: 2}", "{\"a\":1,\"b\":2}"), (typeof(ExpandoObject), "{a: 1}", "!unsupported map type"), (typeof(ImmutableDictionary<string, int>), "{a: 1}", "!cannot construct"),
            (typeof(Bits), "\"A, B\"", "\"A, B\""), (typeof(Bits), "64", "\"64\""), (typeof(Bits), "0", "\"None\""), (typeof(Bits), "\"A, C\"", "!expected one of None, A, B"), (typeof(Bits), "1.5", "!expected one of None, A, B"),
            (typeof(Small), "200", "\"X\""), (typeof(Small), "1", "\"1\""), (typeof(Small), "\"1\"", "\"1\""), (typeof(Small), "256", "!expected one of X"), (typeof(Small), "-1", "!expected one of X"), (typeof(Small), "\"256\"", "!expected one of X"), (typeof(Small), "\"Xx\"", "!expected one of X"),
            (typeof(Rec), "{A: 1}", "{\"A\":1,\"B\":\"b\"}"), (typeof(RecStruct?), "{X: 1}", "{\"X\":1,\"Y\":0}"), (typeof(Frozen), "{X: 1}", "{\"X\":1}"), (typeof((int, string)), "{Item2: \"a\"}", "{\"Item1\":0,\"Item2\":\"a\"}"), (typeof(Tuple<int, string>), "{Item1: 1, Item2: \"a\"}", "{\"Item1\":1,\"Item2\":\"a\"}"), (typeof(Of<Of<Of<int>>>), "{V: {V: {V: 1}}}", "{\"V\":{\"V\":{\"V\":1,\"L\":null},\"L\":null},\"L\":null}"),
            (typeof(Nullables), "{A: null, S: {X: 1}, E: \"B\", D: \"2020-01-01\", T: {Item1: 5}, I: 3}", "{\"A\":null,\"B\":null,\"S\":{\"X\":1,\"Y\":0},\"E\":\"B\",\"D\":\"2020-01-01T00:00:00.0000000\",\"T\":{\"Item1\":5,\"Item2\":0},\"I\":3}"),
            (typeof(Self), "{Me: {Me: {N: 5}}}", "{\"Me\":{\"Me\":{\"Me\":null,\"N\":5},\"N\":1},\"N\":1}"), (typeof(IHas), "{}", "!IHas is abstract; add \"$type\""), (typeof(IHas), "{\"$type\": \"Concrete\", X: 3, Y: 4}", "{\"X\":3,\"Y\":4}"), (typeof(Abstract), "{X: 1}", "!Abstract is abstract"), (typeof(Explicit), "{X: 1}", "!no member 'X'"),
            (typeof(Throwing), "{Set: 1}", "!'Set': set"), (typeof(Throwing), "{Get: 1}", "!member 'Get' of Throwing is read-only"), (typeof(ThrowingCtor), "{}", "!the constructor of ThrowingCtor failed: ctor"), (typeof(ThrowingArgs), "{a: 1}", "!the constructor ThrowingArgs(int a) failed: args"), (typeof(ReadOnly), "{A: 1}", "!member 'A' of ReadOnly is read-only"), (typeof(ReadOnly), "{B: 1}", "!member 'B' of ReadOnly is read-only"), (typeof(ReadOnly), "{C: 1}", "!member 'C' of ReadOnly is read-only"),
            (typeof(IntPtr), "5", "!expected IntPtr"), (typeof(SafeHandle), "{}", "!SafeHandle is abstract"), (typeof(Action), "{}", "!cannot construct Action"), (typeof(Action), "1", "!expected Action"), (typeof(Type), "\"System.String\"", "!expected Type"), (typeof(MethodInfo), "{}", "!MethodInfo is abstract"), (typeof(Stream), "{}", "!Stream is abstract"), (typeof(Task<int>), "{}", "!cannot construct Task<int>"), (typeof(Lazy<int>), "{Value: 1}", "!member 'Value' of Lazy is read-only"),
            (typeof(WeakReference), "{target: 1}", "!cannot construct"), (typeof(CancellationToken), "{canceled: true}", "!no member 'canceled'"), (typeof(Old), "{O: 3}", "{\"O\":3,\"P\":2}"), (typeof(Self), "[1]", "!expected Self"), (typeof(List<int>), "{a: 1}", "!an object literal cannot become List<int>"),
        };

        private abstract class SafeHandle : System.Runtime.InteropServices.SafeHandle { private SafeHandle() : base(IntPtr.Zero, true) { } }

        [Fact]
        public void AsArguments()
        {
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
                foreach (var (type, text, expected) in Arguments)
                {
                    var e = new RqlEngine(mode);
                    e.Mutations.Enabled = true;
                    string what = $"{TypeModel.FriendlyName(type)} {text}";
                    var actual = InTime(() => e.TryEvaluateValue(text, type, out var v, out var error) ? Json(e.Present(new Box { V = v }, 5).Items![0]).Substring(5).TrimEnd('}') : "!" + error);
                    if (expected[0] == '!') Assert.True(actual.StartsWith(expected, StringComparison.Ordinal), what + " => " + actual);
                    else Assert.Equal((what, expected.TrimEnd('}')), (what, actual));
                    // The same through a member write: what was refused stays refused and changes nothing.
                    var of = Activator.CreateInstance(typeof(Of<>).MakeGenericType(type))!;
                    e.AddSource("of", () => of);
                    var before = of.GetType().GetProperty("V")!.GetValue(of);
                    var set = InTime(() => e.Execute("of | set V = " + text, options: new QueryOptions { AllowMutation = true }));
                    Assert.Equal((what, expected[0] != '!'), (what, set.Ok));
                    if (!set.Ok) Assert.True(Equals(before, of.GetType().GetProperty("V")!.GetValue(of)), what + " changed the member");
                }
        }

        // Integers share doubles past 2^53: never matched, ordered, grouped or copied as their neighbour.
        [Fact]
        public void LargeIntegersAreExact()
        {
            const long a = 9007199254740992, b = 9007199254740993;
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            var items = new[] { new Of<long> { V = b }, new Of<long> { V = a } };
            e.AddSource("i", () => items);
            string Values(string query) => string.Join(" ", e.Execute(query).Rows!.Select(r => Json(r[0])));
            Assert.Equal("9007199254740993", Values("i | where V == 9007199254740993 | select V"));
            Assert.Equal("9007199254740993", Values("i | where V > 9007199254740992 | select V"));
            Assert.Equal("9007199254740992 9007199254740993", Values("i | sort V | select V"));
            Assert.Equal("9007199254740993 9007199254740992", Values("i | distinct V | select V"));
            Assert.True(e.Execute("i | first 1 | set V = 9007199254740995", options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal(9007199254740995, items[0].V);
            var wide = new Of<ulong>();
            e.AddSource("w", () => wide);
            e.AddSource("n", () => items[0]);
            e.AddFunction("t.big", _ => b);
            Assert.True(e.Execute("w | set V = t.big()", options: new QueryOptions { AllowMutation = true }).Ok); // another integer type
            Assert.Equal((ulong)b, wide.V);
            // The plan carries it exactly.
            var plan = RqlParser.Parse("i | where V == 18446744073709551615 and V != -9007199254740993");
            var back = PlanCodec.Deserialize(PlanCodec.Serialize(plan));
            Assert.Equal(PlanCodec.Serialize(plan), PlanCodec.Serialize(back));
            Assert.Contains("18446744073709551615", PlanCodec.Serialize(back));
            Assert.Contains("-9007199254740993", PlanCodec.Serialize(back));
        }

        public enum Wide : long { A = 9007199254740992, B = 9007199254740993 }

        public class Keyed
        {
            public Dictionary<long, string> M { get; set; } = new Dictionary<long, string> { [9007199254740992] = "a", [9007199254740993] = "b" };
            public Dictionary<ulong, string> U { get; set; } = new Dictionary<ulong, string> { [ulong.MaxValue] = "u" };
            public Dictionary<BigInteger, string> B { get; set; } = new Dictionary<BigInteger, string> { [5] = "five" };
            public long L { get; set; } = 9007199254740993;
            public decimal D { get; set; } = 9007199254740993m;
            public Wide E { get; set; } = Wide.B;
            public Half H { get; set; } = (Half)0.1;
            public float F { get; set; }
        }

        // The same for map keys (read, written, shown), text, decimals, enums; Half like float.
        [Fact]
        public void LargeIntegersAreExactAsKeysTextAndEnums()
        {
            var k = new Keyed();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("k", () => k);
            QueryResult Set(string q) => e.Execute("k | set " + q, options: new QueryOptions { AllowMutation = true });
            foreach (var (expr, expected) in new[]
                     {
                         ("M[9007199254740993]", "\"b\""), ("M[9007199254740992]", "\"a\""), ("M[\"9007199254740993\"]", "\"b\""), ("M[L]", "\"b\""), ("U[18446744073709551615]", "\"u\""), ("B[5]", "\"five\""),
                         ("M", "{\"9007199254740992\":\"a\",\"9007199254740993\":\"b\"}"), ("\"id \" + L", "\"id 9007199254740993\""), ("D == 9007199254740993", "true"), ("D == L", "true"), ("D > 9007199254740992", "true"),
                         ("E == 9007199254740992", "false"), ("E == 9007199254740993", "true"), ("H", "0.1"), ("H == 0.1", "true"),
                     })
                Assert.Equal((expr, expected), (expr, Json(e.Execute($"k | select r = ({expr})").Rows![0][0])));
            Assert.True(Set("M[\"9007199254740993\"] = \"x\"").Ok);
            Assert.Equal(("a", "x", 2), (k.M[9007199254740992], k.M[9007199254740993], k.M.Count));
            Assert.True(Set("M = {\"9007199254740995\": \"y\"}").Ok);
            Assert.Equal(9007199254740995, k.M.Keys.Single());
            Assert.True(Set("E = 9007199254740992, D = L, L = D").Ok);
            Assert.Equal((Wide.A, 9007199254740993m, 9007199254740993), (k.E, k.D, k.L));
            // A finite number never becomes an infinity.
            foreach (var bad in new[] { "H = 100000", "F = 1e300", "H = 1e300" }) Assert.Equal("coercion-failed", Set(bad).Diagnostics[0].Code);
            var plan = PlanCodec.Deserialize("{\"rql\":\"0.1\",\"source\":{\"path\":[\"k\"]},\"stages\":[{\"op\":\"select\",\"fields\":[{\"name\":\"v\",\"expr\":{\"path\":[\"M\",{\"key\":9007199254740995}]}}]}]}");
            Assert.Equal("\"y\"", Json(e.Execute(plan).Rows![0][0]));
            Assert.Contains("{\"key\":9007199254740995}", PlanCodec.Serialize(plan));
        }

        public class Taker
        {
            public string Called = "";
            [RqlCallable] public void Uri(Uri u) => Called = "Uri";
            [RqlCallable] public void F(Uri u) => Called = "Uri";
            [RqlCallable] public void F(string s) => Called = "string";
            [RqlCallable] public void K(Dictionary<Guid, int> m) => Called = "Guid keys";
            [RqlCallable] public void K(Dictionary<string, int> m) => Called = "string keys";
            [RqlCallable] public void G(BigInteger b) => Called = "BigInteger";
            [RqlCallable] public void G(int i) => Called = "int";
        }

        public class Link
        {
            public Link(Uri href) { Made = "Uri"; }
            public Link(string href) { Made = "string"; }
            public string Made { get; }
        }

        public class Node : IEnumerable<Node>
        {
            private readonly List<Node> _children = new List<Node>();
            public int Count => _children.Count;
            public Node Add(Node child) { _children.Add(child); return child; }
            public IEnumerator<Node> GetEnumerator() => _children.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        // Text and wide numbers became values of more types: whatever took them before still does.
        [Fact]
        public void NewConversionsChangeNoChoice()
        {
            var t = new Taker();
            var of = new Of<Node>();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("t", () => t);
            e.AddSource("o", () => of);
            e.AddFunction("x.nodes", _ => new List<Node> { new Node(), new Node() });
            foreach (var (call, called) in new[] { ("F(\"abc\")", "string"), ("G(5)", "int"), ("G(9007199254740993)", "BigInteger"), ("Uri(\"a\")", "Uri"), ("K({\"00000000-0000-0000-0000-000000000001\": 1})", "string keys") })
            {
                var r = e.Execute("t | call " + call, options: new QueryOptions { AllowMutation = true });
                Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
                Assert.Equal((call, called), (call, t.Called));
            }
            Assert.True(e.TryEvaluateValue("{href: \"x\"}", typeof(Link), out var link, out var error), error);
            Assert.Equal("string", ((Link)link!).Made);
            Assert.True(e.Execute("o | set V = x.nodes()", options: new QueryOptions { AllowMutation = true }).Ok); // Add returns the element
            Assert.Equal(2, of.V.Count);
        }

        [Fact]
        public void GridsAreReadByRowAndWrittenWhole()
        {
            var grid = new Of<int[,]> { V = new[,] { { 1, 2 }, { 3, 4 } } };
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("g", () => grid);
            QueryResult Set(string q) => e.Execute(q, options: new QueryOptions { AllowMutation = true });
            Assert.Equal("[[3,4],[3,4],3,2,[1,2,3,4],\"!\"]", "[" + string.Join(",", e.Execute("g | select V[1] V[-1] V[1][0] V.Count all = [V[0][0], V[0][1], V[1][0], V[1][1]]").Rows![0].Select(Json)) + ",\"!\"]");
            Assert.Equal("readonly-member", Set("g | set V[0][1] = 5").Diagnostics[0].Code);
            Assert.Equal("readonly-member", Set("g | set V[0] = [5, 6]").Diagnostics[0].Code);
            Assert.Equal(2, grid.V[0, 1]);
            Assert.True(Set("g | set V = [[7]]").Ok);
            Assert.Equal(7, grid.V[0, 0]);
            Assert.Equal("int[,]", TypeModel.FriendlyName(typeof(int[,])));
        }

        // Scalars are described as what they take, not as objects without members.
        [Theory]
        [InlineData(typeof(Guid), "scalar Guid: text, e.g. \"00000000-0000-0000-0000-000000000000\"")]
        [InlineData(typeof(Guid?), "scalar Guid: text, e.g. \"00000000-0000-0000-0000-000000000000\"")]
        [InlineData(typeof(DateTime), "scalar DateTime: text, e.g. \"2026-01-31T12:30:00Z\"")]
        [InlineData(typeof(DateTimeOffset), "scalar DateTimeOffset: text, e.g. \"2026-01-31T12:30:00+02:00\"")]
        [InlineData(typeof(TimeSpan), "scalar TimeSpan: text, e.g. \"1.02:30:00\"")]
        [InlineData(typeof(Uri), "scalar Uri: text, e.g. \"https://example.com/\"")]
        [InlineData(typeof(Version), "scalar Version: text, e.g. \"1.2.3\"")]
        [InlineData(typeof(DateOnly), "scalar DateOnly: text, e.g. \"2026-01-31\"")]
        [InlineData(typeof(TimeOnly), "scalar TimeOnly: text, e.g. \"12:30:00\"")]
        [InlineData(typeof(string), "scalar String: text")]
        [InlineData(typeof(char), "scalar Char: text")]
        [InlineData(typeof(bool), "scalar Boolean: boolean")]
        [InlineData(typeof(int), "scalar Int32: integer")]
        [InlineData(typeof(BigInteger), "scalar BigInteger: integer")]
        [InlineData(typeof(Half), "scalar Half: number")]
        [InlineData(typeof(double?), "scalar Double: number")]
        [InlineData(typeof(IntPtr), "scalar IntPtr")]
        [InlineData(typeof(Bits?), "enum Bits: None A B")]
        public void ScalarsAreDescribed(Type type, string schema)
        {
            var e = new RqlEngine();
            Assert.Equal(schema, AgentFormat.TypeSchema(e, type));
            // The example is a value of the type, and what it is shown as is one again.
            if (schema.IndexOf("e.g. ", StringComparison.Ordinal) is int at && at < 0) return;
            Assert.True(e.TryEvaluateValue(schema.Substring(at + 5), type, out var v, out var error), error);
            Assert.True(e.TryEvaluateValue(Json(e.Present(v).Value), type, out var again, out error), error);
            Assert.Equal(v, again);
        }

        // The same text wherever a scalar becomes text: cells, map keys (read and written), concatenation; values compare by value.
        [Fact]
        public void ScalarTextIsOne()
        {
            var id = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var day = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            var of = new Of<Dictionary<Guid, int>> { V = new Dictionary<Guid, int> { [id] = 3 } };
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => of);
            e.AddSource("d", () => new Box { V = day });
            e.AddSource("u", () => new[] { new Box { V = new Uri("http://a/b") }, new Box { V = new Uri("http://a/b") }, new Box { V = new Version(1, 2) }, new Box { V = new Version(1, 2) } });
            Assert.Equal("3", Json(e.Execute($"o | select V[\"{id}\"]").Rows![0][0]));
            Assert.True(e.Execute($"o | set V[\"{id}\"] = 4", options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal(4, of.V[id]);
            Assert.Equal("\"at 2020-01-02T00:00:00.0000000Z\"", Json(e.Execute("d | select r = (\"at \" + V)").Rows![0][0]));
            Assert.Equal(2, e.Execute("u | distinct V").Total);
            e.AddSource("f", () => new[] { new Box { V = new Uri("http://a/b#1") }, new Box { V = new Uri("http://a/b#2") } });
            Assert.Equal((2, 2), ((int)e.Execute("f | distinct V").Total!, (int)e.Execute("f | group-by V").Total!));
            Assert.False(e.Types.ReadKernel.Equal(new Uri("http://a/b#1"), new Uri("http://a/b#2")));
            var days = new Days { M = { [day] = 7 }, D = day };
            e.AddSource("y", () => new[] { days });
            Assert.Equal("[7,7]", "[" + string.Join(",", e.Execute("y | select M[D] M[\"2020-01-02T00:00:00Z\"]").Rows![0].Select(Json)) + "]");
            Assert.Equal("\"y[0].M[\\\"2020-01-02T00:00:00.0000000Z\\\"]\"", Json(e.Execute("y | get M | select $path").Rows![0][0]));
            Assert.Equal("Dated#2020-01-02", e.RefOf(new Dated()));
            Assert.Contains("scalar TimeSpan: number, e.g. 1.5", AgentFormat.TypeSchema(new RqlEngine().AddAdapter(new Seconds()), typeof(TimeSpan)));
            Assert.True(e.Types.ReadKernel.Equal(new Version(1, 2), new Version(1, 2)));
            Assert.Equal(-1, e.Types.ReadKernel.Compare(new Version(1, 2), new Version(1, 10)));
        }

        public class Days { public Dictionary<DateTime, int> M = new Dictionary<DateTime, int>(); public DateTime D; }
        public class Dated { [RqlId] public DateOnly Day { get; } = new DateOnly(2020, 1, 2); }
        private sealed class Seconds : RqlTypeAdapter<TimeSpan>
        {
            public override System.Text.Json.Nodes.JsonNode? LiteralSchema => System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"number\",\"examples\":[1.5]}");
        }
        public class Chain { public List<Chain>? Next; public Chain? Back; }

        public class Left { public Right A = null!, B = null!, C = null!, D = null!, E = null!, F = null!, G = null!, H = null!; public int N = 1; }
        public class Right { public Left A = null!, B = null!, C = null!, D = null!, E = null!, F = null!, G = null!, H = null!; public Right Fresh => new Right { A = A }; }
        public class Growing<T> { public Growing<(T, T)>? Next { get; set; } public T V { get; set; } = default!; }

        // Objects and types that refer to each other cost what there is of them, not what the paths through them multiply to.
        [Fact]
        public void MutualReferencesDoNotMultiply()
        {
            Left Mutual(int levels)
            {
                var l = new Left();
                var r = new Right();
                foreach (var f in typeof(Left).GetFields().Where(f => f.FieldType == typeof(Right))) f.SetValue(l, r);
                // Fresh children: nothing is shared, so identity alone would not stop it.
                foreach (var f in typeof(Right).GetFields()) f.SetValue(r, levels == 0 ? l : Mutual(levels - 1));
                return l;
            }
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            foreach (var expand in new[] { 3, 12 })
                foreach (var value in new[] { Mutual(0), Mutual(3) })
                {
                    var text = InTime(() => Json(e.Present(value, expand).Items![0]));
                    Assert.True(text.Length < 500_000, $"{expand}: {text.Length}");
                }
            var self = new Self();
            self.Me = self;
            Assert.StartsWith("{\"Me\":{\"$ref\":\"Self@", Json(e.Present(self).Items![0]));
            // Only what is inside itself and what is past the limit is cut: not depth, not a tree whose nodes refer back.
            e.Defaults.MaxFullResultBytes = 1_000_000;
            Chain? chain = null;
            for (int i = 0; i < 25; i++) chain = new Chain { Next = chain == null ? null : new List<Chain> { chain } };
            Assert.Equal(25, Json(e.Present(chain, 60).Items![0]).Split("Next").Length - 1);
            Chain Tree(int levels, Chain? back)
            {
                var c = new Chain { Back = back, Next = new List<Chain>() };
                if (levels > 0) for (int i = 0; i < 11; i++) c.Next.Add(Tree(levels - 1, c));
                return c;
            }
            Assert.Equal(1464, Json(e.Present(Tree(3, null), 20).Items![0]).Split("\"Next\"").Length - 1);
            e.AddSource("l", () => new Left());
            e.AddSource("g", () => new Growing<int>());
            var schema = InTime(() => AgentFormat.Schema(e));
            Assert.True(schema.Length < 200_000, schema.Length.ToString());
            Assert.Contains("Left {", schema);
            Assert.Contains("Right {", schema);
            Assert.True(InTime(() => e.Execute("g | where Nxet == 1 | describe")).Ok);
        }

        [Fact]
        public void NoUnaskedGetters()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            var w = new Watched();
            e.AddSource("w", () => w);
            Watched.Reads = 0;
            e.DescribeTypes();
            AgentFormat.Schema(e);
            e.LiteralShapes(typeof(Watched));
            Assert.True(e.Execute("w | describe").Ok);
            Assert.True(e.Execute("w | count").Ok);
            Assert.False(e.TryEvaluateValue("{Nope: 1}", typeof(Watched), out _, out _));
            Assert.True(e.TryEvaluateValue("{Value: 1}", typeof(Watched), out _, out _));
            Assert.Equal(0, Watched.Reads);
            e.Execute("w | select Value");
            Assert.Equal(1, Watched.Reads);
        }

        // Named, the getters that are never read by themselves are read.
        [Fact]
        public void NamedOnlyGetters()
        {
            var e = new RqlEngine();
            e.AddSource("b", () => new Box { V = new Lazy<int>(() => 3) });
            e.AddSource("t", () => new Box { V = typeof(string) });
            e.AddSource("k", () => new Box { V = Task.FromResult(new Self()) });
            Assert.Equal("3", Json(e.Execute("b | select V.Value").Rows![0][0]));
            Assert.Equal("\"String\"", Json(e.Execute("t | select V.Name").Rows![0][0]));
            Assert.Equal("1", Json(e.Execute("k | select V.Result.N").Rows![0][0]));
            e.AddSource("p", () => new Box { V = new TaskCompletionSource<Self>().Task });
            Assert.True(InTime(() => e.Execute("p | recurse")).Ok);
        }

        [Fact]
        public void ContentIsPresentedAsTheValue()
        {
            string Show(object v) { var r = new RqlEngine().Present(v); return !r.Ok ? "!" + r.Diagnostics[0].Code : r.HasValue ? "=" + Json(r.Value) : r.Total + ":" + string.Join(" ", r.Items!.Select(Json)); }
            foreach (var (value, expected) in new (object, string)[]
            {
                (JsonDocument.Parse("[1,{\"a\":[2]}]").RootElement, "2:1 {\"a\":[2]}"), (JsonDocument.Parse("[]"), "0:"), (JsonDocument.Parse("{\"a\":1}"), "={\"a\":1}"), (JsonValue.Create("x")!, "=\"x\""), (new JsonArray(1, 2), "2:1 2"), (default(JsonElement), "=null"),
                (JsonSerializer.SerializeToElement(Enumerable.Range(0, 300)), "300:" + string.Join(" ", Enumerable.Range(0, 300))),
                (new StringBuilder("x"), "=\"x\""), ("abc".AsMemory(), "=\"abc\""), (new Memory<int>(Enumerable.Range(0, 30).ToArray()), "30:" + string.Join(" ", Enumerable.Range(0, 30))), (Cyclic(() => JsonDocument.Parse("1"), o => ((IDisposable)o).Dispose()), "!getter-threw"),
            })
                Assert.Equal(expected, Show(value));
        }

        private class Timed
        {
            public DateTime At { get; set; } = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            public DateTime Local { get; set; } = new DateTime(2020, 1, 2, 3, 0, 0, DateTimeKind.Utc).ToLocalTime();
            public DateTime? Maybe { get; set; } = new DateTime(2020, 1, 2, 3, 4, 5);
            public DateTimeOffset Off { get; set; } = new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.FromHours(2));
            public DateOnly Day { get; set; } = new DateOnly(2020, 1, 2);
            public TimeOnly Time { get; set; } = new TimeOnly(3, 4);
            public TimeSpan Span { get; set; } = new TimeSpan(1, 2, 30, 0);
            public Guid Id { get; set; } = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
            public Uri Uri { get; set; } = new Uri("https://a.b/#x");
            public Version Version { get; set; } = new Version(1, 2, 3);
            public List<DateOnly> Days { get; set; } = new List<DateOnly> { new DateOnly(2020, 1, 2) };
            public string Text { get; set; } = "2020-01-02";
        }

        [Theory]
        [InlineData("At == \"2020-01-02\"", true), InlineData("At == \"2020-01-02T00:00:00.0000000Z\"", true), InlineData("\"2020-01-02\" == At", true), InlineData("At != \"2020-01-02\"", false), InlineData("At == \"2020-01-03\"", false), InlineData("At == \"02/01/2020\"", false), InlineData("At != \"02/01/2020\"", true)]
        [InlineData("At < \"2020-01-03\"", true), InlineData("\"2020-01-03\" < At", false), InlineData("At >= \"2020-01-02\"", true), InlineData("At < \"soon\"", null), InlineData("\"soon\" < At", null), InlineData("At in [\"x\", \"2020-01-02\"]", true), InlineData("At == 5", null), InlineData("At == Off", null)]
        // An offset makes an instant, on any machine; a date of no kind is compared by the clock time written.
        [InlineData("At == \"2020-01-02T02:00:00+02:00\"", true), InlineData("At == \"2020-01-02T00:00:00+02:00\"", false), InlineData("Local == \"2020-01-02T05:00:00+02:00\"", true), InlineData("Local < \"2020-01-02T03:00:01Z\"", true), InlineData("Maybe == \"2020-01-02T03:04:05+09:00\"", true), InlineData("Maybe == \"2020-01-02T03:04:05Z\"", true)]
        [InlineData("Maybe == \"2020-01-02T03:04:05\"", true), InlineData("Maybe < \"2020-01-02\"", false)]
        [InlineData("Off == \"2020-01-01T22:00:00Z\"", true), InlineData("Off == \"2020-01-02\"", false), InlineData("Off > \"2020-01-01T22:00:00+01:00\"", true)]
        [InlineData("Day == \"2020-01-02\"", true), InlineData("Day > \"2019-12-31\"", true), InlineData("Days contains \"2020-01-02\"", true), InlineData("Days == [\"2020-01-02\"]", true), InlineData("Days.any($ < \"2021-01-01\")", true)]
        [InlineData("Time == \"03:04\"", true), InlineData("Time < \"03:05\"", true), InlineData("Span == \"1.02:30:00\"", true), InlineData("Span > \"00:01:00\"", true), InlineData("Span == \"30\"", false)]
        [InlineData("Id == \"0F8FAD5B-D9CB-469F-A165-70867728950E\"", true), InlineData("Id == \"x\"", false), InlineData("Uri == \"https://a.b/#x\"", true), InlineData("Uri == \"https://a.b/#y\"", false), InlineData("Uri < \"z\"", null), InlineData("Version == \"1.2.3\"", true), InlineData("Version < \"1.10\"", true)]
        [InlineData("Text == \"2020-01-02\"", true), InlineData("Text == Day", true), InlineData("Day == Text", true), InlineData("Day == null", false)]
        public void TextScalarsCompareWithTheirText(string condition, bool? expected)
        {
            var e = new RqlEngine();
            e.AddSource("t", () => new Timed());
            bool Keeps(string c) { var r = e.Execute("t | where " + c); Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message); return r.Items!.Count == 1; }
            Assert.Equal((expected == true, expected == false), (Keeps(condition), Keeps($"not ({condition})")));
        }
    }
}
