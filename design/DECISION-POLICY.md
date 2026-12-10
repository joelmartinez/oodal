# Decision policy

The policy separates confidence from permission. A high score can support a local draft, never autonomous execution. Policy changes require review by the owning team and evidence from recorded outcomes; calibration is a property of many cases, not a per-call guarantee.

## Numeric gates

`OodalLoop.Decide` applies these gates in order:

1. `unknown-dominant`: escalate when UNKNOWN is at least 0.5.
2. `confidence-threshold`: escalate when the top entry is UNKNOWN or the top named candidate is below 0.5.
3. `unknown-margin`: escalate when the top named candidate leads UNKNOWN by less than 0.2.

The distribution must contain exactly the supplied candidate IDs plus UNKNOWN, with probabilities summing to one. Validation precedes all policy gates.

## Capability, channel, and evidence

After the numeric gates:

1. `capability-gate`: the candidate must propose one of `draft-reply`, `draft-task`, `draft-ledger`, or `work-order-draft`. All create drafts only. Unknown executors or missing actions escalate.
2. `channel-gate`: a reply draft for an alert escalates because that intake kind defines no reply channel.
3. `evidence-gate`: an empty observation evidence list escalates regardless of confidence. Intake must record check results or specifics separating candidates. The gate checks presence, not independent truth; the operator must assess evidence quality.

A passing candidate produces a `draft-only-prototype` decision with approval required. A failing candidate produces a human escalation record, not a delivered notification.

## Synthetic examples

The invented retail label-printer fixture records concrete printer behavior, gives the network candidate 0.55 and UNKNOWN 0.20, and proposes a connectivity-question draft. It clears the floor and margin without sending anything.

The sample hosting alert reports only 92% disk usage and has no size breakdown. Its scripted UNKNOWN probability is 0.55, so it escalates. Even a confident named cause would fail the evidence gate. Neither fixture authorizes equipment changes or disk cleanup.

## Review and future capabilities

The cost of being wrong sets the review bar. Drafts are inspectable proposals; any future external capability would require a separately designed and approved permission boundary, not a lower probability threshold. Current CLI commands perform no proposed work.

Threshold changes should be evaluated on held-out cases with outcome labels. Revisit calibration whenever models, intake channels, or capabilities change. Record policy changes and their reasons in version control; do not treat synthetic test accuracy as production validation.
