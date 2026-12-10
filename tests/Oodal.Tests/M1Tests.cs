using System.Net;
using System.Text;
using System.Text.Json;
using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

// M1: the live OpenAI gateway. Tests run against a stub HTTP handler
// returning canned chat-completion responses, so the parsing,
// invariant enforcement, auth-stop, and usage logging are all proven
// without a network or a credential.
public class M1Tests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 25, 20, 50, 0, TimeSpan.Zero);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        // The gateway calls HttpClient.Send, so the stub overrides the
        // synchronous Send; SendAsync is provided for completeness.
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => _respond(request);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_respond(request));
    }

    private static HttpResponseMessage Completion(string content, int promptTokens = 1000, int completionTokens = 500)
    {
        var payload = new
        {
            choices = new[] { new { message = new { content } } },
            usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens, total_tokens = promptTokens + completionTokens },
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }

    private static OpenAiGateway Gateway(HttpMessageHandler handler, Dictionary<string, OpenAiModelPrice>? prices = null) =>
        new(
            new OpenAiGatewayConfig
            {
                JudgeModel = "test-judge",
                ExpandModel = "test-expand",
                Prices = prices ?? new Dictionary<string, OpenAiModelPrice>(),
            },
            new StaticOpenAiCredential("test-key"),
            new HttpClient(handler));

    private static Observation Obs() => new()
    {
        Id = "obs-m1",
        Kind = "message",
        Subject = "Something broke",
        Summary = "A thing stopped working at the site.",
        ReceivedAt = "2026-11-25T20:49:00Z",
        RawPayloadRef = "inbox/test/m1.txt",
        // Phase 4 evidence gate: a draft needs recorded evidence.
        Evidence = new List<string> { "The report names the failing step and the error text." },
    };

    private static List<Candidate> Cands() => new()
    {
        new Candidate { Id = "cand-a", Title = "A", Description = "Candidate A.", Origin = "recall", ProposedAction = new ProposedAction { Executor = "draft-reply", Summary = "Draft a reply about A." } },
        new Candidate { Id = "cand-b", Title = "B", Description = "Candidate B.", Origin = "recall" },
    };

    private const string JudgeContent = """
        {"entries":[
          {"candidateId":"cand-a","probability":0.7,"rationale":"Fits the report."},
          {"candidateId":"cand-b","probability":0.1,"rationale":"Less likely."},
          {"candidateId":"UNKNOWN","probability":0.2,"rationale":"Evidence is thin."}
        ]}
        """;

    [Fact]
    public void Judge_ReturnsValidatedDistribution_AndLogsUsageWithConfiguredCost()
    {
        var prices = new Dictionary<string, OpenAiModelPrice>
        {
            ["test-judge"] = new() { InputPerMillion = 2.0, OutputPerMillion = 4.0 },
        };
        var gateway = Gateway(new StubHandler(_ => Completion(JudgeContent)), prices);

        var distribution = gateway.Judge("run-m1", Obs(), Cands(), FixedNow);

        Assert.Equal("openai", distribution.Model.Gateway);
        Assert.Equal("test-judge", distribution.Model.ModelName);
        Assert.Equal("cand-a", distribution.Top().CandidateId);
        Assert.Equal(0.7, distribution.Top().Probability, precision: 6);

        var usage = Assert.Single(gateway.DrainUsage());
        Assert.Equal("judge", usage.CallKind);
        Assert.Equal(1000, usage.PromptTokens);
        Assert.Equal(500, usage.CompletionTokens);
        Assert.Equal(1500, usage.TotalTokens);
        // 1000/1e6 * $2.00 + 500/1e6 * $4.00 = $0.004
        Assert.Equal(0.004, usage.EstimatedCostUsd!.Value, precision: 9);
        Assert.Empty(gateway.DrainUsage()); // drained means drained
    }

    [Fact]
    public void Judge_WithoutConfiguredPrice_LogsTokensAndNullCost()
    {
        var gateway = Gateway(new StubHandler(_ => Completion(JudgeContent)));
        gateway.Judge("run-m1", Obs(), Cands(), FixedNow);
        var usage = Assert.Single(gateway.DrainUsage());
        Assert.Equal(1500, usage.TotalTokens);
        Assert.Null(usage.EstimatedCostUsd);
    }

    [Fact]
    public void Judge_NormalizesProbabilitiesThatDoNotSumToOne()
    {
        const string content = """
            {"entries":[
              {"candidateId":"cand-a","probability":0.45,"rationale":"r"},
              {"candidateId":"cand-b","probability":0.0,"rationale":"r"},
              {"candidateId":"UNKNOWN","probability":0.45,"rationale":"r"}
            ]}
            """;
        var gateway = Gateway(new StubHandler(_ => Completion(content)));

        var distribution = gateway.Judge("run-m1", Obs(), Cands(), FixedNow);

        Assert.Equal(1.0, distribution.Entries.Sum(e => e.Probability), precision: 9);
        Assert.Equal(0.5, distribution.Entries.Single(e => e.CandidateId == "cand-a").Probability, precision: 9);
    }

    [Fact]
    public void Judge_RejectsEntriesNamingAnUnsuppliedCandidate()
    {
        const string content = """
            {"entries":[
              {"candidateId":"cand-a","probability":0.5,"rationale":"r"},
              {"candidateId":"cand-zzz","probability":0.3,"rationale":"r"},
              {"candidateId":"UNKNOWN","probability":0.2,"rationale":"r"}
            ]}
            """;
        var gateway = Gateway(new StubHandler(_ => Completion(content)));

        var ex = Assert.Throws<InvalidOperationException>(() => gateway.Judge("run-m1", Obs(), Cands(), FixedNow));
        Assert.IsNotType<OpenAiAuthException>(ex);
    }

    [Fact]
    public void Judge_AuthRejection_ThrowsOpenAiAuthException()
    {
        var gateway = Gateway(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"Incorrect API key provided\"}}", Encoding.UTF8, "application/json"),
        }));

        Assert.Throws<OpenAiAuthException>(() => gateway.Judge("run-m1", Obs(), Cands(), FixedNow));
    }

    [Fact]
    public void Expand_ParsesProposalsAsExpandOriginCandidates()
    {
        const string content = """
            {"candidates":[
              {"title":"Power supply brownout","description":"Site power dips reset the device.","rationale":"Explains intermittent failure."},
              {"title":"Firmware regression","description":"A recent update broke the flow.","rationale":"Started right after the update window."}
            ]}
            """;
        var gateway = Gateway(new StubHandler(_ => Completion(content)));

        var proposed = gateway.Expand(Obs(), Cands());

        Assert.Equal(2, proposed.Count);
        Assert.All(proposed, c => Assert.Equal("expand", c.Origin));
        Assert.All(proposed, c => Assert.StartsWith("cand-expand-", c.Id));
        Assert.Equal("Power supply brownout", proposed[0].Title);
        var usage = Assert.Single(gateway.DrainUsage());
        Assert.Equal("expand", usage.CallKind);
        Assert.Equal("test-expand", usage.ModelName);
    }

    [Fact]
    public void Tick_WithOpenAiGateway_LogsUsageOnTheRunRecord()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        var store = new InMemoryKnowledgeStore();
        foreach (var c in Cands()) store.Seed(c);
        var gateway = Gateway(new StubHandler(_ => Completion(JudgeContent)));
        var loop = new OodalLoop(store, gateway, new FileStateStore(stateDir), () => FixedNow);

        var result = loop.Tick(Obs());

        Assert.Equal("draft", result.Run.Decision.Type);
        var usage = Assert.Single(result.Run.ModelUsage!);
        Assert.Equal("openai", usage.Gateway);
        Assert.Equal(1500, usage.TotalTokens);
        // And it survives the ledger round-trip.
        var persisted = Assert.Single(new FileStateStore(stateDir).ReadRuns());
        Assert.Single(persisted.ModelUsage!);
    }

    [Fact]
    public void Tick_WithFakeGateway_LeavesModelUsageNull()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        var store = new InMemoryKnowledgeStore();
        foreach (var c in Cands()) store.Seed(c);
        var loop = new OodalLoop(store, new FakeModelGateway(), new FileStateStore(stateDir), () => FixedNow);

        var result = loop.Tick(Obs());

        Assert.Null(result.Run.ModelUsage);
    }

    [Fact]
    public void EnvironmentCredential_MissingVariable_FailsWithGuidance()
    {
        var credential = new EnvironmentOpenAiCredential($"OODAL_TEST_MISSING_{Guid.NewGuid():N}");
        var ex = Assert.Throws<InvalidOperationException>(() => credential.GetApiKey());
        Assert.Contains("is not set", ex.Message);
    }
}
