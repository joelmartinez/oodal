using System.Text.Json;

namespace Oodal.Core;

// Local file state: runs/ holds the JSONL run ledger plus one JSON file
// per distribution, outbox/ holds one JSON file per draft. Nothing here
// sends or mutates anything external; drafts are files until S2's outbox
// CLI lets an operator act on them.
public sealed class FileStateStore
{
    public string Root { get; }

    public FileStateStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(Path.Combine(root, "runs"));
        Directory.CreateDirectory(Path.Combine(root, "outbox"));
        Directory.CreateDirectory(Path.Combine(root, "review"));
        Directory.CreateDirectory(Path.Combine(root, "workorders"));
    }

    public string LedgerPath => Path.Combine(Root, "runs", "ledger.jsonl");

    public void AppendRun(RunRecord record, DecisionDistribution distribution)
    {
        var distPath = Path.Combine(Root, "runs", $"{distribution.Id}.json");
        File.WriteAllText(distPath, JsonSerializer.Serialize(distribution, OodalJson.Options));
        File.AppendAllText(LedgerPath, JsonSerializer.Serialize(record, OodalJson.Compact) + "\n");
    }

    public void SaveDraft(OutboxDraft draft)
    {
        var path = Path.Combine(Root, "outbox", $"{draft.Id}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(draft, OodalJson.Options));
    }

    public IReadOnlyList<RunRecord> ReadRuns()
    {
        if (!File.Exists(LedgerPath)) return Array.Empty<RunRecord>();
        return File.ReadLines(LedgerPath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonSerializer.Deserialize<RunRecord>(l, OodalJson.Options)!)
            .ToList();
    }

    public IReadOnlyList<OutboxDraft> ReadDrafts() =>
        Directory.GetFiles(Path.Combine(Root, "outbox"), "*.json")
            .Select(p => JsonSerializer.Deserialize<OutboxDraft>(File.ReadAllText(p), OodalJson.Options)!)
            .OrderBy(d => d.Id)
            .ToList();

    public OutboxDraft? ReadDraft(string draftId)
    {
        var path = Path.Combine(Root, "outbox", $"{draftId}.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<OutboxDraft>(File.ReadAllText(path), OodalJson.Options)
            : null;
    }

    // Review queue: one JSON file per proposal under review/. Status
    // changes rewrite the proposal's own file, so the queue on disk is
    // always the queue an operator (or the next CLI call) sees.
    public void SaveProposal(KnowledgeChangeProposal proposal)
    {
        var path = Path.Combine(Root, "review", $"{proposal.Id}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(proposal, OodalJson.Options));
    }

    public IReadOnlyList<KnowledgeChangeProposal> ReadProposals() =>
        Directory.GetFiles(Path.Combine(Root, "review"), "*.json")
            .Select(p => JsonSerializer.Deserialize<KnowledgeChangeProposal>(File.ReadAllText(p), OodalJson.Options)!)
            .OrderBy(p => p.Id)
            .ToList();

    public KnowledgeChangeProposal? ReadProposal(string proposalId)
    {
        var path = Path.Combine(Root, "review", $"{proposalId}.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<KnowledgeChangeProposal>(File.ReadAllText(path), OodalJson.Options)
            : null;
    }

    // Applied-node record for accepted learning: the nodes of accepted
    // proposals, appended to knowledge-applied.json in the data dir.
    // For the in-memory store this file is the applied store; for the
    // kb store it is the data-dir record alongside the sidecar graph
    // the adapter applies into and merges at recall (roadmap K2).
    // Work orders (Phase 4, P2): one JSON file per order under
    // workorders/, written when a work-order-draft draft is
    // released and updated when its outcome returns (P3).
    public void SaveWorkOrder(WorkOrder order)
    {
        var path = Path.Combine(Root, "workorders", $"{order.Id}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(order, OodalJson.Options));
    }

    public IReadOnlyList<WorkOrder> ReadWorkOrders() =>
        Directory.GetFiles(Path.Combine(Root, "workorders"), "*.json")
            .Select(p => JsonSerializer.Deserialize<WorkOrder>(File.ReadAllText(p), OodalJson.Options)!)
            .OrderBy(o => o.Id)
            .ToList();

    public WorkOrder? ReadWorkOrder(string orderId)
    {
        var path = Path.Combine(Root, "workorders", $"{orderId}.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<WorkOrder>(File.ReadAllText(path), OodalJson.Options)
            : null;
    }

    // Outcome recording (Phase 4, P3): the ledger is append-only for
    // runs, so an outcome lands by rewriting that run's one ledger
    // line with the outcome attached — the run's history (decision,
    // distribution, action) is carried over unchanged.
    public RunRecord UpdateRunOutcome(string runId, RunOutcome outcome)
    {
        var runs = ReadRuns().ToList();
        var run = runs.FirstOrDefault(r => r.Id == runId)
            ?? throw new InvalidOperationException($"No run '{runId}' in the ledger.");
        if (run.Outcome is not null)
            throw new InvalidOperationException($"Run '{runId}' already has an outcome recorded; an outcome is recorded once.");
        run.Outcome = outcome;
        File.WriteAllLines(LedgerPath, runs.Select(r => JsonSerializer.Serialize(r, OodalJson.Compact)));
        return run;
    }

    public string AppliedNodesPath => Path.Combine(Root, "knowledge-applied.json");

    public void AppendAppliedNodes(KnowledgeChangeProposal proposal)
    {
        var nodes = ReadAppliedNodes().ToList();
        foreach (var node in proposal.ChangeSet.Where(c => c.Node is not null).Select(c => c.Node!))
        {
            if (nodes.All(n => n.Id != node.Id)) nodes.Add(node);
        }
        File.WriteAllText(AppliedNodesPath, JsonSerializer.Serialize(nodes, OodalJson.Options));
    }

    public IReadOnlyList<ProposalNode> ReadAppliedNodes() =>
        File.Exists(AppliedNodesPath)
            ? JsonSerializer.Deserialize<List<ProposalNode>>(File.ReadAllText(AppliedNodesPath), OodalJson.Options) ?? new List<ProposalNode>()
            : Array.Empty<ProposalNode>();
}

// Folder inbox adapter: each .txt file in <inboxRoot>/<inboxName>/ is one
// item. File format: optional header lines (Subject:, From:, At:, Kind:,
// Tags:) followed by a blank line, then the body, which becomes the
// normalized summary. Payloads are referenced, never embedded.
public sealed class FolderInboxAdapter
{
    private readonly string _inboxRoot;

    public FolderInboxAdapter(string inboxRoot) => _inboxRoot = inboxRoot;

    public IReadOnlyList<Observation> Scan(string inboxName)
    {
        var dir = Path.Combine(_inboxRoot, inboxName);
        if (!Directory.Exists(dir)) return Array.Empty<Observation>();
        return Directory.GetFiles(dir, "*.txt").OrderBy(p => p).Select(p => Parse(inboxName, p)).ToList();
    }

    public IReadOnlyList<string> InboxNames() =>
        Directory.Exists(_inboxRoot)
            ? Directory.GetDirectories(_inboxRoot).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).OrderBy(n => n).ToList()
            : Array.Empty<string>();

    private Observation Parse(string inboxName, string path)
    {
        var lines = File.ReadAllLines(path);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var evidence = new List<string>();
        var i = 0;
        while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && lines[i].Contains(':'))
        {
            var idx = lines[i].IndexOf(':');
            var key = lines[i][..idx].Trim();
            var value = lines[i][(idx + 1)..].Trim();
            if (key.Equals("Evidence", StringComparison.OrdinalIgnoreCase)) evidence.Add(value);
            else headers[key] = value;
            i++;
        }
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        var body = string.Join(" ", lines.Skip(i).Select(l => l.Trim()).Where(l => l.Length > 0));

        var fileName = Path.GetFileNameWithoutExtension(path);
        headers.TryGetValue("At", out var at);
        return new Observation
        {
            Id = $"obs-{inboxName}-{fileName}",
            Source = new ObservationSource { Adapter = "folder", Inbox = inboxName, ExternalId = null },
            Kind = headers.TryGetValue("Kind", out var kind) ? kind : "message",
            OccurredAt = at,
            ReceivedAt = at ?? FakeModelGateway.FormatTime(File.GetLastWriteTimeUtc(path)),
            Sender = headers.TryGetValue("From", out var from) ? from : null,
            Subject = headers.TryGetValue("Subject", out var subject) ? subject : null,
            Summary = body,
            RawPayloadRef = Path.Combine("inbox", inboxName, Path.GetFileName(path)).Replace('\\', '/'),
            Status = "pending",
            Tags = headers.TryGetValue("Tags", out var tags)
                ? tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : new List<string>(),
            Evidence = evidence,
        };
    }
}
