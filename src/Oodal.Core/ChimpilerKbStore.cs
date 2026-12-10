using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Oodal.Core;

// IKnowledgeStore over a local Chimpiler kb SQLite index. K1: recall is read-only and offline — lexical
// scoring over chunk text, headings, and document titles, then one hop
// of graph expansion through the kb's Nodes/Edges so each candidate
// carries its relationships. The kb's vector search is deliberately
// not used — it needs an embedding model OODAL has not been granted,
// and recall must stay deterministic. K2: accepted proposals apply
// into a sidecar graph file next to the kb (the kb schema cannot
// carry learned nodes — see design/ARCHITECTURE.md §4), the kb file
// itself stays read-only, and recall merges sidecar nodes in as
// candidates alongside the kb's.
public sealed class ChimpilerKbStore : IKnowledgeStore
{
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "were",
        "has", "have", "had", "not", "but", "all", "any", "can", "how", "what",
        "when", "whether", "before", "after", "into", "does", "did", "ask", "asks",
    };

    private readonly List<KnowledgeChangeProposal> _pending = new();
    private readonly List<KnowledgeChangeProposal> _applied = new();

    // The sidecar defaults to a sibling of the kb file so it travels
    // with the kb it extends; an operator can point it elsewhere.
    public ChimpilerKbStore(string databasePath, string? sidecarPath = null)
    {
        DatabasePath = databasePath;
        SidecarPath = sidecarPath ?? databasePath + ".oodal-graph.json";
    }

    public string DatabasePath { get; }

    public string SidecarPath { get; }

    public IReadOnlyList<KnowledgeChangeProposal> PendingProposals => _pending;

    public IReadOnlyList<KnowledgeChangeProposal> AppliedProposals => _applied;

    // Nodes carried by accepted proposals, read back from the sidecar.
    public IReadOnlyList<ProposalNode> AppliedNodes => LoadSidecar().Nodes
        .Select(n => new ProposalNode { Id = n.Id, Type = n.Type, Title = n.Title, Body = n.Body })
        .ToList();

    public IReadOnlyList<Candidate> Recall(Observation observation, int limit)
    {
        var terms = QueryTerms(observation);
        if (terms.Count == 0 || limit <= 0) return Array.Empty<Candidate>();

        using var connection = OpenReadOnly();
        var chunks = LoadChunks(connection);
        var scored = chunks
            .Select(c => (Chunk: c, Score: Score(c, terms), Matched: MatchedTerms(c, terms)))
            .Where(x => x.Score > 0)
            .ToList();

        var ranked = new List<(Candidate Candidate, int Score)>();
        if (scored.Count > 0)
        {
            // One candidate per document: best chunk leads, further scoring
            // chunks in the same document add a small bonus.
            var byDocument = scored
                .GroupBy(x => x.Chunk.DocumentId)
                .Select(g => (
                    Document: g.First().Chunk,
                    Best: g.OrderByDescending(x => x.Score).First(),
                    Matched: g.SelectMany(x => x.Matched).Distinct().OrderBy(t => t).ToList(),
                    Score: g.Max(x => x.Score) + Math.Min(3, g.Count() - 1) * 2))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Document.SourcePath, StringComparer.Ordinal)
                .ToList();

            foreach (var hit in byDocument)
            {
                var (nodeKeys, relationships) = LoadGraph(connection, hit.Document.DocumentId);
                var evidence = new List<string>
                {
                    $"kb chunk {hit.Best.Chunk.ChunkId} in {hit.Document.SourcePath}" +
                    (hit.Best.Chunk.Heading is null ? "" : $" (section '{hit.Best.Chunk.Heading}')") +
                    $": matched {string.Join(", ", hit.Matched)}",
                };
                evidence.AddRange(relationships.Take(8).Select(r => $"relationship: {r}"));
                ranked.Add((new Candidate
                {
                    Id = $"cand-kb-doc-{hit.Document.DocumentId}",
                    Title = hit.Document.Title,
                    Description = Excerpt(hit.Best.Chunk.Text),
                    Origin = "recall",
                    KnowledgeNodeIds = nodeKeys,
                    EvidenceFor = evidence,
                    EvidenceAgainst = new List<string>(),
                    DiscriminatingChecks = new List<DiscriminatingCheck>(),
                    ProposedAction = null,
                }, hit.Score));
            }
        }

        // K2 merge: learned sidecar nodes compete on the same lexical
        // score, so an accepted lesson can outrank (or trail) kb text.
        ranked.AddRange(SidecarCandidates(terms));
        return ranked
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Candidate.Id, StringComparer.Ordinal)
            .Take(limit)
            .Select(x => x.Candidate)
            .ToList();
    }

    // Learned nodes from the sidecar graph, scored over title + body
    // with the same rule as kb chunks; edges touching a node ride
    // along as relationship evidence and neighbour node ids.
    private List<(Candidate Candidate, int Score)> SidecarCandidates(List<string> terms)
    {
        var graph = LoadSidecar();
        var results = new List<(Candidate, int)>();
        foreach (var node in graph.Nodes)
        {
            var score = ScoreFields(node.Title, null, node.Body, terms);
            if (score <= 0) continue;
            var haystack = $"{node.Title} {node.Body}".ToLowerInvariant();
            var matched = terms.Where(t => haystack.Contains(t)).OrderBy(t => t).ToList();
            var touching = graph.Edges.Where(e => e.FromNodeId == node.Id || e.ToNodeId == node.Id).ToList();
            var ids = new SortedSet<string>(StringComparer.Ordinal) { node.Id };
            foreach (var edge in touching) { ids.Add(edge.FromNodeId); ids.Add(edge.ToNodeId); }
            var evidence = new List<string>
            {
                $"learned node {node.Id} in sidecar graph {Path.GetFileName(SidecarPath)}: matched {string.Join(", ", matched)}",
            };
            evidence.AddRange(touching.Take(8).Select(e => $"relationship: {e.FromNodeId} --{e.Relation}--> {e.ToNodeId}"));
            results.Add((new Candidate
            {
                Id = $"cand-learned-{node.Id}",
                Title = node.Title,
                Description = Excerpt(node.Body),
                Origin = "recall",
                KnowledgeNodeIds = ids.ToList(),
                EvidenceFor = evidence,
                EvidenceAgainst = new List<string>(),
                DiscriminatingChecks = new List<DiscriminatingCheck>(),
                ProposedAction = null,
            }, score));
        }
        return results;
    }

    public void Propose(KnowledgeChangeProposal proposal) => _pending.Add(proposal);

    // K2 apply path: the change set lands in the sidecar graph file,
    // never in the kb itself (design/ARCHITECTURE.md §4). Nodes upsert
    // by id (add-node and update-node alike), edges dedupe on
    // (from, to, relation), and the file is written only after the
    // whole change set validates, so a bad item applies nothing.
    // Applying the same proposal twice is a no-op the second time.
    public void Apply(KnowledgeChangeProposal proposal)
    {
        var graph = LoadSidecar();
        foreach (var item in proposal.ChangeSet)
        {
            switch (item.Op)
            {
                case "add-node":
                case "update-node":
                {
                    var node = item.Node ?? throw new InvalidOperationException(
                        $"Proposal '{proposal.Id}' has a {item.Op} item with no node; nothing was applied.");
                    var existing = graph.Nodes.FirstOrDefault(n => n.Id == node.Id);
                    if (existing is null)
                    {
                        graph.Nodes.Add(new SidecarNode
                        {
                            Id = node.Id, Type = node.Type, Title = node.Title, Body = node.Body,
                            ProposalId = proposal.Id, AppliedAt = proposal.Review?.ReviewedAt ?? "",
                        });
                    }
                    else
                    {
                        existing.Type = node.Type;
                        existing.Title = node.Title;
                        existing.Body = node.Body;
                        existing.ProposalId = proposal.Id;
                        existing.AppliedAt = proposal.Review?.ReviewedAt ?? existing.AppliedAt;
                    }
                    break;
                }
                case "add-edge":
                {
                    var edge = item.Edge ?? throw new InvalidOperationException(
                        $"Proposal '{proposal.Id}' has an add-edge item with no edge; nothing was applied.");
                    if (graph.Edges.All(e => !(e.FromNodeId == edge.FromNodeId && e.ToNodeId == edge.ToNodeId && e.Relation == edge.Relation)))
                    {
                        graph.Edges.Add(new SidecarEdge
                        {
                            FromNodeId = edge.FromNodeId, ToNodeId = edge.ToNodeId,
                            Relation = edge.Relation, ProposalId = proposal.Id,
                        });
                    }
                    break;
                }
                default:
                    throw new InvalidOperationException(
                        $"Proposal '{proposal.Id}' uses unknown change op '{item.Op}'; nothing was applied.");
            }
        }
        SaveSidecar(graph);
        _pending.Remove(proposal);
        if (_applied.All(p => p.Id != proposal.Id)) _applied.Add(proposal);
    }

    // A missing sidecar is an empty graph (nothing learned yet); a
    // corrupt one fails loudly rather than silently dropping lessons.
    public SidecarGraph LoadSidecar()
    {
        if (!File.Exists(SidecarPath)) return new SidecarGraph();
        try
        {
            return JsonSerializer.Deserialize<SidecarGraph>(File.ReadAllText(SidecarPath), OodalJson.Options) ?? new SidecarGraph();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Sidecar graph '{SidecarPath}' is not valid JSON: {ex.Message}", ex);
        }
    }

    private void SaveSidecar(SidecarGraph graph) =>
        File.WriteAllText(SidecarPath, JsonSerializer.Serialize(graph, OodalJson.Options));

    private SqliteConnection OpenReadOnly()
    {
        if (!File.Exists(DatabasePath))
            throw new InvalidOperationException(
                $"Chimpiler kb database not found at '{DatabasePath}'. Build one with 'chimpiler kb init' and " +
                "'chimpiler kb add <folder>', or point the configuration at an existing kb.db.");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        try
        {
            connection.Open();
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM Documents;";
            check.ExecuteScalar();
            return connection;
        }
        catch (SqliteException ex)
        {
            connection.Dispose();
            throw new InvalidOperationException(
                $"'{DatabasePath}' is not a Chimpiler kb database (missing the kb schema): {ex.Message}", ex);
        }
    }

    private sealed record KbChunkRow(long ChunkId, long DocumentId, string SourcePath, string Title, string Text, string? Heading);

    private static List<KbChunkRow> LoadChunks(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.Id, c.DocumentId, d.SourcePath, d.Title, c.Text, c.Heading
            FROM Chunks c JOIN Documents d ON d.Id = c.DocumentId;
            """;
        var rows = new List<KbChunkRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new KbChunkRow(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return rows;
    }

    // Nodes anchored to the document (directly or through its chunks),
    // plus their one-hop neighbours, and the edges inside that set —
    // the relationships a candidate reports.
    private static (List<string> NodeKeys, List<string> Relationships) LoadGraph(SqliteConnection connection, long documentId)
    {
        var nodes = new Dictionary<long, string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT n.Id, n.Key FROM Nodes n
                WHERE n.DocumentId = $doc
                   OR n.ChunkId IN (SELECT Id FROM Chunks WHERE DocumentId = $doc);
                """;
            command.Parameters.AddWithValue("$doc", documentId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) nodes[reader.GetInt64(0)] = reader.GetString(1);
        }
        if (nodes.Count == 0) return (new List<string>(), new List<string>());

        var edges = new List<(long From, long To, string Kind)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT SourceNodeId, TargetNodeId, Kind FROM Edges;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var from = reader.GetInt64(0);
                var to = reader.GetInt64(1);
                if (nodes.ContainsKey(from) || nodes.ContainsKey(to)) edges.Add((from, to, reader.GetString(2)));
            }
        }

        var neighbourIds = edges.SelectMany(e => new[] { e.From, e.To }).Where(id => !nodes.ContainsKey(id)).Distinct().ToList();
        foreach (var id in neighbourIds)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Key FROM Nodes WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", id);
            if (command.ExecuteScalar() is string key) nodes[id] = key;
        }

        var relationships = edges
            .Where(e => nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To))
            .Select(e => $"{nodes[e.From]} --{e.Kind}--> {nodes[e.To]}")
            .Distinct()
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();
        var keys = nodes.Values.Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        return (keys, relationships);
    }

    private static List<string> QueryTerms(Observation observation)
    {
        var text = $"{observation.Subject} {observation.Summary} {string.Join(' ', observation.Tags)}";
        return Tokenize(text).Distinct().ToList();
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var lowered = text.ToLowerInvariant();
        var separators = lowered.Where(c => !char.IsLetterOrDigit(c)).Distinct().ToArray();
        return lowered.Split(separators, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3 && !Stopwords.Contains(t));
    }

    private static List<string> MatchedTerms(KbChunkRow chunk, List<string> terms)
    {
        var haystack = $"{chunk.Title} {chunk.Heading} {chunk.Text}".ToLowerInvariant();
        return terms.Where(t => haystack.Contains(t)).ToList();
    }

    private static int Score(KbChunkRow chunk, List<string> terms) =>
        ScoreFields(chunk.Title, chunk.Heading, chunk.Text, terms);

    // Distinct matched terms dominate; raw occurrences only break the
    // tie a little, so one repeated word cannot outrank broad coverage.
    // A text needs two distinct terms, or one term repeated, to count.
    // Shared by kb chunks and sidecar nodes so both score on one scale.
    private static int ScoreFields(string title, string? heading, string text, List<string> terms)
    {
        var haystack = $"{title} {heading} {text}".ToLowerInvariant();
        var distinct = 0;
        var occurrences = 0;
        foreach (var term in terms)
        {
            var count = CountOccurrences(haystack, term);
            if (count > 0) { distinct++; occurrences += Math.Min(count, 5); }
        }
        if (distinct == 0 || (distinct == 1 && occurrences < 3)) return 0;
        var titleBonus = terms.Count(t => title.ToLowerInvariant().Contains(t)) * 3;
        return distinct * 10 + occurrences + titleBonus;
    }

    private static int CountOccurrences(string haystack, string term)
    {
        var count = 0;
        var at = 0;
        while ((at = haystack.IndexOf(term, at, StringComparison.Ordinal)) >= 0) { count++; at += term.Length; }
        return count;
    }

    private static string Excerpt(string text)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= 400 ? flat : flat[..397] + "...";
    }
}

// K2 sidecar graph file: the learned graph the kb schema cannot carry
// (design/ARCHITECTURE.md §4). Nodes keep the proposal vocabulary
// (essay node types, title, body); edges keep proposal ids, including
// endpoints that are not kb nodes (other learned nodes, observation
// ids). Serialized with OodalJson next to the kb file by default.
public sealed class SidecarNode
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string ProposalId { get; set; } = "";
    public string AppliedAt { get; set; } = "";
}

public sealed class SidecarEdge
{
    public string FromNodeId { get; set; } = "";
    public string ToNodeId { get; set; } = "";
    public string Relation { get; set; } = "";
    public string ProposalId { get; set; } = "";
}

public sealed class SidecarGraph
{
    public List<SidecarNode> Nodes { get; set; } = new();
    public List<SidecarEdge> Edges { get; set; } = new();
}
