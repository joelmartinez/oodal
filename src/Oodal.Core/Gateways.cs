namespace Oodal.Core;

// Orient and Learn contracts. Implementations in the prototype are
// deterministic and offline; live models and the Chimpiler kb arrive
// behind these same interfaces at later roadmap stages.

public interface IModelGateway
{
    // Bounded decision call (Intuit): a distribution over exactly the
    // supplied candidates plus UNKNOWN. Implementations must return a
    // distribution that passes DecisionDistribution.ValidateAgainst.
    DecisionDistribution Judge(string runId, Observation observation, IReadOnlyList<Candidate> candidates, DateTimeOffset now);

    // Generative call (Expand): proposes new candidates when recall is
    // thin or UNKNOWN dominates. Proposals re-enter through Judge before
    // any decision uses them; the skeleton's tick does not expand yet.
    IReadOnlyList<Candidate> Expand(Observation observation, IReadOnlyList<Candidate> candidates);
}

public interface IKnowledgeStore
{
    IReadOnlyList<Candidate> Recall(Observation observation, int limit);
    void Propose(KnowledgeChangeProposal proposal);
    void Apply(KnowledgeChangeProposal proposal);
    IReadOnlyList<KnowledgeChangeProposal> PendingProposals { get; }
}

// Scripted deterministic gateway for offline milestones. The script maps
// an observation id to its entries; an unscripted observation gets all
// of its mass on UNKNOWN, which is the honest fake answer, not a guess.
public sealed class FakeModelGateway : IModelGateway
{
    private readonly Dictionary<string, List<DistributionEntry>> _script;

    public FakeModelGateway(Dictionary<string, List<DistributionEntry>>? script = null)
    {
        _script = script ?? new Dictionary<string, List<DistributionEntry>>();
    }

    public static FakeModelGateway FromScriptJson(string json)
    {
        var doc = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<DistributionEntry>>>(json, OodalJson.Options)
                  ?? new Dictionary<string, List<DistributionEntry>>();
        return new FakeModelGateway(doc);
    }

    public DecisionDistribution Judge(string runId, Observation observation, IReadOnlyList<Candidate> candidates, DateTimeOffset now)
    {
        List<DistributionEntry> entries;
        if (_script.TryGetValue(observation.Id, out var scripted))
        {
            entries = scripted.Select(e => new DistributionEntry { CandidateId = e.CandidateId, Probability = e.Probability, Rationale = e.Rationale }).ToList();
        }
        else
        {
            entries = candidates.Select(c => new DistributionEntry
            {
                CandidateId = c.Id,
                Probability = 0.0,
                Rationale = "No scripted distribution for this candidate in the fake gateway.",
            }).ToList();
            entries.Add(new DistributionEntry
            {
                CandidateId = Candidate.UnknownId,
                Probability = 1.0,
                Rationale = "No scripted distribution for this observation; the fake gateway puts all mass on UNKNOWN rather than inventing confidence.",
            });
        }

        var distribution = new DecisionDistribution
        {
            Id = $"dist-{runId}",
            RunId = runId,
            ObservationId = observation.Id,
            Entries = entries,
            Model = new ModelInfo { Gateway = "fake", ModelName = "fake-judge-v1" },
            GeneratedAt = FormatTime(now),
            CandidateSetHash = null,
        };
        distribution.ValidateAgainst(candidates.Select(c => c.Id).ToList());
        return distribution;
    }

    public IReadOnlyList<Candidate> Expand(Observation observation, IReadOnlyList<Candidate> candidates) =>
        Array.Empty<Candidate>();

    public static string FormatTime(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
}

// In-memory knowledge store for the skeleton and tests. Recall is a
// keyword match over seeded candidates: a seed candidate carries match
// terms and is recalled when any term appears in the observation's
// subject, summary, or tags. Propose queues; Apply is the only path
// that marks a proposal accepted into the store's applied list.
public sealed class InMemoryKnowledgeStore : IKnowledgeStore
{
    public sealed class SeedCandidate
    {
        public Candidate Candidate { get; set; } = new();
        public List<string> Match { get; set; } = new();
    }

    private readonly List<SeedCandidate> _seeds = new();
    private readonly List<KnowledgeChangeProposal> _pending = new();
    private readonly List<KnowledgeChangeProposal> _applied = new();

    public IReadOnlyList<KnowledgeChangeProposal> PendingProposals => _pending;
    public IReadOnlyList<KnowledgeChangeProposal> AppliedProposals => _applied;

    // Nodes carried by accepted proposals — the test store's graph
    // content. Recall does not traverse these; the real recall and
    // apply paths live in ChimpilerKbStore (roadmap K1/K2).
    public IReadOnlyList<ProposalNode> AppliedNodes => _applied
        .SelectMany(p => p.ChangeSet)
        .Where(c => c.Node is not null)
        .Select(c => c.Node!)
        .ToList();

    public void Seed(Candidate candidate, params string[] match) =>
        _seeds.Add(new SeedCandidate { Candidate = candidate, Match = match.ToList() });

    public void Seed(SeedCandidate seed) => _seeds.Add(seed);

    public IReadOnlyList<Candidate> Recall(Observation observation, int limit)
    {
        var haystack = $"{observation.Subject} {observation.Summary} {string.Join(' ', observation.Tags)}".ToLowerInvariant();
        return _seeds
            .Where(s => s.Match.Count == 0 || s.Match.Any(m => haystack.Contains(m.ToLowerInvariant())))
            .Select(s => s.Candidate)
            .Take(limit)
            .ToList();
    }

    public void Propose(KnowledgeChangeProposal proposal) => _pending.Add(proposal);

    public void Apply(KnowledgeChangeProposal proposal)
    {
        _pending.Remove(proposal);
        _applied.Add(proposal);
    }
}
