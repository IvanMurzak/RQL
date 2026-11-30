using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Rql.Tests
{
    /// <summary>Tests that change what is process-wide run alone: others see their model's cached metadata cleared.</summary>
    [CollectionDefinition("process-wide kinds", DisableParallelization = true)]
    public sealed class ProcessWideKinds { }

    /// <summary>Test helpers: values as exact JSON text, and a time limit for what must never hang.</summary>
    internal static class Shown
    {
        private static readonly JsonSerializerOptions Raw = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static string Json(JsonNode? n) => n == null ? "null" : n.ToJsonString(Raw);

        public static T InTime<T>(Func<T> f)
        {
            var t = Task.Run(f);
            Assert.True(t.Wait(TimeSpan.FromSeconds(30)), "hung");
            return t.Result;
        }
    }
}
