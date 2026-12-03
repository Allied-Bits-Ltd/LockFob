// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Tests.Hosts;

/// <summary>
/// Keeps a copy of each host's raw report JSON under <c>artifacts/hosts-results/reports/&lt;Host&gt;-&lt;variant&gt;.json</c>
/// (git-ignored) when running under CI, or when <c>LOCKFOB_KEEP_HOST_REPORTS=1</c> (set by <c>build/test-hosts.ps1 -KeepResults</c>,
/// which <c>build/test-remote.ps1 -Hosts</c> uses), so the reports can be uploaded or fetched: launchers read reports from
/// temporary files that they delete. A failure to save is never a test failure.
/// </summary>
internal static class HostReportArchive
{
    private static readonly AsyncLocal<bool> s_matrixRun = new();

    /// <summary>
    /// Runs a launch of the test matrix (<see cref="HostRunCache"/>): only those archive their reports, so orchestrator
    /// self-tests that launch hosts with filters or fake variants never overwrite or add files.
    /// </summary>
    public static async Task<T> RunAsMatrixAsync<T>(Func<Task<T>> launch)
    {
        s_matrixRun.Value = true;
        try
        {
            return await launch().ConfigureAwait(false);
        }
        finally
        {
            s_matrixRun.Value = false;
        }
    }

    public static void Save(HostEntry entry, string json)
    {
        if (!s_matrixRun.Value)
            return;
        if (!string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.Ordinal)
            && !string.Equals(Environment.GetEnvironmentVariable("LOCKFOB_KEEP_HOST_REPORTS"), "1", StringComparison.Ordinal))
            return;
        try
        {
            string? root = FindRepoRoot();
            if (root is null)
                return;
            string dir = Path.Combine(root, "artifacts", "hosts-results", "reports");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{entry.Host}-{entry.Variant}.json"), json);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private static string? FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "LockFob.slnx")))
                return dir;
        }
        return null;
    }
}
