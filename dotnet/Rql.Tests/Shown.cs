using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>Tests that change what is process-wide run alone: others see their model's cached metadata cleared.</summary>
    [CollectionDefinition("process-wide kinds", DisableParallelization = true)]
    public sealed class ProcessWideKinds { }

    /// <summary>An engine's vector: "(x, y, z)".</summary>
    internal sealed class VectorAdapter : Rql.Execution.NumericTupleAdapter<System.Numerics.Vector3>
    {
        protected override string Expected => "(x, y, z)";
        protected override int Width => 3;
        protected override float Part(System.Numerics.Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;
        protected override System.Numerics.Vector3? Make(float[] f) => f.Length == 3 ? new System.Numerics.Vector3(f[0], f[1], f[2]) : null;
    }

    /// <summary>Test helpers: values as exact JSON text, and a time limit for what must never hang.</summary>
    internal static class Shown
    {
        private static readonly JsonSerializerOptions Raw = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static string Json(JsonNode? n) => n == null ? "null" : n.ToJsonString(Raw);

        /// <summary>As <see cref="Json"/> without the "$type" of values in places of another type (GivenBackTests).</summary>
        public static string Data(JsonNode? n) => System.Text.RegularExpressions.Regex.Replace(Json(n), @"""\$type"":""[^""]*"",?", "");

        public static QueryResult Mutate(this RqlEngine e, string query, bool dry = false) =>
            e.Execute(query, options: new QueryOptions { AllowMutation = true, DryRun = dry });

        public static T InTime<T>(Func<T> f)
        {
            var t = Task.Run(f);
            Assert.True(t.Wait(TimeSpan.FromSeconds(30)), "hung");
            return t.Result;
        }
    }
}
