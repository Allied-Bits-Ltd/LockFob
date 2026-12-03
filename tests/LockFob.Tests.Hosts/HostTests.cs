// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts;

internal enum RowAction
{
    Skip,
    Fail,
    Run,
}

internal sealed record RowDecision(RowAction Action, string Message, ManifestHost? Built);

/// <summary>Whether a catalog row is skipped, failed or run, in the fixed decision order.</summary>
internal static class HostDecision
{
    public const string NotBuiltHint = "host apps not built; run build/test-hosts.ps1";

    public static RowDecision Decide(HostEntry entry, ManifestFile? manifest)
    {
        if (manifest is null)
            return new(RowAction.Skip, NotBuiltHint, null);
        if (!entry.RunsOnCurrentOs)
            return new(RowAction.Skip, $"{entry.Id} runs only on {entry.PlatformNames}", null);
        ManifestHost? built = manifest.Find(entry.Host, entry.Variant);
        if (built is null)
            return NotBuilt(entry, "missing from the manifest");
        return built.Status switch
        {
            "failed" => NotBuilt(entry, built.Reason ?? "build failed"),
            "skipped" => new(RowAction.Skip, built.Reason ?? $"{entry.Id} skipped by the environment allow-list", null),
            "built" => new(RowAction.Run, "", built),
            _ => new(RowAction.Fail, $"{entry.Id} has unknown manifest status '{built.Status}'", null),
        };
    }

    private static RowDecision NotBuilt(HostEntry entry, string reason) =>
        new(RowAction.Fail, $"{entry.Id} expected on this machine but not built ({reason}); run build/test-hosts.ps1", null);
}

/// <summary>One row per (host, variant) and per (host, variant, scenario) of the catalog.</summary>
public class HostTests
{
    private static readonly string? s_repoRoot = Manifest.FindRepoRoot();
    private static readonly Lazy<ManifestFile?> s_manifest = new(() => s_repoRoot is null ? null : Manifest.TryLoad(s_repoRoot));

    public static TheoryData<string, string> Hosts
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (HostEntry e in HostCatalog.All)
                data.Add(e.Host, e.Variant);
            return data;
        }
    }

    public static TheoryData<string, string, string> Scenarios
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (HostEntry e in HostCatalog.All)
                foreach (string s in e.Scenarios)
                    data.Add(e.Host, e.Variant, s);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Host_RanInExpectedEnvironment(string host, string variant)
    {
        HostEntry entry = HostCatalog.Find(host, variant);
        HostRun run = await RunAsync(entry);
        IReadOnlyList<string> problems = Expectations.Verify(entry, run);
        if (problems.Count > 0)
            Assert.Fail(string.Join("\n", problems));
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Scenario(string host, string variant, string scenario)
    {
        HostEntry entry = HostCatalog.Find(host, variant);
        HostRun run = await RunAsync(entry);
        if (run.Failure is not null)
            Assert.Fail(run.Failure);
        HostReport report = run.Report ?? throw new InvalidOperationException($"{entry.Id} produced no report");
        ScenarioResult? result = null;
        foreach (ScenarioResult s in report.Scenarios)
            if (s.Name == scenario)
                result = s;
        if (result is null)
        {
            string why = report.HarnessError is null ? "" : $" (harness error: {report.HarnessError})";
            Assert.Fail($"{entry.Id} missing scenario {scenario}{why}");
        }
        switch (result.Status)
        {
            case ScenarioStatus.Failed:
                Assert.Fail($"{entry.Id} {scenario}: {result.Message}");
                break;
            case ScenarioStatus.Skipped:
                Assert.Skip(result.Message ?? $"{entry.Id} {scenario} skipped");
                break;
        }
    }

    private static Task<HostRun> RunAsync(HostEntry entry)
    {
        RowDecision d = HostDecision.Decide(entry, s_manifest.Value);
        switch (d.Action)
        {
            case RowAction.Skip:
                Assert.Skip(d.Message);
                break;
            case RowAction.Fail:
                Assert.Fail(d.Message);
                break;
        }
        return HostRunCache.GetAsync(entry, d.Built!, s_repoRoot!).WaitAsync(TestContext.Current.CancellationToken);
    }
}
