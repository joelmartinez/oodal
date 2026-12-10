namespace Oodal.Core;

// Learn (S2): a simple, honest heuristic proposer. It proposes exactly
// one kind of lesson, and only from escalated runs: the run could not
// resolve its observation, and that experience — what was observed,
// why the loop escalated, what the human was asked for — is worth
// recording so a later similar observation starts from it. Drafted
// runs propose nothing: a routine draft that a human has not yet
// released or judged carries no outcome to learn from yet, and the
// D2 fixtures encode exactly that pairing (Retail draft → no
// proposal; hosting escalation → a queued proposal). When outcome
// recording lands, drafted runs can earn proposals from outcomes.
public static class HeuristicProposer
{
    public const string ProposerId = "heuristic-proposer-v0";

    public static KnowledgeChangeProposal? ProposeFromRun(RunRecord run, Observation? observation, DateTimeOffset now)
    {
        if (run.Decision.Type != "escalate") return null;

        var nodeId = $"exp-{run.Id}";
        var subject = observation?.Subject ?? observation?.Summary ?? run.ObservationId;
        var body =
            $"Observation '{subject}' (run {run.Id}) escalated at policy gate '{run.Decision.PolicyGate}': {run.Decision.Reason} " +
            $"Escalation handed to {(run.Escalation?.HandedTo ?? "the operator")}: {run.Escalation?.Reason ?? "no escalation note recorded."} " +
            "A later run meeting a similar observation should start from this experience — escalate the same way, or use the evidence the escalation asked for if it has since arrived — rather than re-deriving the dead end.";

        return new KnowledgeChangeProposal
        {
            Id = $"prop-{run.Id}",
            ProposedAt = FakeModelGateway.FormatTime(now),
            ProposedBy = ProposerId,
            Rationale = $"Run {run.Id} escalated ({run.Decision.PolicyGate}) instead of drafting; recording the dead end as experience shortens the next similar run and stops the loop re-trying a resolution the evidence cannot support.",
            EvidenceRunIds = new List<string> { run.Id },
            ChangeSet = new List<ChangeSetItem>
            {
                new()
                {
                    Op = "add-node",
                    Node = new ProposalNode
                    {
                        Id = nodeId,
                        Type = "experience",
                        Title = $"Experience: {subject} escalated ({run.Decision.PolicyGate})",
                        Body = body,
                    },
                    Edge = null,
                },
                new()
                {
                    Op = "add-edge",
                    Node = null,
                    Edge = new ProposalEdge { FromNodeId = nodeId, Relation = "evidenced-by", ToNodeId = run.ObservationId },
                },
            },
            Status = "pending",
            Review = null,
        };
    }
}

// Review and outbox operations over local state (S2). These are the
// only paths that change a proposal's or a draft's status, so the CLI
// stays a thin wrapper and the rules are testable here: a proposal can
// be reviewed once, a draft can be discarded once, nothing here sends
// anything, and an accepted proposal applies through its knowledge
// store (the kb store writes its sidecar graph — roadmap K2) with its
// nodes also recorded in the data dir's applied-node list.
public sealed class ReviewService
{
    private readonly FileStateStore _state;
    private readonly Func<DateTimeOffset> _clock;

    public ReviewService(FileStateStore state, Func<DateTimeOffset>? clock = null)
    {
        _state = state;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public KnowledgeChangeProposal Accept(string proposalId, IKnowledgeStore store, string reviewer, string note)
    {
        var proposal = RequirePending(proposalId);
        proposal.Status = "accepted";
        proposal.Review = new ProposalReview
        {
            Decision = "accepted",
            Reviewer = reviewer,
            Note = note,
            ReviewedAt = FakeModelGateway.FormatTime(_clock()),
        };
        // Apply before persisting the accepted state (K2): if the
        // store refuses the change set, the proposal stays pending on
        // disk and the operator can fix and retry, instead of a
        // proposal recorded as accepted but never applied.
        store.Propose(proposal);
        store.Apply(proposal);
        _state.SaveProposal(proposal);
        _state.AppendAppliedNodes(proposal);
        return proposal;
    }

    public KnowledgeChangeProposal Reject(string proposalId, string reviewer, string note)
    {
        var proposal = RequirePending(proposalId);
        proposal.Status = "rejected";
        proposal.Review = new ProposalReview
        {
            Decision = "rejected",
            Reviewer = reviewer,
            Note = note,
            ReviewedAt = FakeModelGateway.FormatTime(_clock()),
        };
        _state.SaveProposal(proposal);
        return proposal;
    }

    private KnowledgeChangeProposal RequirePending(string proposalId)
    {
        var proposal = _state.ReadProposal(proposalId)
            ?? throw new InvalidOperationException($"No proposal '{proposalId}' in the review queue.");
        if (proposal.Status != "pending")
            throw new InvalidOperationException($"Proposal '{proposalId}' is already {proposal.Status}; a proposal is reviewed once.");
        return proposal;
    }
}

public sealed class OutboxService
{
    private readonly FileStateStore _state;
    private readonly Func<DateTimeOffset> _clock;

    public OutboxService(FileStateStore state, Func<DateTimeOffset>? clock = null)
    {
        _state = state;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    // Discard is the only outbox action in the prototype besides
    // listing: drafts are never released or sent by this tool (the
    // release executor is a later, separately gated roadmap item).
    public OutboxDraft Discard(string draftId, string actedBy, string? note)
    {
        var draft = _state.ReadDraft(draftId)
            ?? throw new InvalidOperationException($"No draft '{draftId}' in the outbox.");
        if (draft.Status != "draft")
            throw new InvalidOperationException($"Draft '{draftId}' is already {draft.Status}; only a live draft can be discarded.");
        draft.Status = "discarded";
        draft.Release = new OutboxRelease
        {
            Action = "discarded",
            ActedBy = actedBy,
            ActedAt = FakeModelGateway.FormatTime(_clock()),
            Note = note,
        };
        _state.SaveDraft(draft);
        return draft;
    }
}
