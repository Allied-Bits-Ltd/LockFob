// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using LockFob.HostScenarios;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts;

/// <summary>
/// Checks of a run against its catalog entry: <see cref="Verify"/> backs the host row, <see cref="ScenarioOutcome"/>
/// each Scenario row.
/// </summary>
internal static class Expectations
{
    /// <summary>Every problem of the run: host-level ones, then the scenario list (missing, unexpected, duplicate, unpermitted skips).</summary>
    public static IReadOnlyList<string> Verify(HostEntry entry, HostRun run)
    {
        IReadOnlyList<string> host = HostProblems(entry, run);
        if (run.Report is null)
            return host;
        var problems = new List<string>(host);
        problems.AddRange(ScenarioListProblems(entry, run.Report));
        return problems;
    }

    /// <summary>
    /// The outcome of one Scenario row: it fails on any host-level problem (so a scenario never passes on a host that
    /// ran in the wrong environment), when missing or failed, and when skipped unless its catalog entry allows that skip.
    /// </summary>
    /// <returns><see cref="RowAction.Run"/> when the row passes.</returns>
    public static (RowAction Action, string Message) ScenarioOutcome(HostEntry entry, HostRun run, string scenario)
    {
        IReadOnlyList<string> host = HostProblems(entry, run);
        if (host.Count > 0)
            return (RowAction.Fail, $"{entry.Id} {scenario}: the host run has problems:\n" + string.Join("\n", host));
        HostReport report = run.Report!;
        ScenarioResult? result = null;
        foreach (ScenarioResult s in report.Scenarios)
            if (s.Name == scenario)
                result = s;
        if (result is null)
            return (RowAction.Fail, $"{entry.Id} missing scenario {scenario}");
        return result.Status switch
        {
            ScenarioStatus.Passed => (RowAction.Run, ""),
            ScenarioStatus.Failed => (RowAction.Fail, $"{entry.Id} {scenario}: {result.Message}"),
            _ when entry.SkippableScenarios.Contains(scenario) => (RowAction.Skip, result.Message ?? $"{entry.Id} {scenario} skipped"),
            _ => (RowAction.Fail, UnpermittedSkip(entry, result)),
        };
    }

    /// <summary>Problems of the run as a whole (launch failure, missing report, exit code, harness error, identity, environment).</summary>
    public static IReadOnlyList<string> HostProblems(HostEntry entry, HostRun run)
    {
        string id = entry.Id;
        if (run.Failure is not null)
            return [run.Failure];
        HostReport? r = run.Report;
        if (r is null)
            return [string.Create(CultureInfo.InvariantCulture, $"{id} produced no report (exit code {run.ExitCode}). Output tail:\n{run.OutputTail}")];

        var problems = new List<string>();
        if (r.ExitCode != run.ExitCode)
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"{id} exit code {run.ExitCode} does not match its report (expected {r.ExitCode}). Output tail:\n{run.OutputTail}"));
        if (r.HarnessError is not null)
            problems.Add($"{id} harness error: {r.HarnessError}");
        if (r.Host != entry.Host)
            problems.Add($"{id} report names host '{r.Host}'");
        if (r.Variant != entry.Variant)
            problems.Add($"{id} report names variant '{r.Variant}'");
        if (r.ContextType != entry.ExpectedContextType)
            problems.Add($"{id} contextType {Show(r.ContextType)}, expected {Show(entry.ExpectedContextType)}");
        string? extra = entry.ExtraCheck(r);
        if (extra is not null)
            problems.Add($"{id} {extra}");
        return problems;
    }

    private static List<string> ScenarioListProblems(HostEntry entry, HostReport r)
    {
        string id = entry.Id;
        var problems = new List<string>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (ScenarioResult s in r.Scenarios)
            if (!reported.Add(s.Name))
                problems.Add($"{id} duplicate scenario {s.Name}");
        foreach (string name in entry.Scenarios)
            if (!reported.Contains(name))
                problems.Add($"{id} missing scenario {name}");
        var expected = new HashSet<string>(entry.Scenarios, StringComparer.Ordinal);
        foreach (string name in reported)
            if (!expected.Contains(name))
                problems.Add($"{id} unexpected scenario {name} (not in the catalog)");
        foreach (ScenarioResult s in r.Scenarios)
            if (s.Status == ScenarioStatus.Skipped && !entry.SkippableScenarios.Contains(s.Name))
                problems.Add(UnpermittedSkip(entry, s));
        return problems;
    }

    private static string UnpermittedSkip(HostEntry entry, ScenarioResult s) =>
        $"{entry.Id} skipped scenario {s.Name} ({s.Message ?? "no reason given"}), but its catalog entry does not allow skipping it";

    private static string Show(string? type) => type is null ? "null" : "'" + type + "'";
}
