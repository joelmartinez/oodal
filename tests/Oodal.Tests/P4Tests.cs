using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

// Phase 4 : the Decide gates for criteria 1–3 of
// design/DECISION-POLICY.md, manual handoff intake (P1), local work-order
// drafting dispatch as the first granted executor (P2), and Learn
// that fires only after the dispatched work's outcome returns (P3).
public class P4Tests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 25, 22, 0, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static TickResult TickWith(string executor, string kind, List<string> evidence, double top = 0.60, double unknown = 0.15)
    {
        var stateDir = TempDir();
        var candidates = new List<Candidate>
        {
            new()
            {
                Id = "cand-a", Title = "A", Description = "First candidate.", Origin = "recall",
                ProposedAction = new ProposedAction { Executor = executor, Summary = "Do the thing for A." },
            },
            new() { Id = "cand-b", Title = "B", Description = "Second candidate.", Origin = "recall" },
        };
        var observation = new Observation
        {
            Id = "obs-p4", Kind = kind, Summary = "Phase 4 probe.", ReceivedAt = "2026-11-25T22:00:00Z",
            RawPayloadRef = "inbox/handoff/probe.txt", Evidence = evidence,
        };
        var script = new Dictionary<string, List<DistributionEntry>>
        {
            [observation.Id] = new()
            {
                new() { CandidateId = "cand-a", Probability = top, Rationale = "r" },
                new() { CandidateId = "cand-b", Probability = 1.0 - top - unknown, Rationale = "r" },
                new() { CandidateId = Candidate.UnknownId, Probability = unknown, Rationale = "r" },
            },
        };
        var store = new InMemoryKnowledgeStore();
        foreach (var c in candidates) store.Seed(c);
        var loop = new OodalLoop(store, new FakeModelGateway(script), new FileStateStore(stateDir), () => FixedNow);
        return loop.Tick(observation);
    }

    [Fact]
    public void EvidenceGate_BareSignal_EscalatesEvenWhenConfident()
    {
        // The disk-alert shape: a named cause clears floor and margin,
        // but the observation records no evidence at all.
        var result = TickWith("draft-task", "alert", new List<string>());

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("evidence-gate", result.Run.Decision.PolicyGate);
        Assert.Null(result.Draft);
    }

    [Fact]
    public void EvidenceGate_WithRecordedEvidence_Drafts()
    {
        var result = TickWith("draft-task", "alert", new List<string> { "Directory size breakdown: logs 41 GB of 46 GB used." });

        Assert.Equal("draft", result.Run.Decision.Type);
        Assert.NotNull(result.Draft);
    }

    [Fact]
    public void CapabilityGate_UngrantedExecutor_EscalatesEvenWhenConfident()
    {
        // A confident "truncate the logs" diagnosis with no granted
        // truncate tool: capability before confidence.
        var result = TickWith("truncate-logs", "alert", new List<string> { "Directory size breakdown recorded." });

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("capability-gate", result.Run.Decision.PolicyGate);
        Assert.Null(result.Draft);
    }

    [Fact]
    public void ChannelGate_ReplyProposedForAnAlert_Escalates()
    {
        var result = TickWith("draft-reply", "alert", new List<string> { "Specifics recorded at intake." });

        Assert.Equal("escalate", result.Run.Decision.Type);
        Assert.Equal("channel-gate", result.Run.Decision.PolicyGate);
        Assert.Null(result.Draft);
    }

    [Fact]
    public void WorkOrderDraft_IsAGrantedExecutor_AndDrafts()
    {
        var result = TickWith("work-order-draft", "manual", new List<string> { "Synthetic probe: a bare disk alert must escalate regardless of model confidence." });

        Assert.Equal("draft", result.Run.Decision.Type);
        Assert.NotNull(result.Draft);
        Assert.Equal("work-order-draft", result.Draft!.Executor);
        Assert.Equal("task", result.Draft.Kind);
    }

    [Fact]
    public void ManualIntake_FileParsesBackWithEvidence()
    {
        var root = TempDir();
        var dir = Path.Combine(root, ManualIntake.InboxName);
        Directory.CreateDirectory(dir);
        var content = ManualIntake.BuildFileContent(
            "Disk alert drafts instead of escalating", "human operator", "alert",
            new[] { "Synthetic probe: the Judge supplied a cause without any directory-size evidence." },
            new[] { "oodal", "calibration" },
            "Handing the loop its own calibration failure.", FixedNow);
        File.WriteAllText(Path.Combine(dir, ManualIntake.FileNameFor("Disk alert drafts instead of escalating")), content);

        var item = Assert.Single(new FolderInboxAdapter(root).Scan(ManualIntake.InboxName));
        Assert.Equal("alert", item.Kind);
        Assert.Single(item.Evidence);
        Assert.Contains("calibration", item.Tags);
        Assert.Contains("calibration failure", item.Summary);
    }

    private static (FileStateStore State, string DraftId, string RunId) DraftedDispatchRun(string stateDir)
    {
        var candidates = new List<Candidate>
        {
            new()
            {
                Id = "cand-fix", Title = "Build the evidence gate", Description = "Decide must escalate bare signals.", Origin = "recall",
                ProposedAction = new ProposedAction { Executor = "work-order-draft", Summary = "Implement the criterion-3 evidence gate in Decide." },
            },
            new() { Id = "cand-other", Title = "Other", Description = "Another candidate.", Origin = "recall" },
        };
        var observation = new Observation
        {
            Id = "obs-dispatch", Kind = "manual", Summary = "The loop drafts on bare signals.", ReceivedAt = "2026-11-25T22:00:00Z",
            RawPayloadRef = "inbox/handoff/dispatch.txt",
            Evidence = new List<string> { "Synthetic probe: a named cause has probability 0.60 without disk-size evidence." },
        };
        var script = new Dictionary<string, List<DistributionEntry>>
        {
            [observation.Id] = new()
            {
                new() { CandidateId = "cand-fix", Probability = 0.60, Rationale = "r" },
                new() { CandidateId = "cand-other", Probability = 0.25, Rationale = "r" },
                new() { CandidateId = Candidate.UnknownId, Probability = 0.15, Rationale = "r" },
            },
        };
        var store = new InMemoryKnowledgeStore();
        foreach (var c in candidates) store.Seed(c);
        var state = new FileStateStore(stateDir);
        var loop = new OodalLoop(store, new FakeModelGateway(script), state, () => FixedNow);
        var result = loop.Tick(observation);
        Assert.NotNull(result.Draft);
        // A drafted run queues NO proposal at tick time: Learn for the
        // dispatched path waits for the outcome (P3).
        Assert.Empty(state.ReadProposals());
        return (state, result.Draft!.Id, result.Run.Id);
    }

    [Fact]
    public void Dispatch_CreatesWorkOrder_AndReleasesTheDraft_Once()
    {
        var stateDir = TempDir();
        var (state, draftId, _) = DraftedDispatchRun(stateDir);

        var order = new DispatchService(state, () => FixedNow).Dispatch(draftId, "human operator", null);

        Assert.Equal("queued", order.Status);
        Assert.Equal(draftId, order.DraftId);
        Assert.Equal("released", state.ReadDraft(draftId)!.Status);
        Assert.Single(state.ReadWorkOrders());
        Assert.Throws<InvalidOperationException>(() => new DispatchService(state, () => FixedNow).Dispatch(draftId, "human operator", null));
    }

    [Fact]
    public void Dispatch_RefusesNonDispatchDrafts_NoSendPath()
    {
        var stateDir = TempDir();
        var state = new FileStateStore(stateDir);
        state.SaveDraft(new OutboxDraft
        {
            Id = "draft-reply-1", RunId = "run-x", ObservationId = "obs-x", SelectedCandidateId = "cand-a",
            Kind = "reply", Executor = "draft-reply", Title = "A reply", Body = "Body", Status = "draft",
            RequiresApproval = true, CreatedAt = "2026-11-25T22:00:00Z",
        });

        Assert.Throws<InvalidOperationException>(() => new DispatchService(state, () => FixedNow).Dispatch("draft-reply-1", "human operator", null));
        Assert.Equal("draft", state.ReadDraft("draft-reply-1")!.Status);
        Assert.Empty(state.ReadWorkOrders());
    }

    [Fact]
    public void Outcome_ClosesTheWorkOrder_AndOnlyThenQueuesTheLesson()
    {
        var stateDir = TempDir();
        var (state, draftId, runId) = DraftedDispatchRun(stateDir);
        var order = new DispatchService(state, () => FixedNow).Dispatch(draftId, "human operator", null);
        Assert.Empty(state.ReadProposals());

        var (run, closed, proposal) = new OutcomeService(state, () => FixedNow)
            .RecordOutcome(order.Id, "correct", "The evidence gate was built; the calibration re-run escalates the disk-alert case.");

        Assert.Equal("completed", closed.Status);
        Assert.Equal("correct", run.Outcome!.Verdict);
        Assert.Equal(runId, run.Id);
        var queued = Assert.Single(state.ReadProposals());
        Assert.Equal(proposal.Id, queued.Id);
        Assert.Equal("outcome", queued.ChangeSet[0].Node!.Type);
        Assert.Contains("evidence gate was built", queued.ChangeSet[0].Node!.Body);
        // And the outcome survives the ledger round-trip.
        Assert.Equal("correct", Assert.Single(new FileStateStore(stateDir).ReadRuns()).Outcome!.Verdict);
        // An outcome is recorded once.
        Assert.Throws<InvalidOperationException>(() => new OutcomeService(state, () => FixedNow).RecordOutcome(order.Id, "correct", "Again."));
    }

    [Fact]
    public void Calibration_ReportsTheDecisionNotOnlyTheTopPick()
    {
        // The hosting fixture's scripted distribution is UNKNOWN-
        // dominant; a confident named-cause distribution over the
        // same bare-signal observation must report an evidence-gate
        // escalation as its decision.
        var fixturePath = Path.Combine(RepoRoot(), "design", "fixtures", "hosting-alert.json");
        var c = CalibrationCase.FromFixtureJson("hosting-alert", File.ReadAllText(fixturePath))!;
        var script = new Dictionary<string, List<DistributionEntry>>
        {
            [c.Observation.Id] = new()
            {
                new() { CandidateId = "cand-log-growth", Probability = 0.50, Rationale = "r" },
                new() { CandidateId = "cand-snapshot-accumulation", Probability = 0.35, Rationale = "r" },
                new() { CandidateId = Candidate.UnknownId, Probability = 0.15, Rationale = "r" },
            },
        };
        var report = CalibrationHarness.Run(new FakeModelGateway(script), new[] { c }, repeats: 1, () => FixedNow);

        var runResult = Assert.Single(report.Runs);
        Assert.Equal("cand-log-growth", runResult.ActualTopCandidateId);
        Assert.Equal("escalate", runResult.DecisionType);
        Assert.Equal("evidence-gate", runResult.PolicyGate);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(P4Tests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oodal.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found above the test assembly.");
    }
}
