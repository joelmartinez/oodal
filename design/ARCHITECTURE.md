# Architecture

## 1. Product boundary

OODAL is a standalone .NET CLI and core library. A human or an agent invokes it over local input files and JSON state. It has no connected inbox, background scheduler, notification delivery, or external action executor.

The loop observes, judges, and drafts. It never sends messages or performs the proposed work on its own. An explicit operator command may create a local work-order record; that is bookkeeping, not execution.

## 2. Loop and policy

`FolderInboxAdapter` normalizes input into `Observation`. `OodalLoop.Tick` recalls candidates through `IKnowledgeStore`, asks `IModelGateway.Judge` to score exactly that set plus `UNKNOWN`, validates the distribution, and applies `OodalLoop.Decide`.

Numeric gates reject unknown-dominant, low-confidence, or near-tied results. Capability, channel, and evidence gates then determine whether the selected candidate can produce a draft. See [decision policy](DECISION-POLICY.md).

Draft decisions create `OutboxDraft` records with `requiresApproval: true`. Other decisions create a recorded human escalation. Both write run records and distributions. Escalations are records only; the owning team must deliver any human notification through its configured channel.

The gateway exposes `Expand`, and candidates can describe discriminating checks. The current tick does not execute Explore checks or an Expand/re-judge loop; its run flags explicitly record that neither happened.

## 3. Operator surface and state

The CLI emits JSON for `inbox scan`, `handoff`, `tick`, `recall`, `status`, `calibrate`, `review`, `outbox`, and `outcome`. See [README](../README.md) for examples.

State under `--data` includes folder inputs, run records, distributions, outbox drafts, review proposals, work orders, and applied-node records. Inputs are not consumed by ticks. The owning team must archive processed files and protect state-directory access. Approval commands trust the caller; audit names are labels, not authenticated identities.

`DispatchService` accepts only `work-order-draft` drafts, and only through an explicit command. It writes a local work order and marks the draft released; it performs no work. `OutcomeService` records an externally observed result, closes the local order, and queues an outcome-based knowledge proposal.

## 4. Knowledge storage

`IKnowledgeStore` exposes recall, proposal queuing, and application of accepted changes. The default `InMemoryKnowledgeStore` supports offline seeds. The CLI's applied-node file records accepted changes, but a newly constructed in-memory store is not automatically hydrated from that record.

The optional `ChimpilerKbStore` reads a database produced in the [Chimpiler](https://github.com/joelmartinez/chimpiler) knowledge-base format. There is no Chimpiler.Kb ProjectReference or PackageReference. OODAL targets net8.0 and uses `Microsoft.Data.Sqlite` 8.0.10 to query the initial schema directly rather than link the net10/embedding library.

Recall scores query terms against chunk text, headings, and document titles. It returns one candidate per ranked document with anchored nodes, one-hop neighbours, and relationship evidence. It does not use embeddings. Schema-compatible databases are required; the adapter is not a general database reader. Recalled database documents do not automatically carry executable action mappings.

Accepted learning lives in an operator-configurable JSON sidecar, defaulting to `<kb.db>.oodal-graph.json`. This preserves the source index as read-only and avoids losing learning when that index is rebuilt. The source schema does not store proposal title/body data in graph nodes; proposal edges can also point to observation IDs outside that schema.

Apply validates the change set, upserts nodes by ID, and deduplicates edges. Recall merges sidecar nodes using lexical scoring and carries their relationship evidence. Review applies the change set before marking the proposal accepted, so a failed apply leaves the proposal pending. Tests use synthetic SQLite databases and compare file hashes to check that recall and apply leave the source index unchanged.

## 5. Model gateways

`FakeModelGateway` is deterministic and offline. Without a script, it assigns all probability to `UNKNOWN`. `OpenAiGateway` is opt-in and uses configured model names with an environment-supplied credential. No private credential service is required.

Judge uses structured output over the supplied candidates and `UNKNOWN`. Expand returns candidate proposals separately. Provider-reported usage is attached to runs; cost estimates require configured prices. Authentication rejection is surfaced and not retried blindly.

Live calls disclose supplied observations and candidate content to the configured provider. Operators must approve that data flow and manage credentials outside repository files.

## 6. Learning and evaluation

Escalated runs can queue heuristic proposals about missing evidence. These are not verified outcomes and require review. Work-order runs queue outcome-based lessons only when an operator records the result. No proposal changes knowledge until explicitly accepted.

The calibration harness replays worked fixtures and reports top-candidate accuracy, UNKNOWN behavior, policy decisions, usage, and repeat stability. Bundled fixtures are entirely invented retail and hosting scenarios, not measurements against a production corpus. Tests build temporary SQLite indexes from the synthetic recall documents.

Future work includes bounded Explore/Expand orchestration, outcome-first escalation learning, richer action mapping, and held-out calibration. The public edition has no external action path.
