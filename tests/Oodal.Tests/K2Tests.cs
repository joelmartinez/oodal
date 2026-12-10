using System.Security.Cryptography;
using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

// K2: the apply path for accepted proposals. The Chimpiler kb schema
// cannot carry learned graph nodes (design/ARCHITECTURE.md §4), so
// Apply writes a sidecar graph file and Recall merges it. The fixture
// kb is K1Tests' builder; the learned content below uses words that
// appear nowhere in the fixture kb, so any recall hit for them can
// only have come through the sidecar.
public class K2Tests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 19, 19, 30, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oodal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static KnowledgeChangeProposal LearnedProposal() => new()
    {
        Id = "prop-k2-quuxlator",
        ProposedAt = "2026-11-19T19:00:00Z",
        ProposedBy = HeuristicProposer.ProposerId,
        Rationale = "The quuxlator venting run escalated; the fix the operator found is worth keeping.",
        EvidenceRunIds = new List<string> { "run-k2-0001" },
        Status = "pending",
        ChangeSet = new List<ChangeSetItem>
        {
            new()
            {
                Op = "add-node",
                Node = new ProposalNode
                {
                    Id = "exp-quuxlator-venting",
                    Type = "experience",
                    Title = "Quuxlator venting alarm — what fixed it",
                    Body = "When the quuxlator venting alarm sounds, open the zorblat hatch, let the quuxlator vent, and write the venting in the quuxlator register. The zorblat hatch sticks, so wiggle it.",
                },
            },
            new()
            {
                Op = "add-node",
                Node = new ProposalNode
                {
                    Id = "act-quuxlator-register-check",
                    Type = "action",
                    Title = "Check the quuxlator register weekly",
                    Body = "Compare the quuxlator register entries against the shift log every week.",
                },
            },
            new() { Op = "add-edge", Edge = new ProposalEdge { FromNodeId = "exp-quuxlator-venting", Relation = "supports", ToNodeId = "act-quuxlator-register-check" } },
            new() { Op = "add-edge", Edge = new ProposalEdge { FromNodeId = "exp-quuxlator-venting", Relation = "evidenced-by", ToNodeId = "obs-quuxlator-0001" } },
        },
    };

    private static Observation VentingQuery() => new()
    {
        Id = "obs-quuxlator-query",
        Subject = "Quuxlator venting alarm",
        Summary = "The quuxlator venting alarm sounds at the counter and staff ask what fixed it.",
        ReceivedAt = "2026-11-19T19:05:00Z",
        RawPayloadRef = "inbox/retail/quuxlator.txt",
    };

    [Fact]
    public void Apply_ThenFreshStoreRecall_SurfacesLearnedNode_KbUntouched()
    {
        var dbPath = K1Tests.BuildFixtureKb(TempDir());
        var kbHashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dbPath)));
        var store = new ChimpilerKbStore(dbPath);
        Assert.Equal(dbPath + ".oodal-graph.json", store.SidecarPath);

        // Before apply: the learned words exist nowhere, recall is empty.
        Assert.Empty(store.Recall(VentingQuery(), limit: 5));

        var proposal = LearnedProposal();
        store.Propose(proposal);
        store.Apply(proposal);

        Assert.Empty(store.PendingProposals);
        Assert.Single(store.AppliedProposals);
        Assert.Equal(kbHashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dbPath))));
        var graph = store.LoadSidecar();
        Assert.Equal(2, graph.Nodes.Count);
        Assert.Equal(2, graph.Edges.Count);
        Assert.Contains(graph.Nodes, n => n.Id == "exp-quuxlator-venting" && n.ProposalId == "prop-k2-quuxlator");

        // A fresh store instance (the next CLI process) recalls the lesson.
        var fresh = new ChimpilerKbStore(dbPath);
        var recalled = fresh.Recall(VentingQuery(), limit: 5);
        var top = Assert.Single(recalled);
        Assert.Equal("cand-learned-exp-quuxlator-venting", top.Id);
        Assert.Equal("Quuxlator venting alarm — what fixed it", top.Title);
        Assert.Contains("zorblat", top.Description);
        Assert.Contains("exp-quuxlator-venting", top.KnowledgeNodeIds);
        Assert.Contains("act-quuxlator-register-check", top.KnowledgeNodeIds);
        Assert.Contains("obs-quuxlator-0001", top.KnowledgeNodeIds);
        Assert.Contains(top.EvidenceFor, e => e.Contains("relationship: exp-quuxlator-venting --supports--> act-quuxlator-register-check"));
        Assert.Contains(top.EvidenceFor, e => e.Contains("sidecar graph"));
    }

    [Fact]
    public void Apply_SameProposalTwice_SidecarHasNoDuplicates()
    {
        var store = new ChimpilerKbStore(K1Tests.BuildFixtureKb(TempDir()));
        var proposal = LearnedProposal();

        store.Apply(proposal);
        store.Apply(proposal);

        var graph = store.LoadSidecar();
        Assert.Equal(2, graph.Nodes.Count);
        Assert.Equal(2, graph.Edges.Count);
        Assert.Single(store.AppliedProposals);
        Assert.Equal(2, store.AppliedNodes.Count);
    }

    [Fact]
    public void Apply_UpdateNode_ReplacesBody_AndRecallShowsNewBody()
    {
        var dbPath = K1Tests.BuildFixtureKb(TempDir());
        var store = new ChimpilerKbStore(dbPath);
        store.Apply(LearnedProposal());

        var update = new KnowledgeChangeProposal
        {
            Id = "prop-k2-quuxlator-fix",
            ProposedAt = "2026-11-19T19:10:00Z",
            ProposedBy = HeuristicProposer.ProposerId,
            Rationale = "The hatch advice was wrong; the gasket is the real fix.",
            EvidenceRunIds = new List<string> { "run-k2-0002" },
            Status = "pending",
            ChangeSet = new List<ChangeSetItem>
            {
                new()
                {
                    Op = "update-node",
                    Node = new ProposalNode
                    {
                        Id = "exp-quuxlator-venting",
                        Type = "experience",
                        Title = "Quuxlator venting alarm — what fixed it",
                        Body = "The splorf gasket seals the quuxlator venting line. Replace the splorf gasket and the venting alarm stops.",
                    },
                },
            },
        };
        store.Apply(update);

        Assert.Equal(2, store.LoadSidecar().Nodes.Count);
        var gasketQuery = new Observation
        {
            Id = "obs-splorf-query",
            Subject = "Splorf gasket replacement",
            Summary = "How often do we replace the splorf gasket on the quuxlator venting line?",
            ReceivedAt = "2026-11-19T19:15:00Z",
            RawPayloadRef = "inbox/retail/splorf.txt",
        };
        var recalled = new ChimpilerKbStore(dbPath).Recall(gasketQuery, limit: 5);
        Assert.Contains(recalled, c => c.Id == "cand-learned-exp-quuxlator-venting" && c.Description.Contains("splorf"));

        // The replaced body no longer answers for its old words.
        var hatchQuery = new Observation
        {
            Id = "obs-hatch-query",
            Subject = "Zorblat hatch sticks",
            Summary = "The zorblat hatch sticks again.",
            ReceivedAt = "2026-11-19T19:16:00Z",
            RawPayloadRef = "inbox/retail/hatch.txt",
        };
        Assert.Empty(new ChimpilerKbStore(dbPath).Recall(hatchQuery, limit: 5));
    }

    [Fact]
    public void ReviewAccept_WithKbStore_LandsInSidecarAndAppliedRecord_FreshStoreRecalls()
    {
        var dataDir = TempDir();
        var state = new FileStateStore(dataDir);
        var dbPath = K1Tests.BuildFixtureKb(TempDir());
        var store = new ChimpilerKbStore(dbPath);
        var proposal = LearnedProposal();
        state.SaveProposal(proposal);
        var review = new ReviewService(state, () => FixedNow);

        var accepted = review.Accept(proposal.Id, store, "human operator", "Lesson checks out.");

        Assert.Equal("accepted", accepted.Status);
        Assert.Equal("accepted", new FileStateStore(dataDir).ReadProposal(proposal.Id)!.Status);
        // The data-dir applied-node record still lands, as for the in-memory path.
        Assert.Contains(new FileStateStore(dataDir).ReadAppliedNodes(), n => n.Id == "exp-quuxlator-venting");
        // And the sidecar carries it for recall in a fresh store instance.
        Assert.True(File.Exists(store.SidecarPath));
        var recalled = new ChimpilerKbStore(dbPath).Recall(VentingQuery(), limit: 5);
        Assert.Contains(recalled, c => c.Id == "cand-learned-exp-quuxlator-venting");
    }

    [Fact]
    public void Apply_MalformedChangeSet_Throws_AndWritesNoSidecar()
    {
        var store = new ChimpilerKbStore(K1Tests.BuildFixtureKb(TempDir()));

        var noNode = LearnedProposal();
        noNode.Id = "prop-k2-bad-node";
        noNode.ChangeSet = new List<ChangeSetItem> { new() { Op = "add-node", Node = null } };
        Assert.Throws<InvalidOperationException>(() => store.Apply(noNode));

        var badOp = LearnedProposal();
        badOp.Id = "prop-k2-bad-op";
        badOp.ChangeSet = new List<ChangeSetItem> { new() { Op = "delete-node", Node = new ProposalNode { Id = "x", Type = "experience", Title = "t", Body = "b" } } };
        Assert.Throws<InvalidOperationException>(() => store.Apply(badOp));

        Assert.False(File.Exists(store.SidecarPath));
        Assert.Empty(store.AppliedProposals);
    }
}
