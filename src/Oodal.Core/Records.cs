using System.Text.Json;
using System.Text.Json.Serialization;

namespace Oodal.Core;

// Domain records implementing the D2 JSON Schemas in design/schemas/.
// Property names serialize camelCase to match the schemas exactly; the
// schemas remain the contract and tests replay the D2 fixtures through
// these types. Enum-like fields are strings validated against the schema
// vocabularies in code, because several schema values are hyphenated.

public static class OodalJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

public sealed class ObservationSource
{
    public string Adapter { get; set; } = "";
    public string Inbox { get; set; } = "";
    public string? ExternalId { get; set; }
}

public sealed class Observation
{
    public string Id { get; set; } = "";
    public ObservationSource Source { get; set; } = new();
    public string Kind { get; set; } = "other"; // message | alert | file-drop | manual | other
    public string? OccurredAt { get; set; }
    public string ReceivedAt { get; set; } = "";
    public string? Sender { get; set; }
    public string? Subject { get; set; }
    public string Summary { get; set; } = "";
    public string RawPayloadRef { get; set; } = "";
    public string Status { get; set; } = "pending"; // pending | processed | escalated | discarded
    public List<string> Tags { get; set; } = new();
    // Facts established at intake (Phase 4, DECISION-POLICY criterion 3):
    // results of checks that ran, or specifics in the item itself that
    // separate the candidates. Empty means a bare signal — the Decide
    // evidence gate escalates a bare signal instead of drafting on
    // model confidence alone.
    public List<string> Evidence { get; set; } = new();
}

public sealed class DiscriminatingCheck
{
    public string Check { get; set; } = "";
    public string? SupportsIf { get; set; }
    public string? WouldRefuteIf { get; set; }
}

public sealed class ProposedAction
{
    public string Executor { get; set; } = "";
    public string Summary { get; set; } = "";
}

public sealed class Candidate
{
    public const string UnknownId = "UNKNOWN";

    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Origin { get; set; } = "recall"; // recall | expand | human
    public List<string> KnowledgeNodeIds { get; set; } = new();
    public List<string> EvidenceFor { get; set; } = new();
    public List<string> EvidenceAgainst { get; set; } = new();
    public List<DiscriminatingCheck> DiscriminatingChecks { get; set; } = new();
    public ProposedAction? ProposedAction { get; set; }
}

public sealed class DistributionEntry
{
    public string CandidateId { get; set; } = "";
    public double Probability { get; set; }
    public string Rationale { get; set; } = "";
}

public sealed class ModelInfo
{
    public string Gateway { get; set; } = "fake"; // fake | openai
    public string ModelName { get; set; } = "fake-judge-v1";
}

public sealed class DecisionDistribution
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public string ObservationId { get; set; } = "";
    public List<DistributionEntry> Entries { get; set; } = new();
    public ModelInfo Model { get; set; } = new();
    public string GeneratedAt { get; set; } = "";
    public string? CandidateSetHash { get; set; }

    // Invariants from design/schemas/NOTES.md that JSON Schema cannot
    // express: exactly one entry per supplied candidate plus exactly one
    // UNKNOWN entry, no unsupplied candidates, probabilities sum to 1.0.
    public void ValidateAgainst(IReadOnlyList<string> candidateIds)
    {
        var expected = candidateIds.Append(Candidate.UnknownId).ToList();
        var actual = Entries.Select(e => e.CandidateId).ToList();
        if (actual.Count != expected.Count || expected.Any(id => actual.Count(a => a == id) != 1))
            throw new InvalidOperationException(
                $"Distribution for run {RunId} must carry exactly one entry per candidate plus UNKNOWN; expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
        var sum = Entries.Sum(e => e.Probability);
        if (Math.Abs(sum - 1.0) > 1e-6)
            throw new InvalidOperationException($"Distribution for run {RunId} probabilities sum to {sum}, not 1.0.");
        if (Entries.Any(e => e.Probability < 0.0 || e.Probability > 1.0))
            throw new InvalidOperationException($"Distribution for run {RunId} has a probability outside [0, 1].");
    }

    public DistributionEntry Top() => Entries.OrderByDescending(e => e.Probability).First();
}

public sealed class RunDecision
{
    public string Type { get; set; } = "escalate"; // act | draft | escalate
    public string SelectedCandidateId { get; set; } = Candidate.UnknownId;
    public string PolicyGate { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class RunOrient
{
    public int RecalledCandidateCount { get; set; }
    public bool Explored { get; set; }
    public bool Expanded { get; set; }
}

public sealed class RunAction
{
    public string Executor { get; set; } = "";
    public string? OutboxDraftId { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class RunEscalation
{
    public string Reason { get; set; } = "";
    public string HandedTo { get; set; } = "";
}

public sealed class RunOutcome
{
    public string Verdict { get; set; } = ""; // correct | wrong-candidate | unknown-was-right | no-outcome
    public string Note { get; set; } = "";
    public string RecordedAt { get; set; } = "";
}

// One live-model call's token and cost accounting, logged on the run
// record (roadmap M1). EstimatedCostUsd is null when the operator's
// configuration carries no price for the model; tokens always come
// from the provider's own usage report, never estimated locally.
public sealed class ModelCallUsage
{
    public string Gateway { get; set; } = ""; // fake | openai
    public string ModelName { get; set; } = "";
    public string CallKind { get; set; } = ""; // judge | expand
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public double? EstimatedCostUsd { get; set; }
}

public sealed class RunRecord
{
    public string Id { get; set; } = "";
    public string ObservationId { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string? FinishedAt { get; set; }
    public List<string> CandidateIds { get; set; } = new();
    public string? DistributionId { get; set; }
    public List<ModelCallUsage>? ModelUsage { get; set; }
    public RunDecision Decision { get; set; } = new();
    public RunOrient Orient { get; set; } = new();
    public RunAction? Action { get; set; }
    public RunEscalation? Escalation { get; set; }
    public RunOutcome? Outcome { get; set; }
}

public sealed class OutboxRelease
{
    public string Action { get; set; } = ""; // released | discarded
    public string ActedBy { get; set; } = "";
    public string ActedAt { get; set; } = "";
    public string? Note { get; set; }
}

public sealed class OutboxDraft
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public string ObservationId { get; set; } = "";
    public string SelectedCandidateId { get; set; } = "";
    public string Kind { get; set; } = "other"; // reply | task | ledger-entry | note | other
    public string Executor { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Recipient { get; set; }
    public string Status { get; set; } = "draft"; // draft | released | discarded
    public bool RequiresApproval { get; set; } = true; // pinned true in the prototype schema
    public OutboxRelease? Release { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class ProposalNode
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = ""; // concept | hypothesis | observation | action | experience | outcome | capability | goal | policy
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
}

public sealed class ProposalEdge
{
    public string FromNodeId { get; set; } = "";
    public string ToNodeId { get; set; } = "";
    public string Relation { get; set; } = "";
}

public sealed class ChangeSetItem
{
    public string Op { get; set; } = ""; // add-node | update-node | add-edge
    public ProposalNode? Node { get; set; }
    public ProposalEdge? Edge { get; set; }
}

public sealed class ProposalReview
{
    public string Decision { get; set; } = ""; // accepted | rejected
    public string Reviewer { get; set; } = "";
    public string Note { get; set; } = "";
    public string ReviewedAt { get; set; } = "";
}

public sealed class KnowledgeChangeProposal
{
    public string Id { get; set; } = "";
    public string ProposedAt { get; set; } = "";
    public string ProposedBy { get; set; } = "";
    public string Rationale { get; set; } = "";
    public List<string> EvidenceRunIds { get; set; } = new();
    public List<ChangeSetItem> ChangeSet { get; set; } = new();
    public string Status { get; set; } = "pending"; // pending | accepted | rejected
    public ProposalReview? Review { get; set; }
}

// Local work-order record created only by an explicit operator command.
// This record does not execute work or connect to an external queue.
public sealed class WorkOrder
{
    public string Id { get; set; } = "";
    public string DraftId { get; set; } = "";
    public string RunId { get; set; } = "";
    public string ObservationId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Status { get; set; } = "queued"; // queued | completed
    public string CreatedAt { get; set; } = "";
    public string? CompletedAt { get; set; }
    public string? OutcomeNote { get; set; }
}
