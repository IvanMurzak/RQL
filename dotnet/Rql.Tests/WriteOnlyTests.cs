using System;
using System.Collections.Generic;
using System.Linq;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>Spec §3 "Write-only members", §8 (ADR-0016): set, never read, not restored.</summary>
    public class WriteOnlyTests
    {
        public struct Point { public int X; public int Y; }

        public class Door
        {
            private string? _code;
            public int Id { get; set; } = 7;
            public int Opened { get; private set; }
            public int Level { get; set; } = 1;
            /// <summary>Public setter only; opens on "1234", throws on "broken".</summary>
            public string Code
            {
                set
                {
                    _code = value;
                    if (value == "1234") Opened++;
                    if (value == "broken") throw new InvalidOperationException("lock is broken");
                }
            }
            public string Hidden { private get; set; } = "";
            public Point At { set => Last = value; }
            public Point Last { get; private set; }
            [RqlReadOnly] public int Denied { set { } }
            [RqlIgnore] public int Ignored { set { } }
            public int Failing { get => 0; set => throw new InvalidOperationException("failing"); }
            public string? Seen() => _code;
        }

        public class Sink { public int Count => 1; public object Target { set { } } }

        public class Plain { public int Id = 1; public int Code = 5; }

        private static RqlEngine Engine(Action<RqlEngine>? configure = null, params object[] objects)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            configure?.Invoke(e);
            e.AddSource("d", () => objects.Length == 1 ? objects[0] : objects);
            return e;
        }

        private static QueryResult Run(RqlEngine e, string query, bool dry = false) =>
            e.Execute(query, options: new QueryOptions { AllowMutation = query.Contains("| set"), DryRun = dry });

        private static string Text(QueryResult r) => AgentFormat.Render(r, OutputFormat.Table).Replace("\r", "");

        [Fact]
        public void SetAndReceipt()
        {
            var door = new Door();
            var e = Engine(null, door);
            var dry = Run(e, "d | set Code = \"1234\"", dry: true);
            Assert.Equal((true, 0), (dry.Ok, door.Opened));
            Assert.Equal("[\"Door#7\",\"Code\",\"(write-only)\",\"1234\"]", "[" + string.Join(",", dry.Rows!.Single().Select(c => c!.ToJsonString())) + "]");
            for (int i = 1; i <= 2; i++) // never a no-op: there is no old value to compare with
            {
                var r = Run(e, "d | set Code = \"1234\"");
                Assert.Equal((true, i, 1, 0), (r.Ok, door.Opened, r.Rows!.Count, r.Unchanged ?? 0));
                Assert.Empty(r.Diagnostics);
            }
            Assert.True(Run(e, "d | set Hidden = \"h\", At = {X: 3}").Ok);
            Assert.Equal((3, "h"), (door.Last.X, (string?)typeof(Door).GetProperty("Hidden")!.GetValue(door)));
        }

        // Never read: not in results, recursion, equality or keys; by name it is an error and a warning.
        [Fact]
        public void NeverRead()
        {
            var e = Engine(null, new Door(), new Plain());
            Assert.Equal("{\"Count\":1}", e.Present(new Sink()).Items![0]!.ToJsonString());
            var r = Run(e, "d | select Id Code has(Code)");
            Assert.Equal("{\"$error\":\"writeonly-member\"} 5", r.Rows![0][1]!.ToJsonString() + " " + r.Rows[1][1]!.ToJsonString());
            Assert.Equal(new[] { true, true }, r.Rows.Select(row => row[2]!.GetValue<bool>()));
            var w = r.Diagnostics.Single();
            Assert.Equal((DiagnosticSeverity.Warning, "writeonly-member", "member 'Code' of Door is write-only: it can be set, never read"), (w.Severity, w.Code, w.Message));
            Assert.Empty(Run(e, "d | where has(Code) | select Id").Diagnostics);
            Assert.Equal(1, Run(e, "d | where Code == 5").Total);
            Assert.Equal("coercion-failed", Run(e, "d | first 1 | set Hidden = Code").Diagnostics[0].Code);
            // A filter that only reads write-only members empties a mutation like a typo does.
            var empty = Run(Engine(null, new Door()), "d | where Code == 5 | set Level = 2");
            Assert.Equal((false, "writeonly-member"), (empty.Ok, empty.Diagnostics[0].Code));
            Assert.EndsWith("nothing was changed", empty.Diagnostics[0].Message);
            Assert.True(Run(e, "d | where Code == 6 | set Id = 2").Ok); // another type's Code was read
        }

        [Fact]
        public void PartialWritesAndDenials()
        {
            var e = Engine(null, new Door());
            var part = Run(e, "d | set At.X = 1");
            Assert.Equal("writeonly-member", part.Diagnostics[0].Code);
            Assert.Equal("set the whole value: set At = …", part.Diagnostics[0].Hint);
            Assert.Equal("unknown-member", Run(e, "d | set Denied = 1").Diagnostics[0].Code); // neither readable nor writable: no member
            Assert.Equal("unknown-member", Run(e, "d | set Ignored = 1").Diagnostics[0].Code);
            e.Mutations.CanWrite = (t, m) => m.Name != "Code";
            Assert.Equal("permission-denied", Run(e, "d | set Code = \"1234\"").Diagnostics[0].Code);
        }

        // Written last: whatever fails before leaves them alone; what cannot be restored is said.
        [Fact]
        public void Rollback()
        {
            var door = new Door();
            var e = Engine(null, door);
            var r = Run(e, "d | set Code = \"1234\", Level = 9, Failing = 1");
            Assert.Equal((false, 1, 0), (r.Ok, door.Level, door.Opened));
            Assert.Equal("write 'Failing' failed (failing); 1 earlier write(s) were rolled back; restoring 'Failing' itself also failed, so it may be partially modified", r.Diagnostics[0].Message);
            r = Run(e, "d | set Hidden = \"x\", Code = \"broken\", Level = 9");
            Assert.Equal((false, 1, "broken"), (r.Ok, door.Level, door.Seen()));
            Assert.Equal("write 'Code' failed (lock is broken); 1 earlier write(s) were rolled back; 1 earlier write(s) to write-only members (Hidden) could NOT be restored: "
                + "they have no readable old value; 'Code' is write-only, so what it changed before it failed could not be restored", r.Diagnostics[0].Message);
        }

        public class House { public int Id = 1; public Door Front { get; set; } = new Door(); public Door Spare = new Door { Id = 8 }; }

        // Written last, so what it is reached through may not be assigned in the same set.
        [Fact]
        public void OrderThatWouldBeLostIsRefused()
        {
            var house = new House();
            foreach (var set in new[] { "front.Code = \"1234\", Front = Spare", "Front = null, Front.Code = \"1234\"" })
                Assert.Equal((set, "invalid-plan"), (set, Run(Engine(null, house), "d | set " + set).Diagnostics[0].Code));
            Assert.Equal((0, 7), (house.Front.Opened, house.Front.Id));
            Assert.True(Run(Engine(null, house), "d | set Front.Code = \"1234\", Front.Level = 2").Ok);
        }

        [Fact]
        public void HooksSeeThatThereIsNoOldValue()
        {
            var seen = new List<string>();
            var e = Engine(x => x.Mutations.Committed = x.Mutations.BeforeWrite = rs => seen.AddRange(rs.Select(r => $"{r.Member}:{r.Old}:{r.OldKnown}:{r.New}")), new Door());
            Assert.True(Run(e, "d | set Code = \"1234\", Level = 2").Ok);
            Assert.Equal(new[] { "Code::False:1234", "Level:1:True:2", "Code::False:1234", "Level:1:True:2" }, seen);
        }

        [Fact]
        public void LiteralsCallsAndDescribe()
        {
            var e = Engine(null, new Door());
            Assert.True(e.TryEvaluateValue("{Code: \"1234\", At: {Y: 4}}", typeof(Door), out var v, out var error), error);
            Assert.Equal((1, 4), (((Door)v!).Opened, ((Door)v).Last.Y));
            Assert.Contains(e.LiteralShapes(typeof(Door)).Single(), k => k.Name == "Code");
            var info = e.Types.Info(typeof(Door));
            var code = info.Find("Code")!;
            Assert.Equal((false, true), (code.CanRead, code.CanWrite));
            Assert.DoesNotContain(code, info.ImplicitMembers);
            Assert.Throws<InvalidOperationException>(() => code.Getter(new Door()));
            var described = AgentFormat.Render(Run(e, "d | describe"), OutputFormat.Json);
            Assert.Contains("{\"name\":\"Code\",\"type\":\"string\",\"writable\":true,\"writeOnly\":true}", described);
            Assert.Contains("Code string wo, ", AgentFormat.TypeSchema(e, typeof(Door)));
            Assert.Contains("wo = write-only (set, never read); ", AgentFormat.Schema(e));
            Assert.DoesNotContain("write-only", AgentFormat.Schema(Engine(null, new Plain())));
        }

        private sealed class PlainAdapter : RqlTypeAdapter<Plain>
        {
            public static string? Last;
            protected override void Members(MemberTable<Plain> m) =>
                m.AddWriteOnly<string>("command", (p, v) => Last = v, (p, v) => v == "" ? "empty" : null, "runs a command");
        }

        [Fact]
        public void AdapterMember()
        {
            var e = Engine(x => x.AddAdapter(new PlainAdapter()), new Plain());
            Assert.True(Run(e, "d | set command = \"go\"").Ok);
            Assert.Equal("go", PlainAdapter.Last);
            Assert.Equal("invalid-value", Run(e, "d | set command = \"\"").Diagnostics[0].Code);
            Assert.Equal("{\"$error\":\"writeonly-member\"}", Run(e, "d | select command").Rows![0][0]!.ToJsonString());
            Assert.Contains("command string wo (runs a command)", AgentFormat.TypeSchema(e, typeof(Plain)));
            Assert.Throws<ArgumentNullException>(() => { e.Types.Info(typeof(int)); new MemberTable<Plain>(null!).AddWriteOnly<int>("x", null!); });
        }
    }
}
