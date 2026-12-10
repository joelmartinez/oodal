using System.Text.Json;
using Oodal.Core;

// OODAL operator CLI, built for an agent to run (see ARCHITECTURE.md §3).
// Verbs: inbox scan | tick | calibrate | recall | status | review list/show/propose/accept/reject |
// outbox list/show/discard/dispatch | handoff | outcome. Nothing here sends
// anything: outbox drafts are files; the only release path is dispatch,
// which turns a work-order-draft draft into a local work order
// file. An operator must arrange any work outside this tool.
//
// State layout under --data <dir> (default ./oodal-data):
//   inbox/<name>/*.txt   folder inbox payloads (one item per file)
//   knowledge-seed.json  optional: [{ "candidate": {...}, "match": ["kw"] }]
//   knowledge-store.json optional: { "store": "kb", "kbPath": "<path to kb.db>",
//                        "sidecarPath": "<path>" } — selects ChimpilerKbStore
//                        (K1) over the interim in-memory store; --store kb
//                        --kb <path> [--sidecar <path>] overrides it. The
//                        sidecar graph file (K2) holds accepted learning the
//                        kb schema cannot carry and defaults to a sibling
//                        of the kb file: <kb.db>.oodal-graph.json
//   fake-script.json     optional: { "<observationId>": [distribution entries] }
//   model-gateway.json   optional: { "gateway": "openai", "judgeModel": "<m>",
//                        "expandModel": "<m>", "credential": "env",
//                        "prices": { "<m>": { "inputPerMillion": n,
//                        "outputPerMillion": n } } } — selects the live
//                        OpenAI gateway (M1); default is the fake gateway.
//                        A credential itself never appears in this file.
//   calibration/         calibrate reports, one JSON file per run
//   runs/  outbox/  review/   written by ticks and review actions
//   knowledge-applied.json   nodes of accepted proposals (applied-node record)

static string Arg(string[] args, string name, string fallback) =>
    Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;

static string? Positional(string[] args, int index) =>
    args.Length > index && !args[index].StartsWith("--") ? args[index] : null;

static int Print(object payload)
{
    Console.WriteLine(JsonSerializer.Serialize(payload, OodalJson.Options));
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}

var verb = args.Length > 0 ? args[0] : "status";
var dataDir = Arg(args, "--data", "oodal-data");
var state = new FileStateStore(dataDir);
var inboxRoot = Path.Combine(dataDir, "inbox");
var adapter = new FolderInboxAdapter(inboxRoot);

IKnowledgeStore LoadStore()
{
    // Store selection is operator configuration, never self-acquired:
    // knowledge-store.json in the data dir, overridden by --store/--kb.
    var configured = "memory";
    string? kbPath = null;
    string? sidecarPath = null;
    var configPath = Path.Combine(dataDir, "knowledge-store.json");
    if (File.Exists(configPath))
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        if (doc.RootElement.TryGetProperty("store", out var s)) configured = s.GetString() ?? "memory";
        if (doc.RootElement.TryGetProperty("kbPath", out var k)) kbPath = k.GetString();
        if (doc.RootElement.TryGetProperty("sidecarPath", out var sc)) sidecarPath = sc.GetString();
    }
    var storeKind = Arg(args, "--store", configured);
    kbPath = Arg(args, "--kb", kbPath ?? "");
    sidecarPath = Arg(args, "--sidecar", sidecarPath ?? "");
    if (storeKind == "kb")
    {
        if (kbPath.Length == 0) throw new InvalidOperationException("Store 'kb' needs a kb database path: set \"kbPath\" in knowledge-store.json or pass --kb <path>.");
        return new ChimpilerKbStore(kbPath, sidecarPath.Length == 0 ? null : sidecarPath);
    }
    if (storeKind != "memory") throw new InvalidOperationException($"Unknown knowledge store '{storeKind}'. Stores: memory | kb");

    var store = new InMemoryKnowledgeStore();
    var seedPath = Path.Combine(dataDir, "knowledge-seed.json");
    if (File.Exists(seedPath))
    {
        var seeds = JsonSerializer.Deserialize<List<InMemoryKnowledgeStore.SeedCandidate>>(File.ReadAllText(seedPath), OodalJson.Options) ?? new();
        foreach (var s in seeds) store.Seed(s);
    }
    return store;
}

string StoreDescription() => LoadStore() switch
{
    ChimpilerKbStore kb => $"chimpiler-kb:{kb.DatabasePath} sidecar:{kb.SidecarPath}",
    _ => "in-memory",
};

IModelGateway LoadGateway()
{
    // Gateway selection is operator configuration, like the knowledge
    // store: model-gateway.json in the data dir, overridden by
    // --gateway. "fake" (the default) is the deterministic offline
    // gateway; "openai" is the live gateway (roadmap M1) and needs
    // model names in configuration and OPENAI_API_KEY at runtime.
    // A credential itself is never written into configuration.
    var configured = "fake";
    string? judgeModel = null, expandModel = null, credentialSource = "env", baseUrl = null;
    var prices = new Dictionary<string, OpenAiModelPrice>();
    var configPath = Path.Combine(dataDir, "model-gateway.json");
    if (File.Exists(configPath))
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        var root = doc.RootElement;
        if (root.TryGetProperty("gateway", out var g)) configured = g.GetString() ?? "fake";
        if (root.TryGetProperty("judgeModel", out var jm)) judgeModel = jm.GetString();
        if (root.TryGetProperty("expandModel", out var em)) expandModel = em.GetString();
        if (root.TryGetProperty("credential", out var cs)) credentialSource = cs.GetString() ?? "env";
        if (root.TryGetProperty("baseUrl", out var bu)) baseUrl = bu.GetString();
        if (root.TryGetProperty("prices", out var pr))
            foreach (var entry in pr.EnumerateObject())
                prices[entry.Name] = new OpenAiModelPrice
                {
                    InputPerMillion = entry.Value.GetProperty("inputPerMillion").GetDouble(),
                    OutputPerMillion = entry.Value.GetProperty("outputPerMillion").GetDouble(),
                };
    }
    var kind = Arg(args, "--gateway", configured);
    if (kind == "openai")
    {
        judgeModel = Arg(args, "--judge-model", judgeModel ?? "");
        expandModel = Arg(args, "--expand-model", expandModel ?? "");
        if (judgeModel.Length == 0 || expandModel.Length == 0)
            throw new InvalidOperationException("Gateway 'openai' needs model names: set \"judgeModel\" and \"expandModel\" in model-gateway.json or pass --judge-model/--expand-model. Model names are configuration, not code.");
        IOpenAiCredentialProvider credential = credentialSource switch
        {
            "env" => new EnvironmentOpenAiCredential(),
            _ => throw new InvalidOperationException($"Unknown credential source '{credentialSource}' in model-gateway.json. Sources: env"),
        };
        var config = new OpenAiGatewayConfig { JudgeModel = judgeModel, ExpandModel = expandModel, Prices = prices };
        if (baseUrl is not null) config.BaseUrl = baseUrl;
        return new OpenAiGateway(config, credential);
    }
    if (kind != "fake") throw new InvalidOperationException($"Unknown model gateway '{kind}'. Gateways: fake | openai");

    var scriptPath = Path.Combine(dataDir, "fake-script.json");
    return File.Exists(scriptPath)
        ? FakeModelGateway.FromScriptJson(File.ReadAllText(scriptPath))
        : new FakeModelGateway();
}

string GatewayDescription() => LoadGateway() switch
{
    OpenAiGateway => "openai (config: model-gateway.json)",
    _ => "fake",
};

try
{
    switch (verb)
    {
        case "inbox":
        {
            // oodal inbox scan [--inbox <name>]
            var names = args.Contains("--inbox") ? new[] { Arg(args, "--inbox", "") } : adapter.InboxNames();
            var result = names.Select(name => new
            {
                inbox = name,
                pending = adapter.Scan(name).Select(o => new { o.Id, o.Subject, o.Sender, o.Summary }).ToList(),
            }).ToList();
            return Print(result);
        }
        case "tick":
        {
            // oodal tick [--inbox <name>] [--max <n>]
            var max = int.Parse(Arg(args, "--max", "20"));
            var loop = new OodalLoop(LoadStore(), LoadGateway(), state);
            var names = args.Contains("--inbox") ? new[] { Arg(args, "--inbox", "") } : adapter.InboxNames();
            var done = 0;
            foreach (var name in names)
            {
                foreach (var observation in adapter.Scan(name))
                {
                    if (done >= max) break;
                    var result = loop.Tick(observation);
                    Print(new
                    {
                        runId = result.Run.Id,
                        observationId = result.Run.ObservationId,
                        candidates = result.Run.CandidateIds,
                        top = result.Distribution.Top().CandidateId,
                        decision = result.Run.Decision.Type,
                        selected = result.Run.Decision.SelectedCandidateId,
                        policyGate = result.Run.Decision.PolicyGate,
                        outboxDraftId = result.Draft?.Id,
                        proposalId = result.Proposal?.Id,
                    });
                    done++;
                }
            }
            if (done == 0) Console.WriteLine("No pending inbox items.");
            return 0;
        }
        case "calibrate":
        {
            // oodal calibrate [--fixtures <dir>] [--repeats <n>]
            //                 [--gateway openai] [--judge-model <m>] [--expand-model <m>]
            // Replays fixtures with known outcomes through the
            // configured gateway's Judge (roadmap M2) and prints the
            // calibration report; the report is also saved under
            // <data>/calibration/. Fixture files without a worked run
            // record (no known outcome) are skipped.
            var fixturesDir = Arg(args, "--fixtures", "design/fixtures");
            if (!Directory.Exists(fixturesDir)) return Fail($"Fixtures directory '{fixturesDir}' not found; pass --fixtures <dir>.");
            var cases = new List<CalibrationCase>();
            foreach (var file in Directory.GetFiles(fixturesDir, "*.json").OrderBy(p => p))
            {
                var c = CalibrationCase.FromFixtureJson(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file));
                if (c is not null) cases.Add(c);
            }
            if (cases.Count == 0) return Fail($"No calibration cases in '{fixturesDir}': a case needs a fixture with observation, candidates, and a run record naming the expected top candidate.");
            var repeats = int.Parse(Arg(args, "--repeats", "3"));
            var report = CalibrationHarness.Run(LoadGateway(), cases, repeats);
            var calibrationDir = Path.Combine(dataDir, "calibration");
            Directory.CreateDirectory(calibrationDir);
            var reportPath = Path.Combine(calibrationDir, $"report-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.json");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, OodalJson.Options));
            Console.Error.WriteLine($"Calibration report saved to {reportPath}");
            return Print(report);
        }
        case "recall":
        {
            // oodal recall --query "<text>" [--max <n>] [--store kb --kb <path>]
            var query = Arg(args, "--query", "");
            if (query.Length == 0) return Fail("recall needs --query \"<text>\".");
            var max = int.Parse(Arg(args, "--max", "5"));
            var observation = new Observation
            {
                Id = "obs-recall-cli",
                Subject = query,
                Summary = query,
                ReceivedAt = FakeModelGateway.FormatTime(DateTimeOffset.UtcNow),
                RawPayloadRef = "cli/recall",
            };
            var candidates = LoadStore().Recall(observation, max)
                .Select(c => new { c.Id, c.Title, c.Description, c.KnowledgeNodeIds, c.EvidenceFor }).ToList();
            return Print(candidates);
        }
        case "review":
        {
            // oodal review list [--status pending|accepted|rejected]
            // oodal review show <proposalId>
            // oodal review propose --run <runId>
            // oodal review accept|reject <proposalId> [--reviewer <name>] [--note <text>]
            var sub = Positional(args, 1) ?? "list";
            var review = new ReviewService(state);
            switch (sub)
            {
                case "list":
                {
                    var statusFilter = Arg(args, "--status", "");
                    var proposals = state.ReadProposals()
                        .Where(p => statusFilter.Length == 0 || p.Status == statusFilter)
                        .Select(p => new
                        {
                            p.Id,
                            p.Status,
                            p.ProposedBy,
                            p.ProposedAt,
                            evidenceRunIds = p.EvidenceRunIds,
                            nodes = p.ChangeSet.Where(c => c.Node is not null).Select(c => c.Node!.Title).ToList(),
                        }).ToList();
                    return Print(proposals);
                }
                case "show":
                {
                    var id = Positional(args, 2) ?? throw new InvalidOperationException("review show needs a proposal id.");
                    var proposal = state.ReadProposal(id) ?? throw new InvalidOperationException($"No proposal '{id}' in the review queue.");
                    return Print(proposal);
                }
                case "propose":
                {
                    var runId = Arg(args, "--run", "");
                    var run = state.ReadRuns().FirstOrDefault(r => r.Id == runId)
                        ?? throw new InvalidOperationException($"No run '{runId}' in the ledger.");
                    var existing = state.ReadProposals().FirstOrDefault(p => p.EvidenceRunIds.Contains(runId));
                    if (existing is not null) return Print(new { proposalId = existing.Id, alreadyQueued = true });
                    var proposal = HeuristicProposer.ProposeFromRun(run, observation: null, DateTimeOffset.UtcNow)
                        ?? throw new InvalidOperationException($"Run '{runId}' did not escalate; the heuristic proposer only learns from escalations.");
                    state.SaveProposal(proposal);
                    return Print(new { proposalId = proposal.Id, alreadyQueued = false });
                }
                case "accept":
                case "reject":
                {
                    var id = Positional(args, 2) ?? throw new InvalidOperationException($"review {sub} needs a proposal id.");
                    var reviewer = Arg(args, "--reviewer", "human operator");
                    var note = Arg(args, "--note", sub == "accept" ? "Accepted via the review CLI." : "Rejected via the review CLI.");
                    var proposal = sub == "accept"
                        ? review.Accept(id, LoadStore(), reviewer, note)
                        : review.Reject(id, reviewer, note);
                    return Print(new
                    {
                        proposal.Id,
                        proposal.Status,
                        review = proposal.Review,
                        appliedNodes = state.ReadAppliedNodes().Select(n => n.Id).ToList(),
                    });
                }
                default:
                    return Fail($"Unknown review verb '{sub}'. Verbs: review list|show|propose|accept|reject");
            }
        }
        case "outbox":
        {
            // oodal outbox list [--status draft|discarded|released]
            // oodal outbox show <draftId>
            // oodal outbox discard <draftId> [--by <name>] [--note <text>]
            var sub = Positional(args, 1) ?? "list";
            switch (sub)
            {
                case "list":
                {
                    var statusFilter = Arg(args, "--status", "");
                    var drafts = state.ReadDrafts()
                        .Where(d => statusFilter.Length == 0 || d.Status == statusFilter)
                        .Select(d => new { d.Id, d.Status, d.Kind, d.Executor, d.Title, d.RunId, d.CreatedAt }).ToList();
                    return Print(drafts);
                }
                case "show":
                {
                    var id = Positional(args, 2) ?? throw new InvalidOperationException("outbox show needs a draft id.");
                    var draft = state.ReadDraft(id) ?? throw new InvalidOperationException($"No draft '{id}' in the outbox.");
                    return Print(draft);
                }
                case "discard":
                {
                    var id = Positional(args, 2) ?? throw new InvalidOperationException("outbox discard needs a draft id.");
                    var discarded = new OutboxService(state).Discard(id, Arg(args, "--by", "human operator"), Arg(args, "--note", "") is var n && n.Length > 0 ? n : null);
                    return Print(new { discarded.Id, discarded.Status, release = discarded.Release });
                }
                case "dispatch":
                {
                    // oodal outbox dispatch <draftId> [--by <name>] [--note <text>]
                    // Explicit operator command: create a local work order only.
                    var id = Positional(args, 2) ?? throw new InvalidOperationException("outbox dispatch needs a draft id.");
                    var order = new DispatchService(state).Dispatch(id, Arg(args, "--by", "human operator"), Arg(args, "--note", "") is var n && n.Length > 0 ? n : null);
                    var draftNow = state.ReadDraft(id)!;
                    return Print(new { workOrderId = order.Id, order.Status, draftId = draftNow.Id, draftStatus = draftNow.Status, order.Title });
                }
                default:
                    return Fail($"Unknown outbox verb '{sub}'. Verbs: outbox list|show|discard|dispatch");
            }
        }
        case "handoff":
        {
            // oodal handoff --subject "<s>" --body "<text>" [--kind message|alert|manual|other]
            //               [--from "<sender>"] [--evidence "<fact>"]... [--tag a,b]
            // Phase 4 P1: manual intake. Writes one folder-inbox file
            // under inbox/handoff/; a later `tick --inbox handoff`
            // runs the loop over it. No inbox is connected.
            var subject = Arg(args, "--subject", "");
            var body = Arg(args, "--body", "");
            if (subject.Length == 0 || body.Length == 0) return Fail("handoff needs --subject and --body: the item the operator is handing the loop.");
            var evidence = new List<string>();
            for (var i = 0; i < args.Length; i++)
                if (args[i] == "--evidence" && i + 1 < args.Length) evidence.Add(args[i + 1]);
            var tags = Arg(args, "--tag", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var dir = Path.Combine(inboxRoot, ManualIntake.InboxName);
            Directory.CreateDirectory(dir);
            var fileName = ManualIntake.FileNameFor(subject);
            var path = Path.Combine(dir, fileName);
            if (File.Exists(path)) return Fail($"A handoff file already exists at {path}; hand the item under a distinct subject.");
            File.WriteAllText(path, ManualIntake.BuildFileContent(subject, Arg(args, "--from", "") is var f && f.Length > 0 ? f : null, Arg(args, "--kind", "manual"), evidence, tags, body, DateTimeOffset.UtcNow));
            return Print(new { handoff = Path.Combine("inbox", ManualIntake.InboxName, fileName).Replace('\\', '/'), evidenceCount = evidence.Count, next = "tick --inbox handoff" });
        }
        case "outcome":
        {
            // oodal outcome --work-order <id> --verdict correct|wrong-candidate|unknown-was-right|no-outcome --note "<what was built; whether it worked>"
            // Phase 4 P3: the dispatched work's outcome returns, the
            // work order closes, and only then does Learn queue its
            // proposal for review.
            var orderId = Arg(args, "--work-order", "");
            var verdict = Arg(args, "--verdict", "");
            var note = Arg(args, "--note", "");
            if (orderId.Length == 0 || verdict.Length == 0 || note.Length == 0)
                return Fail("outcome needs --work-order, --verdict, and --note (what was built and whether it worked).");
            var (run, order, proposal) = new OutcomeService(state).RecordOutcome(orderId, verdict, note);
            return Print(new { runId = run.Id, workOrderId = order.Id, workOrderStatus = order.Status, verdict = run.Outcome?.Verdict, proposalId = proposal.Id });
        }
        case "status":
        {
            var runs = state.ReadRuns();
            var proposals = state.ReadProposals();
            var payload = new
            {
                dataDir,
                knowledgeStore = StoreDescription(),
                modelGateway = GatewayDescription(),
                inboxes = adapter.InboxNames().Select(n => new { name = n, pending = adapter.Scan(n).Count }).ToList(),
                runs = runs.Count,
                drafts = state.ReadDrafts().Count(d => d.Status == "draft"),
                draftsDiscarded = state.ReadDrafts().Count(d => d.Status == "discarded"),
                workOrdersQueued = state.ReadWorkOrders().Count(o => o.Status == "queued"),
                workOrdersCompleted = state.ReadWorkOrders().Count(o => o.Status == "completed"),
                proposalsPending = proposals.Count(p => p.Status == "pending"),
                proposalsAccepted = proposals.Count(p => p.Status == "accepted"),
                proposalsRejected = proposals.Count(p => p.Status == "rejected"),
                appliedKnowledgeNodes = state.ReadAppliedNodes().Count,
                lastRun = runs.Count == 0 ? null : runs[^1].Id,
                lastDecision = runs.Count == 0 ? null : runs[^1].Decision.Type,
            };
            return Print(payload);
        }
        default:
            return Fail($"Unknown verb '{verb}'. Verbs: inbox scan | tick | calibrate | recall | review | outbox | handoff | outcome | status");
    }
}
catch (InvalidOperationException ex)
{
    return Fail(ex.Message);
}
