using System.Text.Json;
using Oodal.Core;
using Xunit;

namespace Oodal.Tests;

// M2: the calibration harness. The D2 fixtures are the replay set —
// each carries the known-correct top candidate in its worked run
// record — and the scripted fake gateway stands in for Judge so the
// harness arithmetic (top-1 hit rate, UNKNOWN rate, additivity of the
// report) is proven offline using synthetic fixtures.
public class M2Tests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 25, 21, 0, 0, TimeSpan.Zero);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(M2Tests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oodal.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found above the test assembly.");
    }

    private static (CalibrationCase Case, List<DistributionEntry> Entries) LoadCase(string name)
    {
        var json = File.ReadAllText(Path.Combine(RepoRoot(), "design", "fixtures", name));
        var calibrationCase = CalibrationCase.FromFixtureJson(Path.GetFileNameWithoutExtension(name), json)!;
        using var doc = JsonDocument.Parse(json);
        var entries = doc.RootElement.GetProperty("decisionDistribution").GetProperty("entries")
            .Deserialize<List<DistributionEntry>>(OodalJson.Options)!;
        return (calibrationCase, entries);
    }

    private static List<CalibrationCase> BothCases(out Dictionary<string, List<DistributionEntry>> script)
    {
        var (retail, retailEntries) = LoadCase("retail-operator-support.json");
        var (hosting, hostingEntries) = LoadCase("hosting-alert.json");
        script = new Dictionary<string, List<DistributionEntry>>
        {
            [retail.Observation.Id] = retailEntries,
            [hosting.Observation.Id] = hostingEntries,
        };
        return new List<CalibrationCase> { retail, hosting };
    }

    [Fact]
    public void Fixtures_CarryTheirKnownOutcomes()
    {
        var cases = BothCases(out _);
        Assert.Equal("cand-site-network-down", cases[0].ExpectedTopCandidateId);
        Assert.Equal(Candidate.UnknownId, cases[1].ExpectedTopCandidateId);
    }

    [Fact]
    public void Harness_ScriptedReplay_HitsEveryKnownOutcome()
    {
        var cases = BothCases(out var script);
        var report = CalibrationHarness.Run(new FakeModelGateway(script), cases, repeats: 2, clock: () => FixedNow);

        Assert.Equal(4, report.Runs.Count);
        Assert.Equal(1.0, report.Top1HitRate);
        // Hosting's known outcome is UNKNOWN-topped; Retail's is not.
        Assert.Equal(0.5, report.UnknownTopRate);
        // Mean UNKNOWN mass: (0.20 + 0.55) / 2 across the two fixtures.
        Assert.Equal(0.375, report.MeanUnknownProbability, precision: 9);
        Assert.Equal("fake", report.Gateway);
        Assert.Equal(0, report.TotalTokens); // the fake gateway makes no billable calls
    }

    [Fact]
    public void Harness_UnscriptedFake_PutsUnknownOnTopEverywhere()
    {
        var cases = BothCases(out _);
        var report = CalibrationHarness.Run(new FakeModelGateway(), cases, repeats: 1, clock: () => FixedNow);

        Assert.Equal(1.0, report.UnknownTopRate);
        Assert.Equal(0.5, report.Top1HitRate); // only the hosting case's known outcome is UNKNOWN
        Assert.Equal(1.0, report.MeanUnknownProbability);
    }

    [Fact]
    public void RecallFixture_IsNotACalibrationCase()
    {
        var json = File.ReadAllText(Path.Combine(RepoRoot(), "design", "fixtures", "kb-recall-retail-questions.json"));
        Assert.Null(CalibrationCase.FromFixtureJson("kb-recall-retail-questions", json));
    }
}
