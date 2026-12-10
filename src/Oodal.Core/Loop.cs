namespace Oodal.Core;

public sealed class TickResult
{
    public required RunRecord Run { get; init; }
    public required DecisionDistribution Distribution { get; init; }
    public OutboxDraft? Draft { get; init; }
    public KnowledgeChangeProposal? Proposal { get; init; }
}

// One tick over one observation: Observe (already normalized by the
// adapter) -> Orient (Recall, then Intuit via the gateway) -> Decide
// (policy gates) -> Act (draft-only, or escalate). Explore and Expand
// are recorded honestly in the run record: the skeleton runs neither,
// so both flags stay false until those steps exist.
public sealed class OodalLoop
{
    // Policy thresholds, named so a future gate can review them as
    // policy rather than hunting magic numbers. The policy that sets
    // these numbers — the criteria, the reasons, and the version
    // history — lives in design/DECISION-POLICY.md; change the numbers
    // there first, then here.
    public const double UnknownDominantThreshold = 0.5;
    public const double DraftThreshold = 0.5;
    public const double UnknownMarginThreshold = 0.2;

    // Granted executors only create local drafts. Turning a work-order
    // draft into a local queue record requires an explicit operator command;
    // no executor sends messages or performs the proposed work.
    public static readonly IReadOnlySet<string> GrantedExecutors = new HashSet<string>
    {
        "draft-reply", "draft-task", "draft-ledger", "work-order-draft",
    };

    // The Decide step, pure over (distribution, candidates, observation)
    // so the calibration harness can report the decision a distribution
    // would produce, not only the Judge's top pick. Gate order: the
    // distribution gates first (unknown-dominant, confidence floor,
    // unknown-margin), then, for a candidate that clears them, the
    // Phase 4 gates in DECISION-POLICY order — capability (1), channel
    // (2), evidence (3). A draft decision names the selected candidate;
    // every other decision selects UNKNOWN and escalates.
    public static RunDecision Decide(DecisionDistribution distribution, IReadOnlyList<Candidate> candidates, Observation observation)
    {
        var top = distribution.Top();
        var unknown = distribution.Entries.First(e => e.CandidateId == Candidate.UnknownId);

        RunDecision Escalate(string gate, string reason) => new()
        {
            Type = "escalate",
            SelectedCandidateId = Candidate.UnknownId,
            PolicyGate = gate,
            Reason = reason,
        };

        if (unknown.Probability >= UnknownDominantThreshold)
            return Escalate("unknown-dominant",
                $"UNKNOWN holds {unknown.Probability:0.00} of the distribution; policy forbids drafting from a distribution the loop itself says it cannot resolve.");

        if (top.CandidateId == Candidate.UnknownId || top.Probability < DraftThreshold)
            return Escalate("confidence-threshold",
                $"No candidate clears the draft threshold ({DraftThreshold:0.00}) and UNKNOWN is not dominant; escalate rather than forcing a choice.");

        if (top.Probability - unknown.Probability < UnknownMarginThreshold)
            return Escalate("unknown-margin",
                $"Top candidate at {top.Probability:0.00} clears the draft threshold ({DraftThreshold:0.00}) but leads UNKNOWN at {unknown.Probability:0.00} by only {top.Probability - unknown.Probability:0.00}, under the required margin ({UnknownMarginThreshold:0.00}); a near-tie with UNKNOWN escalates rather than drafts.");

        var selected = candidates.First(c => c.Id == top.CandidateId);

        // Criterion 1 — capability before confidence: no granted
        // executor for the action this diagnosis implies means
        // escalate, whatever the probabilities say.
        if (selected.ProposedAction is null || !GrantedExecutors.Contains(selected.ProposedAction.Executor))
            return Escalate("capability-gate",
                $"Top candidate '{selected.Id}' at {top.Probability:0.00} implies executor '{selected.ProposedAction?.Executor ?? "(none proposed)"}', which the operator has not granted; a confident diagnosis with no granted tool to carry it out escalates with the full record.");

        // Criterion 2 — a channel before a draft: a reply outcome
        // needs a channel that defines one. A monitoring alert has no
        // reply channel at all; its outcome is an escalation.
        if (selected.ProposedAction.Executor == "draft-reply" && observation.Kind == "alert")
            return Escalate("channel-gate",
                $"Top candidate '{selected.Id}' at {top.Probability:0.00} proposes a reply, but this observation arrived as an alert and an alert channel defines no reply outcome; the outcome for an alert is an escalation.");

        // Criterion 3 — evidence before confidence: a bare signal with
        // no recorded evidence (no check result, no candidate-
        // separating specifics from intake) may not support a draft
        // on model confidence alone.
        if (observation.Evidence.Count == 0)
            return Escalate("evidence-gate",
                $"Top candidate '{selected.Id}' at {top.Probability:0.00} clears the numeric gates, but the observation carries no recorded evidence — no discriminating check has run and intake recorded no specifics that separate the candidates; a bare signal escalates for the evidence that would separate them.");

        return new RunDecision
        {
            Type = "draft",
            SelectedCandidateId = selected.Id,
            PolicyGate = "draft-only-prototype",
            Reason = $"Top candidate at {top.Probability:0.00} clears the draft threshold ({DraftThreshold:0.00}), beats UNKNOWN by {top.Probability - unknown.Probability:0.00}, and passes the capability, channel, and evidence gates; the prototype is draft-only, so its proposed action is drafted for approval, never sent.",
        };
    }

    private readonly IKnowledgeStore _store;
    private readonly IModelGateway _gateway;
    private readonly FileStateStore _state;
    private readonly Func<DateTimeOffset> _clock;
    private int _runCounter;

    public OodalLoop(IKnowledgeStore store, IModelGateway gateway, FileStateStore state, Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _gateway = gateway;
        _state = state;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _runCounter = state.ReadRuns().Count;
    }

    public TickResult Tick(Observation observation)
    {
        var now = _clock();
        var stamp = now.UtcDateTime.ToString("yyyy-MM-dd");
        var runId = $"run-{stamp}-{++_runCounter:0000}";
        var started = FakeModelGateway.FormatTime(now);

        var candidates = _store.Recall(observation, limit: 20);
        var distribution = _gateway.Judge(runId, observation, candidates, now);
        distribution.ValidateAgainst(candidates.Select(c => c.Id).ToList());
        // Token/cost logging (roadmap M1): a live gateway reports the
        // billable calls it made; the run record carries them so the
        // ledger can price the loop's operation. Offline gateways
        // report nothing and the field stays null.
        var usage = (_gateway as IModelUsageLog)?.DrainUsage();
        var modelUsage = usage is { Count: > 0 } ? usage.ToList() : null;

        var decision = Decide(distribution, candidates, observation);
        OutboxDraft? draft = null;
        RunAction? action = null;
        RunEscalation? escalation = null;

        if (decision.Type == "draft")
        {
            var selected = candidates.First(c => c.Id == decision.SelectedCandidateId);
            draft = new OutboxDraft
            {
                Id = $"draft-{runId}",
                RunId = runId,
                ObservationId = observation.Id,
                SelectedCandidateId = selected.Id,
                Kind = selected.ProposedAction!.Executor switch
                {
                    "draft-reply" => "reply",
                    "draft-task" => "task",
                    "draft-ledger" => "ledger-entry",
                    "work-order-draft" => "task",
                    _ => "other",
                },
                Executor = selected.ProposedAction.Executor,
                Title = $"{selected.Title}: {selected.ProposedAction.Summary}",
                Body = selected.ProposedAction.Summary,
                Recipient = observation.Sender,
                Status = "draft",
                RequiresApproval = true,
                Release = null,
                CreatedAt = FakeModelGateway.FormatTime(now),
            };
            _state.SaveDraft(draft);
            action = new RunAction
            {
                Executor = selected.ProposedAction.Executor,
                OutboxDraftId = draft.Id,
                Summary = $"Drafted '{selected.Title}' into the outbox for operator release.",
            };
            observation.Status = "processed";
        }
        else
        {
            escalation = new RunEscalation
            {
                Reason = decision.PolicyGate switch
                {
                    "unknown-dominant" => "UNKNOWN is dominant; a human needs evidence this observation does not carry before any action is drafted.",
                    "unknown-margin" => "Top candidate is within the UNKNOWN margin; a human decides whether the evidence separates the candidates.",
                    "capability-gate" => "No granted executor can carry out the implied action; a human takes the diagnosis and the full record.",
                    "channel-gate" => "The intake channel defines no outcome of the proposed kind; a human takes it from here.",
                    "evidence-gate" => "The observation is a bare signal; a human gathers the breakdown or check result that separates the candidates.",
                    _ => "Top candidate is below the draft threshold; a human decides whether the evidence is enough.",
                },
                HandedTo = "human operator",
            };
            observation.Status = "escalated";
        }

        var record = new RunRecord
        {
            Id = runId,
            ObservationId = observation.Id,
            StartedAt = started,
            FinishedAt = FakeModelGateway.FormatTime(now),
            CandidateIds = candidates.Select(c => c.Id).ToList(),
            DistributionId = distribution.Id,
            ModelUsage = modelUsage,
            Decision = decision,
            Orient = new RunOrient { RecalledCandidateCount = candidates.Count, Explored = false, Expanded = false },
            Action = action,
            Escalation = escalation,
            Outcome = null,
        };
        _state.AppendRun(record, distribution);

        // Learn: the heuristic proposer queues a proposal from an
        // escalated run (and only from one — see HeuristicProposer).
        // Queuing changes nothing in the knowledge store; a reviewer
        // accepting the proposal is the only path that applies it.
        // Drafted runs queue nothing here: for the dispatched path,
        // Learn fires when the outcome returns (Phase 4, P3).
        var proposal = HeuristicProposer.ProposeFromRun(record, observation, now);
        if (proposal is not null) _state.SaveProposal(proposal);

        return new TickResult { Run = record, Distribution = distribution, Draft = draft, Proposal = proposal };
    }
}
