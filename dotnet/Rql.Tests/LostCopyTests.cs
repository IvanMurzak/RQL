using System.Collections.Generic;
using System.Linq;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// A part of what a getter makes anew on each read is refused when nothing assigns the change back (spec §8), instead of a receipt
    /// for a change that is lost; and the object that a copy refers to owns the changes in it (spec §13).
    /// </summary>
    public class LostCopyTests
    {
        public struct Point { public int X; }

        public sealed class Node
        {
            public string Name { get; set; } = "n";
            public int Value { get; set; } = 1;
            public int[] Marks = { 1 };
            public float Ratio = float.NaN;
            public Curve? Child { get; set; } = new Curve();
        }

        public struct Info { public int[] Marks; public Node Node; }

        /// <summary>A view of one of the host's times, which it keeps in order.</summary>
        public sealed class Event
        {
            private readonly Host _h;
            private readonly int _i;
            public Event(Host h, int i) { _h = h; _i = i; }
            public int Time { get => _h.Times[_i]; set { _h.Times[_i] = value; System.Array.Sort(_h.Times); } }
        }

        /// <summary>Knows its own time, wherever the host has it now.</summary>
        public sealed class Mark
        {
            private readonly Host _h;
            private int _time;
            public Mark(Host h, int time) { _h = h; _time = time; }
            public int Time { get => _time; set { _h.Times[System.Array.IndexOf(_h.Times, _time)] = value; _time = value; System.Array.Sort(_h.Times); } }
        }

        /// <summary>An object with a life of its own, as an engine has them.</summary>
        public sealed class Asset
        {
            public int Value { get; set; } = 1;
            public Point Point;
            public int[] Raw = { 1, 2 };
            public int[] Triangles { get => Raw.ToArray(); set => Raw = value; }
            [RqlDescription("of all parts; setting them leaves one part")]
            public int[] Merged { get => Raw.ToArray(); set => Raw = value; }
        }

        /// <summary>A view of one of the host's tasks.</summary>
        public sealed class Job
        {
            private readonly Host _h;
            private readonly int _i;
            public Job(Host h, int i) { _h = h; _i = i; }
            public bool Done { get => _h.Done[_i]; set => _h.Done[_i] = value; }
        }

        /// <summary>The list stays, its indexer makes the items.</summary>
        public sealed class MarkList : System.Collections.ArrayList
        {
            private readonly Host _h;
            public MarkList(Host h) { _h = h; }
            public override int Count => _h.Times.Length;
            public override object? this[int i] { get => new Mark(_h, _h.Times[i]); set { } }
        }

        public sealed class View
        {
            private readonly Host _h;
            public View(Host h) { _h = h; }
            public int Value { get => _h.Stored; set { if (value < 100) _h.Stored = value; } }
        }

        public sealed class Curve
        {
            public int[] Raw = { 1, 2 };
            public int[] Keys { get => Raw.ToArray(); set => Raw = value; }
        }

        public sealed class Host
        {
            public string Name { get; set; } = "h";
            public int Stored = 1;
            public Point[] Points = { new Point { X = 1 } };
            public Node[] Nodes = { new Node(), new Node() };
            public Asset[] Assets = { new Asset() };
            public int Assigned;
            public int[] Times = { 1, 1 };
            public Info Kept = new Info { Marks = new[] { 1 } };

            public Point[] Vertices => Points.ToArray();
            public Node[] Bones { get => Nodes.ToArray(); set => Nodes = value; }
            public List<int> NewList => new List<int> { 1 };
            public Dictionary<string, int> NewMap => new Dictionary<string, int> { ["a"] = 1 };
            public Node Copy => new Node();
            public Node[] Copies => new[] { new Node() };
            public View View => new View(this);
            public Event[] Events => new[] { new Event(this, 0), new Event(this, 1) };
            private MarkList? _live;
            public MarkList LiveMarks => _live ??= new MarkList(this);
            public Mark[] TimeMarks => Times.Select(t => new Mark(this, t)).ToArray();
            public bool[] Done = { false, false };
            public Job First => new Job(this, System.Array.IndexOf(Done, false));
            public Job[] Open => Enumerable.Range(0, 2).Where(i => !Done[i]).Select(i => new Job(this, i)).ToArray();
            public Node[] Layers => new[] { new Node { Value = 0 }, new Node { Value = 1 } };
            public Asset[] ClonedAssets { get => Assets.Select(a => new Asset { Value = a.Value }).ToArray(); set => Assets = value; }
            public Info Info => new Info { Marks = new[] { 1 }, Node = new Node() };
            public Asset NewAsset => new Asset();
            public Curve NewCurve => new Curve();
            public Curve OwnCurve { get; } = new Curve();
            public Asset Asset => Assets[0];
            public Asset[] SharedAssets { get => Assets.ToArray(); set { Assets = value; Assigned++; } }
        }

        private sealed class HostAdapter : RqlTypeAdapter<Host>
        {
            protected override void Members(MemberTable<Host> m) => m.CopyOnRead("SharedAssets").CopyOnRead("ClonedAssets");
        }

        private sealed class CurveAdapter : RqlTypeAdapter<Curve>
        {
            protected override void Members(MemberTable<Curve> m) => m.CopyOnRead("Keys");
        }

        private sealed class AssetAdapter : RqlTypeAdapter
        {
            public AssetAdapter() : base(typeof(Asset)) { }
            public override bool? IsAlive(object value) => true;
        }

        private static (Host host, QueryResult result, List<MutationRecord> records) Run(string set, bool dryRun)
        {
            var host = new Host();
            var e = new RqlEngine().AddSource("h", () => host).AddAdapter(new HostAdapter()).AddAdapter(new CurveAdapter()).AddAdapter(new AssetAdapter());
            e.Mutations.Enabled = true;
            var records = new List<MutationRecord>();
            e.Mutations.ValidateBatch = r => { records.AddRange(r); return null; };
            return (host, e.Execute("h | set " + set, options: new QueryOptions { AllowMutation = true, DryRun = dryRun }), records);
        }

        [Theory]
        [InlineData("Vertices[0].X = 5", "Vertices", null)]
        [InlineData("Vertices[0] = {X: 5}", "Vertices", null)]
        [InlineData("Bones[1] = null", "Bones", "set the whole value: set Bones = …")]
        [InlineData("NewList[0] = 5", "NewList", null)]
        [InlineData("NewMap[\"a\"] = 5", "NewMap", null)]
        [InlineData("Asset.Triangles[0] = 5", "Triangles", "set the whole value: set Asset.Triangles = …")]
        [InlineData("Asset.Merged[0] = 5", "Merged", "set the whole value: set Asset.Merged = … (Merged: of all parts; setting them leaves one part)")]
        [InlineData("SharedAssets[0].Triangles[0] = 5", "Triangles", "set the whole value: set SharedAssets[0].Triangles = …")]
        [InlineData("Copy.Marks[0] = 5", "Copy", null)]
        [InlineData("Info.Marks[0] = 5", "Info", null)]
        [InlineData("Copy.Value = 5", "Copy", null)]
        [InlineData("Copies[0].Value = 5", "Copies", null)]
        [InlineData("Layers[0].Value = 1", "Layers", null)]
        [InlineData("Info.Node.Value = 5", "Info", null)]
        [InlineData("Copy.Child = null", "Copy", null)]
        [InlineData("Copy.Ratio = 5", "Copy", null)]
        [InlineData("NewAsset.Value = 5", "NewAsset", null)]
        [InlineData("NewAsset.Point.X = 5", "NewAsset", null)]
        [InlineData("ClonedAssets[0].Value = 5", "ClonedAssets", "set the whole value: set ClonedAssets = …")]
        public void AChangeThatNothingKeepsIsRefusedBeforeAnyWrite(string set, string member, string? hint)
        {
            foreach (var dryRun in new[] { true, false })
            {
                var (host, r, _) = Run("Name = \"new\", " + set, dryRun);
                Assert.False(r.Ok, r.ToJson(includeStats: false));
                Assert.Equal("readonly-member", r.Diagnostics[0].Code);
                Assert.Contains($"'{member}' returns a new object each time it is read", r.Diagnostics[0].Message);
                Assert.Equal(hint, r.Diagnostics[0].Hint);
                Assert.Equal("h", host.Name);
            }
        }

        [Fact]
        public void WhatKeepsTheChangeIsWritten()
        {
            var (host, r, _) = Run("View.Value = 5, Bones[0].Value = 6, Bones[1].Marks[0] = 7, OwnCurve.Keys[1] = 8", dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal((5, 6, 7, 8), (host.Stored, host.Nodes[0].Value, host.Nodes[1].Marks[0], host.OwnCurve.Raw[1]));
        }

        /// <summary>A member with a setter of its own may be a handle: what the host makes of the value is its own matter.</summary>
        [Theory]
        [InlineData("View.Value = 500")]
        [InlineData("Events[0].Time = 5")]
        [InlineData("TimeMarks[0].Time = 5")]
        [InlineData("LiveMarks[0].Time = 5")]
        public void AHandleIsWrittenWhateverTheHostMakesOfIt(string set)
        {
            var (host, r, _) = Run(set, dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Single(r.Rows!);
            Assert.Equal(set.Contains("Time") ? new[] { 1, 5 } : new[] { 1, 1 }, host.Times);
        }

        /// <summary>The getter picks its object by the state that is written.</summary>
        [Theory]
        [InlineData("First.Done = true")]
        [InlineData("Open[0].Done = true")]
        public void AHandleThatTheWriteMovesOnIsWritten(string set)
        {
            var (host, r, _) = Run(set, dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(new[] { true, false }, host.Done);
        }

        [Fact]
        public void AListInAStructIsTheHostsOwn()
        {
            var (host, r, _) = Run("Kept.Marks[0] = 5", dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(5, host.Kept.Marks[0]);
        }

        /// <summary>The array is a copy, the engine object in it is not: it owns the change, and the array is not assigned.</summary>
        [Theory]
        [InlineData("SharedAssets[0].Value = 5", 5, 0)]
        [InlineData("SharedAssets[0].Point.X = 5", 1, 5)]
        public void AnEngineObjectInACopyOwnsItsChanges(string set, int value, int x)
        {
            var (host, r, records) = Run(set, dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal((value, x), (host.Assets[0].Value, host.Assets[0].Point.X));
            Assert.Same(host.Assets[0], records[0].Owner);
            Assert.Equal(0, host.Assigned);
        }

        [Fact]
        public void TheHolderOwnsAChangeOfTheCopyItself()
        {
            var (host, r, records) = Run("SharedAssets[0] = null", dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Same(host, records[0].Owner);
            Assert.Equal(1, host.Assigned);
            Assert.Null(host.Assets[0]);
        }
    }
}
