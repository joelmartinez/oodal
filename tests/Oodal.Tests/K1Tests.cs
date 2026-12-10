using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

// K1: ChimpilerKbStore over a fixture kb built with the Chimpiler kb
// schema (Chimpiler.Kb Storage/SqliteSchema.cs, migration 0001_initial)
// and the documents/questions in design/fixtures/kb-recall-retail-questions.json.
public class K1Tests
{
    // The Chimpiler kb schema, migration 0001_initial, verbatim in shape.
    internal const string KbSchemaSql = """
        CREATE TABLE Documents (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, SourcePath TEXT NOT NULL UNIQUE,
            Title TEXT NOT NULL, ContentHash TEXT NOT NULL, ContentType TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
        CREATE TABLE Chunks (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, DocumentId INTEGER NOT NULL REFERENCES Documents(Id) ON DELETE CASCADE,
            Ordinal INTEGER NOT NULL, Text TEXT NOT NULL, Heading TEXT NULL, TokenCount INTEGER NOT NULL);
        CREATE TABLE Embeddings (
            ChunkId INTEGER PRIMARY KEY REFERENCES Chunks(Id) ON DELETE CASCADE,
            Provider TEXT NOT NULL, Dimension INTEGER NOT NULL, Vector BLOB NOT NULL, Norm REAL NOT NULL);
        CREATE TABLE Nodes (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, Kind TEXT NOT NULL, Key TEXT NOT NULL,
            ChunkId INTEGER NULL REFERENCES Chunks(Id) ON DELETE CASCADE,
            DocumentId INTEGER NULL REFERENCES Documents(Id) ON DELETE CASCADE, UNIQUE(Kind, Key));
        CREATE TABLE Edges (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, SourceNodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
            TargetNodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
            Kind TEXT NOT NULL, Weight REAL NOT NULL DEFAULT 1.0, UNIQUE(SourceNodeId, TargetNodeId, Kind));
        CREATE TABLE NodeMetadata (
            NodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE, Key TEXT NOT NULL, Value TEXT NOT NULL,
            PRIMARY KEY (NodeId, Key));
        CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
        """;

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(K1Tests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oodal.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found above the test assembly.");
    }

    private static JsonElement FixtureRoot() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "design", "fixtures", "kb-recall-retail-questions.json"))).RootElement;

    internal static string BuildFixtureKb(string dir)
    {
        var dbPath = Path.Combine(dir, "kb.db");
        var root = FixtureRoot();
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = KbSchemaSql;
            schema.ExecuteNonQuery();
        }

        var nodeIds = new Dictionary<string, long>();
        long NodeId(string kind, string key, long? chunkId, long documentId)
        {
            var mapKey = $"{kind}:{key}";
            if (nodeIds.TryGetValue(mapKey, out var existing)) return existing;
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Nodes (Kind, Key, ChunkId, DocumentId) VALUES ($kind, $key, $chunk, $doc); SELECT last_insert_rowid();";
            insert.Parameters.AddWithValue("$kind", kind);
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$chunk", chunkId is null ? DBNull.Value : chunkId.Value);
            insert.Parameters.AddWithValue("$doc", documentId);
            var id = (long)insert.ExecuteScalar()!;
            nodeIds[mapKey] = id;
            return id;
        }

        foreach (var doc in root.GetProperty("documents").EnumerateArray())
        {
            long documentId;
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO Documents (SourcePath, Title, ContentHash, ContentType, UpdatedUtc) VALUES ($path, $title, 'fixture', $type, '2026-11-19T00:00:00Z'); SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("$path", doc.GetProperty("sourcePath").GetString());
                insert.Parameters.AddWithValue("$title", doc.GetProperty("title").GetString());
                insert.Parameters.AddWithValue("$type", doc.GetProperty("contentType").GetString());
                documentId = (long)insert.ExecuteScalar()!;
            }

            var chunkIds = new List<long>();
            var ordinal = 0;
            foreach (var chunk in doc.GetProperty("chunks").EnumerateArray())
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO Chunks (DocumentId, Ordinal, Text, Heading, TokenCount) VALUES ($doc, $ord, $text, $heading, 32); SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("$doc", documentId);
                insert.Parameters.AddWithValue("$ord", ordinal++);
                insert.Parameters.AddWithValue("$text", chunk.GetProperty("text").GetString());
                insert.Parameters.AddWithValue("$heading", chunk.TryGetProperty("heading", out var h) && h.ValueKind != JsonValueKind.Null ? h.GetString()! : DBNull.Value);
                chunkIds.Add((long)insert.ExecuteScalar()!);
            }

            foreach (var node in doc.GetProperty("nodes").EnumerateArray())
            {
                NodeId(node.GetProperty("kind").GetString()!, node.GetProperty("key").GetString()!,
                    chunkIds[node.GetProperty("chunkOrdinal").GetInt32()], documentId);
            }
            foreach (var edge in doc.GetProperty("edges").EnumerateArray())
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT OR IGNORE INTO Edges (SourceNodeId, TargetNodeId, Kind, Weight) VALUES ($from, $to, $kind, 1.0);";
                insert.Parameters.AddWithValue("$from", nodeIds[$"entity:{edge.GetProperty("fromKey").GetString()}"]);
                insert.Parameters.AddWithValue("$to", nodeIds[$"entity:{edge.GetProperty("toKey").GetString()}"]);
                insert.Parameters.AddWithValue("$kind", edge.GetProperty("kind").GetString());
                insert.ExecuteNonQuery();
            }
        }
        return dbPath;
    }

    [Fact]
    public void Recall_ThreeRetailQuestions_TopHitNodesAndRelationship()
    {
        var dbPath = BuildFixtureKb(TempDir());
        var store = new ChimpilerKbStore(dbPath);
        var questions = FixtureRoot().GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(3, questions.Count);

        foreach (var q in questions)
        {
            var observation = new Observation
            {
                Id = q.GetProperty("id").GetString()!,
                Subject = q.GetProperty("subject").GetString(),
                Summary = q.GetProperty("summary").GetString()!,
                Tags = q.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToList(),
                ReceivedAt = "2026-11-19T00:00:00Z",
                RawPayloadRef = "inbox/retail/fixture.txt",
            };

            var recalled = store.Recall(observation, limit: 5);

            Assert.NotEmpty(recalled);
            var top = recalled[0];
            // The top candidate's evidence names its source document.
            Assert.Contains(q.GetProperty("expectedTopSourcePath").GetString()!, top.EvidenceFor[0]);
            foreach (var key in q.GetProperty("expectedNodeKeys").EnumerateArray().Select(k => k.GetString()))
                Assert.Contains(key, top.KnowledgeNodeIds);
            Assert.Contains(top.EvidenceFor, e => e.Contains(q.GetProperty("expectedRelationship").GetString()!));
            Assert.Equal("recall", top.Origin);
        }
    }

    [Fact]
    public void Recall_UnrelatedQuestion_ReturnsNothing()
    {
        var store = new ChimpilerKbStore(BuildFixtureKb(TempDir()));
        var observation = new Observation
        {
            Id = "kbq-unrelated",
            Subject = "How do I reset the back-office operator password?",
            Summary = "The operator forgot the back-office password and asks how to reset the account credentials.",
            ReceivedAt = "2026-11-19T00:00:00Z",
            RawPayloadRef = "inbox/retail/fixture.txt",
        };

        Assert.Empty(store.Recall(observation, limit: 5));
    }

    [Fact]
    public void Recall_MissingDatabase_ThrowsWithGuidance()
    {
        var store = new ChimpilerKbStore(Path.Combine(TempDir(), "no-such-kb.db"));
        var observation = new Observation { Id = "obs-x", Summary = "label printer network error", ReceivedAt = "2026-11-19T00:00:00Z", RawPayloadRef = "inbox/x/a.txt" };

        var ex = Assert.Throws<InvalidOperationException>(() => store.Recall(observation, limit: 5));
        Assert.Contains("chimpiler kb", ex.Message);
    }

    [Fact]
    public void Recall_IsReadOnly_DatabaseFileUnchanged()
    {
        var dbPath = BuildFixtureKb(TempDir());
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dbPath)));
        var store = new ChimpilerKbStore(dbPath);
        var observation = new Observation
        {
            Id = "kbq-printer-network-error",
            Subject = "Label printer says network error",
            Summary = "The label printer shows a network error at packing and staff cannot print labels.",
            ReceivedAt = "2026-11-19T00:00:00Z",
            RawPayloadRef = "inbox/retail/fixture.txt",
        };

        Assert.NotEmpty(store.Recall(observation, limit: 5));
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dbPath))));
    }

    [Fact]
    public void Propose_Queues_AndApply_WritesSidecar_K2()
    {
        // K1 ended at this boundary (Apply threw); K2 landed the
        // sidecar apply path — full coverage lives in K2Tests.
        var store = new ChimpilerKbStore(BuildFixtureKb(TempDir()));
        var proposal = new KnowledgeChangeProposal
        {
            Id = "prop-k1",
            Status = "pending",
            ChangeSet = new List<ChangeSetItem>
            {
                new()
                {
                    Op = "add-node",
                    Node = new ProposalNode { Id = "exp-k1", Type = "experience", Title = "K1 boundary lesson", Body = "Apply lands in the sidecar." },
                },
            },
        };

        store.Propose(proposal);
        Assert.Single(store.PendingProposals);
        store.Apply(proposal);
        Assert.Empty(store.PendingProposals);
        Assert.True(File.Exists(store.SidecarPath));
        Assert.Single(store.AppliedNodes);
    }
}
