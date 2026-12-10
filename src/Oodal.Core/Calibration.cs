using System.Text.Json;

namespace Oodal.Core;

// Calibration harness (roadmap M2): replay observations whose correct
// handling is known — the D2 fixtures carry the expected top candidate
// in their worked run records — through a gateway's Judge, and report
// how the live distribution compares. This is the evidence GATE G2
// reviews before any real inbox is connected: top-1 hit rate (how
// often Judge's top entry is the known-correct one), UNKNOWN rate
// (how often UNKNOWN tops the distribution, plus its mean mass), and
// the token/cost totals the replay consumed.

public sealed class CalibrationCase
{
    public string Fixture { get; set; } = "";
    public Observation Observation { get; set; } = new();
    public List<Candidate> Candidates { get; set; } = new();
    public string ExpectedTopCandidateId { get; set; } = "";

    // A fixture is a calibration case when it carries the full worked
    // set: observation, candidates, and a run record whose decision
    // names the candidate that should have topped the distribution.
    public static CalibrationCase? FromFixtureJson(string fixtureName, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("observation", out var obsEl) ||
            !root.TryGetProperty("candidates", out var candEl) ||
            !root.TryGetProperty("runRecord", out var runEl))
            return null;
        var expected = runEl.GetProperty("decision").GetProperty("selectedCandidateId").GetString();
        if (string.IsNullOrEmpty(expected)) return null;
        return new CalibrationCase
        {
            Fixture = fixtureName,
            Observation = obsEl.Deserialize<Observation>(OodalJson.Options)!,
            Candidates = candEl.Deserialize<List<Candidate>>(OodalJson.Options)!,
            ExpectedTopCandidateId = expected,
        };
    }
}

public sealed class CalibrationRunResult
{
    public string Fixture { get; set; } = "";
    public int Repeat { get; set; }
    public string ExpectedTopCandidateId { get; set; } = "";
    public string ActualTopCandidateId { get; set; } = "";
    public bool Top1Hit { get; set; }
    public double TopProbability { get; set; }
    public double UnknownProbability { get; set; }
    // The decision the Decide step would take on this distribution
    // (Phase 4): Judge accuracy alone does not say what the loop
    // would DO — the first payload's outcome measure is that the
    // disk-alert case escalates, which is a decision, not a top pick.
    public string DecisionType { get; set; } = "";
    public string PolicyGate { get; set; } = "";
}

public sealed class CalibrationReport
{
    public string GeneratedAt { get; set; } = "";
    public string Gateway { get; set; } = "";
    public string ModelName { get; set; } = "";
    public int RepeatsPerCase { get; set; }
    public List<CalibrationRunResult> Runs { get; set; } = new();
    public double Top1HitRate { get; set; }
    public double UnknownTopRate { get; set; }
    public double MeanUnknownProbability { get; set; }
    public int TotalPromptTokens { get; set; }
    public int TotalCompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public double? TotalEstimatedCostUsd { get; set; }
}

public static class CalibrationHarness
{
    public static CalibrationReport Run(IModelGateway gateway, IReadOnlyList<CalibrationCase> cases, int repeats, Func<DateTimeOffset>? clock = null)
    {
        if (cases.Count == 0) throw new InvalidOperationException("Calibration needs at least one case; no fixture carried a known outcome.");
        if (repeats < 1) throw new InvalidOperationException("Calibration repeats must be at least 1.");
        var now = clock ?? (() => DateTimeOffset.UtcNow);

        var runs = new List<CalibrationRunResult>();
        string gatewayName = "", modelName = "";
        foreach (var c in cases)
        {
            for (var r = 1; r <= repeats; r++)
            {
                var at = now();
                var distribution = gateway.Judge($"cal-{c.Fixture}-{r}", c.Observation, c.Candidates, at);
                gatewayName = distribution.Model.Gateway;
                modelName = distribution.Model.ModelName;
                var top = distribution.Top();
                var unknown = distribution.Entries.First(e => e.CandidateId == Candidate.UnknownId);
                var decision = OodalLoop.Decide(distribution, c.Candidates, c.Observation);
                runs.Add(new CalibrationRunResult
                {
                    Fixture = c.Fixture,
                    Repeat = r,
                    ExpectedTopCandidateId = c.ExpectedTopCandidateId,
                    ActualTopCandidateId = top.CandidateId,
                    Top1Hit = top.CandidateId == c.ExpectedTopCandidateId,
                    TopProbability = top.Probability,
                    UnknownProbability = unknown.Probability,
                    DecisionType = decision.Type,
                    PolicyGate = decision.PolicyGate,
                });
            }
        }

        var usage = (gateway as IModelUsageLog)?.DrainUsage() ?? Array.Empty<ModelCallUsage>();
        return new CalibrationReport
        {
            GeneratedAt = FakeModelGateway.FormatTime(now()),
            Gateway = gatewayName,
            ModelName = modelName,
            RepeatsPerCase = repeats,
            Runs = runs,
            Top1HitRate = runs.Average(r => r.Top1Hit ? 1.0 : 0.0),
            UnknownTopRate = runs.Average(r => r.ActualTopCandidateId == Candidate.UnknownId ? 1.0 : 0.0),
            MeanUnknownProbability = runs.Average(r => r.UnknownProbability),
            TotalPromptTokens = usage.Sum(u => u.PromptTokens),
            TotalCompletionTokens = usage.Sum(u => u.CompletionTokens),
            TotalTokens = usage.Sum(u => u.TotalTokens),
            TotalEstimatedCostUsd = usage.Count == 0 || usage.Any(u => u.EstimatedCostUsd is null) ? null : usage.Sum(u => u.EstimatedCostUsd!.Value),
        };
    }
}
