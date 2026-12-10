# OODAL

OODAL is a .NET operations loop designed for a human or an agent to run through a CLI: **Observe, Orient, Decide, Act, Learn**. It turns local inbox items into auditable judgments, proposed actions, and reviewable knowledge changes.

## Draft-only safety model

OODAL observes, judges, and drafts. **It never sends messages or performs the proposed work on its own.** A confident model answer does not grant permission to act.

- Every proposed action is a local outbox draft requiring approval.
- Missing evidence, unsupported capabilities, ambiguous judgments, and unsuitable reply channels produce a recorded escalation to a human. OODAL does not deliver escalation notifications.
- The explicit `outbox dispatch` command only converts a `work-order-draft` into a local work-order record. It does not execute work or contact an external queue.
- Knowledge changes remain proposals until an operator explicitly accepts them. The original knowledge database stays read-only.

An agent running the CLI still needs an external approval policy: the CLI does not authenticate whether its caller is a human. State files are local audit records, not a tamper-proof security boundary.

## The loop

1. **Observe:** normalize a folder-inbox item into an observation, preserving its source and evidence.
2. **Orient:** recall candidate explanations from a knowledge store; a bounded Judge scores exactly those candidates plus `UNKNOWN`.
3. **Decide:** apply probability thresholds and capability, channel, and evidence gates.
4. **Act:** write a draft or record an escalation. Nothing is sent and no remediation runs.
5. **Learn:** queue knowledge proposals for review. Escalations can propose evidence-gathering guidance; work-order outcomes can propose outcome-based lessons.

Each tick records the candidate set, distribution, decision, draft or escalation, and any later outcome. Explore checks and automatic Expand/re-judge orchestration are not implemented in the tick path; the gateway exposes expansion separately.

## Architecture

| Component | Role |
| --- | --- |
| `Oodal.Core` | Domain records, policy, loop, model gateways, knowledge adapters, review, and local state |
| `Oodal.Cli` | JSON-oriented intake, recall, tick, outbox, review, calibration, and outcome commands |
| `Oodal.Tests` | Offline tests using synthetic fixtures, temporary SQLite databases, and stub HTTP responses |
| `design/schemas` | JSON Schema contracts for observations, candidates, distributions, runs, drafts, and proposals |
| `design/fixtures` | Invented retail support, recall questions/documents, and a generic hosting alert |

`IKnowledgeStore` separates recall and accepted learning from the loop. The default in-memory store loads optional seeds. `ChimpilerKbStore` reads an existing SQLite index and merges accepted learning from a separate JSON sidecar. `IModelGateway` separates deterministic offline judgment from opt-in OpenAI calls.

### Chimpiler.Kb dependency

The optional knowledge adapter depends on the **SQLite storage format of Chimpiler.Kb**, part of [Chimpiler](https://github.com/joelmartinez/chimpiler). It does **not** reference a Chimpiler.Kb NuGet package or a sibling project. `Oodal.Core.csproj` references `Microsoft.Data.Sqlite` 8.0.10 and queries the `Documents`, `Chunks`, `Nodes`, and `Edges` tables directly. No Chimpiler checkout is needed to build OODAL or run its offline tests.

The adapter targets the initial Chimpiler schema; confirm compatibility with the database producer before use. This avoids linking the net10/embedding stack into this net8 tool. Recall is lexical, not vector search. Accepted learning is stored in `<kb.db>.oodal-graph.json` by default, not in the rebuildable index.

See [architecture](design/ARCHITECTURE.md), [decision policy](design/DECISION-POLICY.md), and [schema notes](design/schemas/NOTES.md).

## Build and run

Install the .NET 8 SDK, then:

```sh
dotnet restore Oodal.sln
dotnet build Oodal.sln --no-restore
dotnet test Oodal.sln --no-build
dotnet run --project src/Oodal.Cli -- status --data ./oodal-data
```

The default model gateway is deterministic and offline. No API key or knowledge database is required for these commands.

### Local intake and review

```sh
dotnet run --project src/Oodal.Cli -- handoff \
  --subject "Sample host disk alert" \
  --body "Disk usage is 92%; no directory breakdown is available." \
  --kind alert --data ./oodal-data
dotnet run --project src/Oodal.Cli -- inbox scan --data ./oodal-data
dotnet run --project src/Oodal.Cli -- tick --inbox handoff --max 1 --data ./oodal-data
dotnet run --project src/Oodal.Cli -- review list --data ./oodal-data
dotnet run --project src/Oodal.Cli -- outbox list --data ./oodal-data
```

Without seeds or a scripted judgment the offline gateway selects `UNKNOWN`; this example therefore records an escalation, not a draft. Folder inboxes use one `.txt` file per item under `<data>/inbox/<name>/`, with headers such as `Subject:`, `From:`, `At:`, `Kind:`, repeated `Evidence:`, and `Tags:`, followed by a blank line and the body. `handoff` writes this format for you.

Optional files under `--data`:

- `knowledge-seed.json`: an array of `{ "candidate": { ... }, "match": ["keyword"] }` records for the in-memory store.
- `fake-script.json`: an object mapping observation IDs to distribution-entry arrays, including `UNKNOWN`.
- `knowledge-store.json`: `{ "store": "kb", "kbPath": "./sample/kb.db", "sidecarPath": "./sample/learned.json" }`.

To query an existing compatible database:

```sh
dotnet run --project src/Oodal.Cli -- recall \
  --query "label printer network error" --store kb --kb ./sample/kb.db
```

Use `review show <proposalId>`, then `review accept <proposalId> --reviewer "human operator" --note "Reviewed evidence"` or `review reject <proposalId> --note "Reason"` to resolve a proposal. Use `outbox show <draftId>` or `outbox discard <draftId>` to inspect or discard a draft. Pass the same `--data` directory to each command.

`outbox dispatch <draftId> --by "human operator"` is only valid for `work-order-draft` drafts and writes under `<data>/workorders/`. After work has been performed outside OODAL, `outcome --work-order <id> --verdict correct --note "What happened"` records the result and queues a learning proposal. There is no send command.

Inbox files are not consumed or marked complete by `tick`; repeated ticks can process them again. Archive processed inputs outside the inbox as part of the owning team's workflow.

### Optional live model gateway

OpenAI calls send observation and candidate content to the configured provider and can incur charges. Use only material approved for that provider. Supply `OPENAI_API_KEY` through the process environment; never put credentials in configuration or state.

Create `<data>/model-gateway.json` with:

```json
{
  "gateway": "openai",
  "judgeModel": "<available structured-output model>",
  "expandModel": "<available structured-output model>",
  "credential": "env"
}
```

Then run the same CLI commands with that data directory. Model names are operator configuration, not bundled defaults. An optional `prices` map supplies `inputPerMillion` and `outputPerMillion` for each model; without prices, estimated cost is not a billing report. Authentication rejection stops the operation.

`calibrate --fixtures design/fixtures --repeats 3` replays synthetic worked examples with the selected gateway and writes a report under `<data>/calibration/`. The default unscripted fake gateway always chooses `UNKNOWN`; its results are not a claim of model accuracy or production-corpus verification.

## Current limitations and future work

The tool is a prototype with local file state, manual intake, lexical recall, and no external action executors. The owning team must handle approvals, state access, backups, input archiving, and escalation delivery. Future work includes evidence-check orchestration with bounded orientation budgets, outcome-first learning for escalations, richer knowledge-backed action mapping, and evaluation of alternative bounded model gateways on held-out synthetic cases. None of these grants autonomous action.

## License

MIT. Copyright (c) 2026 Joel Martinez. See [LICENSE](LICENSE).
