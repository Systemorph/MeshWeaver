using System;
using System.Text.Json.Nodes;
using MeshWeaver.AI;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 #8827: on memex-cloud 2026-12-10 12:22:30Z a <c>partitions:all</c> free-text search fanned out over 149
/// of 368 partition schemas; the cross-schema read took 10,543 ms and finished 167 ms after the query
/// fan-in's 15 s bound. The fan-in classified it (<see cref="QueryProviderStalledException"/>: transient,
/// store stall, retryable) — and the search tool then answered <c>"Error: …"</c>, the same shape as a
/// malformed query, so the caller could not tell "retry, or anchor it" from "your query is wrong". A stall
/// must reach the caller as what it is: an unavailable, retryable answer that says which remedy fits.
/// </summary>
public class AStalledSearchIsAClassifiedAnswerTest
{
    private const string Query = "fine-tuning local models benchmark partitions:all";

    [Fact]
    public void ASlowProvider_IsUnavailableAndRetryable_WithTheAnchorRemedy()
    {
        var stall = new QueryProviderStalledException(
            "PostgreSqlPartitionedMeshQuery", TimeSpan.FromSeconds(15), Query, "user-1",
            threadPoolPending: 0, threadPoolThreads: 48);

        var answer = MeshOperations.StalledSearchAnswer(stall)
            ?? throw new Xunit.Sdk.XunitException("a store stall must produce an answer");

        answer.Should().NotStartWith("Error:", "a store stall is not an error in the query");
        var json = Parse(answer);
        Field(json, "status").GetValue<string>().Should().Be("unavailable");
        Field(json, "retryable").GetValue<bool>().Should().BeTrue();
        Field(json, "kind").GetValue<string>().Should().Be(stall.ClassifiedKind);
        Field(json, "layer").GetValue<string>().Should().Be(stall.ClassifiedLayer);
        Field(json, "hint").GetValue<string>().Should().Contain("namespace:", "a slow fan-out is cured by anchoring it");
        answer.Should().NotContain("user-1", "the answer names the stall, not who asked");
    }

    [Fact]
    public void ABackloggedReplica_IsUnavailableAndRetryable_WithTheRetryRemedy()
    {
        var stall = new QueryProviderStalledException(
            "PostgreSqlPartitionedMeshQuery", TimeSpan.FromSeconds(15), Query, "user-1",
            threadPoolPending: 7_923, threadPoolThreads: 78);

        var json = Parse(MeshOperations.StalledSearchAnswer(stall)
            ?? throw new Xunit.Sdk.XunitException("a store stall must produce an answer"));

        Field(json, "status").GetValue<string>().Should().Be("unavailable");
        Field(json, "hint").GetValue<string>().Should().Contain("retry");
        Field(json, "hint").GetValue<string>().Should().NotContain("namespace:",
            "a backlogged replica is not cured by narrowing the query");
    }

    private static JsonObject Parse(string answer) =>
        JsonNode.Parse(answer) as JsonObject
        ?? throw new Xunit.Sdk.XunitException($"the answer is not a JSON object: {answer}");

    private static JsonNode Field(JsonObject json, string name) =>
        json[name] ?? throw new Xunit.Sdk.XunitException($"the answer carries no '{name}': {json.ToJsonString()}");

    [Fact]
    public void AnyOtherFailure_IsNotReclassified()
    {
        MeshOperations.StalledSearchAnswer(new InvalidOperationException("bad query")).Should().BeNull();
    }
}
