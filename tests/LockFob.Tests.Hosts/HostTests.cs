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

    public const string StaleHint = "host builds are stale; re-run build/test-hosts.ps1";

    /// <param name="sourceStamp">The current <see cref="SourceStamp"/> of the repository.</param>
    public static RowDecision Decide(HostEntry entry, ManifestFile? manifest, string sourceStamp)
    {
        if (manifest is null)
            return new(RowAction.Skip, NotBuiltHint, null);
        if (!entry.RunsOnCurrentOs)
            return new(RowAction.Skip, $"{entry.Id} runs only on {entry.PlatformNames}", null);
        ManifestHost? built = manifest.Find(entry.Host, entry.Variant);
        if (built is null)
            return NotBuilt(entry, "missing from the manifest");
        // Whatever its status: the row describes builds of sources that have changed since.
        if (built.Stamp != sourceStamp)
        {
            string was = built.Stamp is null ? "no source stamp" : "source stamp " + built.Stamp;
            return new(RowAction.Fail, $"{StaleHint} ({entry.Id} manifest row has {was}; the sources now hash to {sourceStamp})", null);
        }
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

/// <summary>
/// The host matrix runs alone: the orchestrator self-tests (which launch hosts and browsers themselves) never run
/// concurrently with it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostMatrix
{
    public const string Name = "Host matrix";
}

/// <summary>One row per (host, variant) and per (host, variant, scenario) of the catalog.</summary>
[Collection(HostMatrix.Name)]
public class HostTests
{
    private static readonly string? s_repoRoot = Manifest.FindRepoRoot();
    private static readonly Lazy<ManifestFile?> s_manifest = new(() => s_repoRoot is null ? null : Manifest.TryLoad(s_repoRoot));
    private static readonly Lazy<string> s_sourceStamp = new(() => s_manifest.Value!.CurrentStamp(s_repoRoot!));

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
        (RowAction action, string message) = Expectations.ScenarioOutcome(entry, run, scenario);
        switch (action)
        {
            case RowAction.Fail:
                Assert.Fail(message);
                break;
            case RowAction.Skip:
                Assert.Skip(message);
                break;
        }
    }

    private static Task<HostRun> RunAsync(HostEntry entry)
    {
        ManifestFile? manifest = s_manifest.Value;
        RowDecision d = HostDecision.Decide(entry, manifest, manifest is null ? "" : s_sourceStamp.Value);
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
