namespace Oodal.Core;

// Manual intake, operator-requested local work orders, and outcome learning.

// P1 — Manual intake. There is no connected inbox: the operator initiates
// every run by handing the loop an item. A handoff is written as one
// folder-inbox file under inbox/handoff/, in the folder adapter's
// format, so the ordinary tick path processes it and the handoff
// itself stays on disk as the intake record. Evidence lines are the
// intake's recorded facts (criterion 3): a check that ran, or
// specifics in the item that separate the candidates.
public static class ManualIntake
{
    public const string InboxName = "handoff";

    public static string BuildFileContent(string subject, string? sender, string kind, IEnumerable<string> evidence, IEnumerable<string> tags, string body, DateTimeOffset now)
    {
        var lines = new List<string>
        {
            $"Subject: {subject}",
            $"From: {sender ?? "human operator"}",
            $"At: {FakeModelGateway.FormatTime(now)}",
            $"Kind: {kind}",
        };
        var tagList = tags.ToList();
        if (tagList.Count > 0) lines.Add($"Tags: {string.Join(", ", tagList)}");
        foreach (var e in evidence) lines.Add($"Evidence: {e}");
        lines.Add("");
        lines.Add(body);
        return string.Join("\n", lines) + "\n";
    }

    public static string FileNameFor(string subject)
    {
        var slug = new string(subject.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        slug = slug.Trim('-');
        if (slug.Length > 60) slug = slug[..60].Trim('-');
        return $"{(slug.Length == 0 ? "handoff" : slug)}.txt";
    }
}

// P2 — Dispatch. Releasing a draft is the operator's act, and the
// only release path that exists: a draft whose executor is the
// granted work-order-draft becomes a work order. Every other
// draft still has no release path — there is no send path in the
// loop, and this service does not create one; it writes a local work
// order file for the operator to review. Nothing picks up or executes it here.
public sealed class DispatchService
{
    private readonly FileStateStore _state;
    private readonly Func<DateTimeOffset> _clock;

    public DispatchService(FileStateStore state, Func<DateTimeOffset>? clock = null)
    {
        _state = state;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public WorkOrder Dispatch(string draftId, string actedBy, string? note)
    {
        var draft = _state.ReadDraft(draftId)
            ?? throw new InvalidOperationException($"No draft '{draftId}' in the outbox.");
        if (draft.Status != "draft")
            throw new InvalidOperationException($"Draft '{draftId}' is already {draft.Status}; only a live draft can be dispatched.");
        if (draft.Executor != "work-order-draft")
            throw new InvalidOperationException($"Draft '{draftId}' names executor '{draft.Executor}'; only executor 'work-order-draft' can become a local work order. Other drafts stay unreleasable — there is no send path.");

        var now = _clock();
        var order = new WorkOrder
        {
            Id = $"wo-{draft.Id}",
            DraftId = draft.Id,
            RunId = draft.RunId,
            ObservationId = draft.ObservationId,
            Title = draft.Title,
            Body = draft.Body,
            Status = "queued",
            CreatedAt = FakeModelGateway.FormatTime(now),
        };
        _state.SaveWorkOrder(order);

        draft.Status = "released";
        draft.Release = new OutboxRelease
        {
            Action = "released",
            ActedBy = actedBy,
            ActedAt = FakeModelGateway.FormatTime(now),
            Note = note ?? $"Dispatched to the operator's local work queue as work order {order.Id}.",
        };
        _state.SaveDraft(draft);
        return order;
    }
}

// P3 — Learn after the outcome. A dispatched run earns its lesson
// only when the work's outcome returns: what was built and whether
// it worked. Recording the outcome closes the work order, attaches
// the outcome to the run record, and queues exactly one knowledge
// proposal carrying the outcome — the proposal a reviewer accepts
// into the knowledge store. No outcome, no proposal: a drafted or
// dispatched run with no returned outcome teaches the loop nothing
// it is allowed to encode.
public static class OutcomeProposer
{
    public const string ProposerId = "outcome-proposer-v1";

    public static KnowledgeChangeProposal ProposeFromOutcome(RunRecord run, WorkOrder order, DateTimeOffset now)
    {
        var outcome = run.Outcome ?? throw new InvalidOperationException($"Run '{run.Id}' has no outcome recorded; Learn fires after the outcome, not before.");
        var nodeId = $"out-{run.Id}";
        var body =
            $"Run {run.Id} drafted '{order.Title}' and the operator dispatched it to the operator's local work queue as work order {order.Id}. " +
            $"The dispatched work's outcome, recorded {outcome.RecordedAt}: verdict {outcome.Verdict} — {outcome.Note} " +
            "This lesson is encoded only now, after the outcome returned; a later run meeting a similar observation should start from what the work actually did and whether it worked.";

        return new KnowledgeChangeProposal
        {
            Id = $"prop-outcome-{run.Id}",
            ProposedAt = FakeModelGateway.FormatTime(now),
            ProposedBy = ProposerId,
            Rationale = $"Dispatched work for run {run.Id} finished with verdict '{outcome.Verdict}'; Phase 4 encodes the lesson at outcome time, not at draft or escalation time.",
            EvidenceRunIds = new List<string> { run.Id },
            ChangeSet = new List<ChangeSetItem>
            {
                new()
                {
                    Op = "add-node",
                    Node = new ProposalNode
                    {
                        Id = nodeId,
                        Type = "outcome",
                        Title = $"Outcome: {order.Title} ({outcome.Verdict})",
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

public sealed class OutcomeService
{
    private readonly FileStateStore _state;
    private readonly Func<DateTimeOffset> _clock;

    public OutcomeService(FileStateStore state, Func<DateTimeOffset>? clock = null)
    {
        _state = state;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    // Records the outcome of a dispatched work order and queues the
    // outcome proposal. Returns both so the CLI can report them.
    public (RunRecord Run, WorkOrder Order, KnowledgeChangeProposal Proposal) RecordOutcome(string workOrderId, string verdict, string note)
    {
        var order = _state.ReadWorkOrder(workOrderId)
            ?? throw new InvalidOperationException($"No work order '{workOrderId}' in the dispatch queue.");
        if (order.Status != "queued")
            throw new InvalidOperationException($"Work order '{workOrderId}' is already {order.Status}; its outcome is recorded once.");

        var now = _clock();
        var run = _state.UpdateRunOutcome(order.RunId, new RunOutcome
        {
            Verdict = verdict,
            Note = note,
            RecordedAt = FakeModelGateway.FormatTime(now),
        });

        order.Status = "completed";
        order.CompletedAt = FakeModelGateway.FormatTime(now);
        order.OutcomeNote = note;
        _state.SaveWorkOrder(order);

        var proposal = OutcomeProposer.ProposeFromOutcome(run, order, now);
        _state.SaveProposal(proposal);
        return (run, order, proposal);
    }
}
