using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

public class S2Tests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 7, 14, 0, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static RunRecord EscalatedRun() => new()
    {
        Id = "run-2026-11-07-0099",
        ObservationId = "obs-test-0099",
        StartedAt = "2026-11-07T13:00:00Z",
        FinishedAt = "2026-11-07T13:00:05Z",
        CandidateIds = new List<string> { "cand-a" },
        DistributionId = "dist-run-2026-11-07-0099",
        Decision = new RunDecision
        {
            Type = "escalate",
            SelectedCandidateId = Candidate.UnknownId,
            PolicyGate = "unknown-dominant",
            Reason = "UNKNOWN holds 0.80 of the distribution.",
        },
        Escalation = new RunEscalation { Reason = "Need evidence the observation does not carry.", HandedTo = "human operator" },
    };

    [Fact]
    public void Proposer_FromEscalatedRun_QueuesExperienceProposal()
    {
        var observation = new Observation { Id = "obs-test-0099", Subject = "Disk usage 92%", Summary = "Bare percentage, no breakdown.", ReceivedAt = "2026-11-07T13:00:00Z", RawPayloadRef = "inbox/hosting/x.txt" };

        var proposal = HeuristicProposer.ProposeFromRun(EscalatedRun(), observation, FixedNow);

        Assert.NotNull(proposal);
        Assert.Equal("prop-run-2026-11-07-0099", proposal!.Id);
        Assert.Equal("pending", proposal.Status);
        Assert.Equal(HeuristicProposer.ProposerId, proposal.ProposedBy);
        Assert.Equal(new[] { "run-2026-11-07-0099" }, proposal.EvidenceRunIds);
        var node = Assert.Single(proposal.ChangeSet, c => c.Op == "add-node").Node;
        Assert.NotNull(node);
        Assert.Equal("experience", node!.Type);
        Assert.Equal("exp-run-2026-11-07-0099", node.Id);
        var edge = Assert.Single(proposal.ChangeSet, c => c.Op == "add-edge").Edge;
        Assert.NotNull(edge);
        Assert.Equal("obs-test-0099", edge!.ToNodeId);
    }

    [Fact]
    public void Proposer_FromDraftedRun_ProposesNothing()
    {
        var run = EscalatedRun();
        run.Decision = new RunDecision { Type = "draft", SelectedCandidateId = "cand-a", PolicyGate = "draft-only-prototype", Reason = "Drafted." };
        run.Escalation = null;

        Assert.Null(HeuristicProposer.ProposeFromRun(run, observation: null, FixedNow));
    }

    [Fact]
    public void Tick_EscalatedFixture_QueuesProposal_DraftedFixture_QueuesNone()
    {
        // Hosting (escalates): a proposal lands in review/ on disk.
        var hostingDir = TempDir();
        var hostingState = new FileStateStore(hostingDir);
        var store = new InMemoryKnowledgeStore();
        store.Seed(new Candidate { Id = "cand-log-growth", Title = "Log growth", Description = "d", Origin = "recall" });
        var loop = new OodalLoop(store, new FakeModelGateway(), hostingState, () => FixedNow);
        var result = loop.Tick(new Observation { Id = "obs-h", Summary = "Disk full.", ReceivedAt = "2026-11-07T13:00:00Z", RawPayloadRef = "inbox/hosting/a.txt" });

        Assert.NotNull(result.Proposal);
        var queued = Assert.Single(new FileStateStore(hostingDir).ReadProposals());
        Assert.Equal(result.Proposal!.Id, queued.Id);
        Assert.Equal("pending", queued.Status);
    }

    [Fact]
    public void Review_Accept_AppliesNodesToTestStore_AndPersistsAcceptedState()
    {
        var dir = TempDir();
        var state = new FileStateStore(dir);
        var proposal = HeuristicProposer.ProposeFromRun(EscalatedRun(), observation: null, FixedNow)!;
        state.SaveProposal(proposal);
        var store = new InMemoryKnowledgeStore();
        var review = new ReviewService(state, () => FixedNow);

        var accepted = review.Accept(proposal.Id, store, "human operator", "Lesson checks out.");

        Assert.Equal("accepted", accepted.Status);
        Assert.Equal("accepted", accepted.Review!.Decision);
        var node = Assert.Single(store.AppliedNodes);
        Assert.Equal("exp-run-2026-11-07-0099", node.Id);
        Assert.Single(store.AppliedProposals);
        Assert.Empty(store.PendingProposals);

        // Persisted: a fresh state reader sees the accepted proposal and the applied node.
        var reread = new FileStateStore(dir);
        Assert.Equal("accepted", reread.ReadProposal(proposal.Id)!.Status);
        Assert.Single(reread.ReadAppliedNodes());

        // A proposal is reviewed once.
        Assert.Throws<InvalidOperationException>(() => review.Accept(proposal.Id, store, "human operator", "Again."));
    }

    [Fact]
    public void Review_Reject_KeepsProposalWithReason_AndAppliesNothing()
    {
        var dir = TempDir();
        var state = new FileStateStore(dir);
        var proposal = HeuristicProposer.ProposeFromRun(EscalatedRun(), observation: null, FixedNow)!;
        state.SaveProposal(proposal);
        var review = new ReviewService(state, () => FixedNow);

        var rejected = review.Reject(proposal.Id, "human operator", "Too specific to one alert.");

        Assert.Equal("rejected", rejected.Status);
        Assert.Equal("Too specific to one alert.", rejected.Review!.Note);
        Assert.Equal("rejected", new FileStateStore(dir).ReadProposal(proposal.Id)!.Status);
        Assert.Empty(new FileStateStore(dir).ReadAppliedNodes());
    }

    [Fact]
    public void Outbox_Discard_MarksDraftDiscardedWithReleaseRecord_Once()
    {
        var dir = TempDir();
        var state = new FileStateStore(dir);
        state.SaveDraft(new OutboxDraft
        {
            Id = "draft-run-1",
            RunId = "run-1",
            ObservationId = "obs-1",
            SelectedCandidateId = "cand-a",
            Kind = "reply",
            Executor = "draft-reply",
            Title = "Reply",
            Body = "Body",
            Status = "draft",
            RequiresApproval = true,
            CreatedAt = "2026-11-07T13:00:00Z",
        });
        var outbox = new OutboxService(state, () => FixedNow);

        var discarded = outbox.Discard("draft-run-1", "human operator", "Superseded.");

        Assert.Equal("discarded", discarded.Status);
        Assert.Equal("discarded", discarded.Release!.Action);
        Assert.Equal("Superseded.", discarded.Release.Note);
        Assert.Equal("discarded", new FileStateStore(dir).ReadDraft("draft-run-1")!.Status);
        Assert.Throws<InvalidOperationException>(() => outbox.Discard("draft-run-1", "human operator", null));
        Assert.Throws<InvalidOperationException>(() => outbox.Discard("draft-missing", "human operator", null));
    }
}
