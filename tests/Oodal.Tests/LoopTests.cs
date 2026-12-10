using System.Text.Json;
using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

public class LoopTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 7, 12, 5, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(LoopTests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oodal.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found above the test assembly.");
    }

    private static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "design", "fixtures", name))).RootElement;

    private static (Observation Observation, List<Candidate> Candidates, Dictionary<string, List<DistributionEntry>> Script) LoadFixture(string name)
    {
        var root = Fixture(name);
        var observation = root.GetProperty("observation").Deserialize<Observation>(OodalJson.Options)!;
        var candidates = root.GetProperty("candidates").Deserialize<List<Candidate>>(OodalJson.Options)!;
        var entries = root.GetProperty("decisionDistribution").GetProperty("entries").Deserialize<List<DistributionEntry>>(OodalJson.Options)!;
        return (observation, candidates, new Dictionary<string, List<DistributionEntry>> { [observation.Id] = entries });
    }

    private static OodalLoop BuildLoop(string stateDir, List<Candidate> candidates, Dictionary<string, List<DistributionEntry>> script)
    {
        var store = new InMemoryKnowledgeStore();
        foreach (var c in candidates) store.Seed(c); // no match terms: always recalled
        return new OodalLoop(store, new FakeModelGateway(script), new FileStateStore(stateDir), () => FixedNow);
    }

    [Fact]
    public void RetailFixture_DraftsConnectivityReply()
    {
        var (observation, candidates, script) = LoadFixture("retail-operator-support.json");
        var stateDir = TempDir();
        var loop = BuildLoop(stateDir, candidates, script);

        var result = loop.Tick(observation);

        Assert.Equal("draft", result.Run.Decision.Type);
        Assert.Equal("cand-site-network-down", result.Run.Decision.SelectedCandidateId);
        Assert.Equal("draft-only-prototype", result.Run.Decision.PolicyGate);
        Assert.NotNull(result.Draft);
        Assert.Equal("draft-reply", result.Draft!.Executor);
        Assert.Equal("reply", result.Draft.Kind);
        Assert.True(result.Draft.RequiresApproval);
        Assert.Equal("processed", observation.Status);

        var state = new FileStateStore(stateDir);
        Assert.Single(state.ReadRuns());
        Assert.Single(state.ReadDrafts());
    }

    [Fact]
    public void HostingFixture_UnknownDominant_EscalatesWithoutDraft()
    {
        var (observation, candidates, script) = LoadFixture("hosting-alert.json");
        var stateDir = TempDir();
        var loop = BuildLoop(stateDir, candidates, script);

        var result = loop.Tick(observation);

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("unknown-dominant", result.Run.Decision.PolicyGate);
        Assert.Equal(Candidate.UnknownId, result.Run.Decision.SelectedCandidateId);
        Assert.Null(result.Draft);
        Assert.NotNull(result.Run.Escalation);
        Assert.Equal("escalated", observation.Status);
        Assert.Empty(new FileStateStore(stateDir).ReadDrafts());
    }

    [Fact]
    public void UnscriptedObservation_FakeGatewayPutsAllMassOnUnknown_AndEscalates()
    {
        var stateDir = TempDir();
        var store = new InMemoryKnowledgeStore();
        store.Seed(new Candidate { Id = "cand-a", Title = "A", Description = "A candidate.", Origin = "recall" });
        var loop = new OodalLoop(store, new FakeModelGateway(), new FileStateStore(stateDir), () => FixedNow);
        var observation = new Observation { Id = "obs-x", Summary = "Something happened.", ReceivedAt = "2026-11-07T12:00:00Z", RawPayloadRef = "inbox/x/a.txt" };

        var result = loop.Tick(observation);

        Assert.Equal(1.0, result.Distribution.Entries.Single(e => e.CandidateId == Candidate.UnknownId).Probability);
        Assert.Equal("escalate", result.Run.Decision.Type);
    }

    // Decision policy v1 (design/DECISION-POLICY.md): draft needs the
    // top candidate at 0.5+ AND ahead of UNKNOWN by 0.2+.
    private static TickResult TickWithDistribution(double topProbability, double secondProbability, double unknownProbability)
    {
        var stateDir = TempDir();
        var candidates = new List<Candidate>
        {
            new()
            {
                Id = "cand-a", Title = "A", Description = "First candidate.", Origin = "recall",
                ProposedAction = new ProposedAction { Executor = "draft-reply", Summary = "Reply about A." },
            },
            new() { Id = "cand-b", Title = "B", Description = "Second candidate.", Origin = "recall" },
        };
        var observation = new Observation
        {
            Id = "obs-policy", Kind = "message", Summary = "Policy probe.", ReceivedAt = "2026-11-07T12:00:00Z", RawPayloadRef = "inbox/x/policy.txt",
            // Phase 4 evidence gate: these probes test the numeric
            // gates, so the observation carries recorded evidence.
            Evidence = new List<string> { "A discriminating check ran and supported the top candidate." },
        };
        var script = new Dictionary<string, List<DistributionEntry>>
        {
            [observation.Id] = new()
            {
                new() { CandidateId = "cand-a", Probability = topProbability, Rationale = "r" },
                new() { CandidateId = "cand-b", Probability = secondProbability, Rationale = "r" },
                new() { CandidateId = Candidate.UnknownId, Probability = unknownProbability, Rationale = "r" },
            },
        };
        return BuildLoop(stateDir, candidates, script).Tick(observation);
    }

    [Fact]
    public void DecisionPolicy_TopClearsFloorAndMargin_Drafts()
    {
        // Top 0.55, UNKNOWN 0.15: margin 0.40 clears the 0.2 requirement.
        var result = TickWithDistribution(0.55, 0.30, 0.15);

        Assert.Equal("draft", result.Run.Decision.Type);
        Assert.Equal("draft-only-prototype", result.Run.Decision.PolicyGate);
        Assert.Equal("cand-a", result.Run.Decision.SelectedCandidateId);
        Assert.NotNull(result.Draft);
    }

    [Fact]
    public void DecisionPolicy_TopClearsFloorButFailsMargin_EscalatesOnMargin()
    {
        // Top 0.55, UNKNOWN 0.45: margin 0.10 is under the 0.2 requirement.
        var result = TickWithDistribution(0.55, 0.00, 0.45);

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("unknown-margin", result.Run.Decision.PolicyGate);
        Assert.Equal(Candidate.UnknownId, result.Run.Decision.SelectedCandidateId);
        Assert.Contains("0.55", result.Run.Decision.Reason);
        Assert.Contains("0.45", result.Run.Decision.Reason);
        Assert.Null(result.Draft);
        Assert.NotNull(result.Run.Escalation);
    }

    [Fact]
    public void DecisionPolicy_TopBelowFloor_EscalatesOnThreshold()
    {
        // Top 0.45 is below the 0.5 draft floor, whatever the margin.
        var result = TickWithDistribution(0.45, 0.25, 0.30);

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("confidence-threshold", result.Run.Decision.PolicyGate);
        Assert.Null(result.Draft);
        Assert.NotNull(result.Run.Escalation);
    }

    [Fact]
    public void DistributionValidation_RejectsMissingUnknownAndBadSum()
    {
        var missing = new DecisionDistribution
        {
            Id = "dist-x", RunId = "run-x", ObservationId = "obs-x",
            Entries = new() { new() { CandidateId = "cand-a", Probability = 1.0, Rationale = "r" } },
        };
        Assert.Throws<InvalidOperationException>(() => missing.ValidateAgainst(new[] { "cand-a" }));

        var badSum = new DecisionDistribution
        {
            Id = "dist-x", RunId = "run-x", ObservationId = "obs-x",
            Entries = new()
            {
                new() { CandidateId = "cand-a", Probability = 0.5, Rationale = "r" },
                new() { CandidateId = Candidate.UnknownId, Probability = 0.4, Rationale = "r" },
            },
        };
        Assert.Throws<InvalidOperationException>(() => badSum.ValidateAgainst(new[] { "cand-a" }));
    }

    [Fact]
    public void FolderInboxAdapter_ParsesHeadersAndBody()
    {
        var root = TempDir();
        var inboxDir = Path.Combine(root, "retail");
        Directory.CreateDirectory(inboxDir);
        File.WriteAllText(Path.Combine(inboxDir, "printer-error.txt"),
            "Subject: Label printer says network error\nFrom: Cedar Lantern Goods packing operator\nAt: 2026-11-07T11:58:00Z\nTags: retail, labels\n\nLabel printer shows a network error at packing.\n");

        var adapter = new FolderInboxAdapter(root);
        var items = adapter.Scan("retail");

        var item = Assert.Single(items);
        Assert.Equal("obs-retail-printer-error", item.Id);
        Assert.Equal("Label printer says network error", item.Subject);
        Assert.Equal("Cedar Lantern Goods packing operator", item.Sender);
        Assert.Contains("labels", item.Tags);
        Assert.Contains("network error", item.Summary);
        Assert.Equal("pending", item.Status);
    }

    [Theory]
    [InlineData(typeof(Observation), "observation.schema.json")]
    [InlineData(typeof(Candidate), "candidate.schema.json")]
    [InlineData(typeof(DecisionDistribution), "decision-distribution.schema.json")]
    [InlineData(typeof(RunRecord), "run-record.schema.json")]
    [InlineData(typeof(OutboxDraft), "outbox-draft.schema.json")]
    [InlineData(typeof(KnowledgeChangeProposal), "knowledge-change-proposal.schema.json")]
    public void SerializedPropertyNames_MatchD2SchemaExactly(Type type, string schemaFile)
    {
        var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "design", "schemas", schemaFile))).RootElement;
        var schemaProps = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToList();

        var instance = Activator.CreateInstance(type)!;
        var json = JsonDocument.Parse(JsonSerializer.Serialize(instance, type, OodalJson.Options)).RootElement;
        var typeProps = json.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToList();

        Assert.Equal(schemaProps, typeProps);
    }

    [Fact]
    public void FixtureRecords_DeserializeIntoDomainTypes()
    {
        foreach (var name in new[] { "retail-operator-support.json", "hosting-alert.json" })
        {
            var root = Fixture(name);
            Assert.NotNull(root.GetProperty("runRecord").Deserialize<RunRecord>(OodalJson.Options));
            Assert.NotNull(root.GetProperty("decisionDistribution").Deserialize<DecisionDistribution>(OodalJson.Options));
            if (root.GetProperty("outboxDraft").ValueKind != JsonValueKind.Null)
                Assert.NotNull(root.GetProperty("outboxDraft").Deserialize<OutboxDraft>(OodalJson.Options));
            if (root.GetProperty("knowledgeChangeProposal").ValueKind != JsonValueKind.Null)
                Assert.NotNull(root.GetProperty("knowledgeChangeProposal").Deserialize<KnowledgeChangeProposal>(OodalJson.Options));
        }
    }
}
