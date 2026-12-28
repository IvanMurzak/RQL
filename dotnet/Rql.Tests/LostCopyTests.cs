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
        }

        /// <summary>An object with a life of its own, as an engine has them.</summary>
        public sealed class Asset
        {
            public int Value { get; set; } = 1;
            public Point Point;
            public int[] Raw = { 1, 2 };
            public int[] Triangles { get => Raw.ToArray(); set => Raw = value; }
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

            public Point[] Vertices => Points.ToArray();
            public Node[] Bones { get => Nodes.ToArray(); set => Nodes = value; }
            public List<int> NewList => new List<int> { 1 };
            public Dictionary<string, int> NewMap => new Dictionary<string, int> { ["a"] = 1 };
            public Node Copy => new Node();
            public Node[] Copies => new[] { new Node() };
            public View View => new View(this);
            public Curve NewCurve => new Curve();
            public Curve OwnCurve { get; } = new Curve();
            public Asset Asset => Assets[0];
            public Asset[] SharedAssets { get => Assets.ToArray(); set { Assets = value; Assigned++; } }
        }

        private sealed class HostAdapter : RqlTypeAdapter<Host>
        {
            protected override void Members(MemberTable<Host> m) => m.CopyOnRead("SharedAssets");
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
        [InlineData("SharedAssets[0].Triangles[0] = 5", "Triangles", "set the whole value: set SharedAssets[0].Triangles = …")]
        [InlineData("Copy.Marks[0] = 5", "Copy", null)]
        public void APartOfANewCollectionIsRefusedBeforeAnyWrite(string set, string member, string? hint)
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

        /// <summary>A new object may be a copy or a handle, so the write is made: a copy does not keep it.</summary>
        [Theory]
        [InlineData("Copy.Value = 5", "Copy")]
        [InlineData("Copies[0].Value = 5", "Copies")]
        [InlineData("NewCurve.Keys[0] = 5", "NewCurve")]
        public void AChangeThatANewObjectDoesNotKeepFailsAndIsRolledBack(string set, string member)
        {
            Assert.True(Run(set, dryRun: true).result.Ok);
            var (host, r, _) = Run("Name = \"new\", " + set, dryRun: false);
            Assert.False(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal("coercion-failed", r.Diagnostics[0].Code);
            Assert.Contains($"'{member}' returns a new object each time it is read", r.Diagnostics[0].Message);
            Assert.Contains("1 earlier write(s) were rolled back", r.Diagnostics[0].Message);
            Assert.Equal("h", host.Name);
        }

        [Fact]
        public void WhatKeepsTheChangeIsWritten()
        {
            var (host, r, _) = Run("View.Value = 5, Bones[0].Value = 6, Bones[1].Marks[0] = 7, OwnCurve.Keys[1] = 8, Copy.Value = 1", dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal((5, 6, 7, 8), (host.Stored, host.Nodes[0].Value, host.Nodes[1].Marks[0], host.OwnCurve.Raw[1]));
            Assert.Equal(1, r.Unchanged); // Copy.Value was 1
        }

        /// <summary>The array is a copy, the engine object in it is not: it owns the change, and the array is not assigned.</summary>
        [Theory]
        [InlineData("SharedAssets[0].Value = 5")]
        [InlineData("SharedAssets[0].Point.X = 5")]
        public void AnEngineObjectInACopyOwnsItsChanges(string set)
        {
            var (host, r, records) = Run(set, dryRun: false);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(5, host.Assets[0].Value + host.Assets[0].Point.X - (set.Contains("Point") ? 1 : 0));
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
