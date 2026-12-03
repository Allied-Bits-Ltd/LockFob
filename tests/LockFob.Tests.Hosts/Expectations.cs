// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using LockFob.HostScenarios;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts;

/// <summary>Host-level checks of a run against its catalog entry. Per-scenario outcomes are checked by the Scenario rows.</summary>
internal static class Expectations
{
    public static IReadOnlyList<string> Verify(HostEntry entry, HostRun run)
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

        string? extra = entry.ExtraCheck(r);
        if (extra is not null)
            problems.Add($"{id} {extra}");
        return problems;
    }

    private static string Show(string? type) => type is null ? "null" : "'" + type + "'";
}
