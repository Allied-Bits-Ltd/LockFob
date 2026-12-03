// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Tests.Hosts;

/// <summary>
/// Keeps a copy of each host's raw report JSON under <c>artifacts/hosts-results/reports/&lt;Host&gt;-&lt;variant&gt;.json</c>
/// (git-ignored) when running under CI, so the workflow can upload it: launchers read reports from temporary files
/// that they delete. A failure to save is never a test failure.
/// </summary>
internal static class HostReportArchive
{
    public static void Save(HostEntry entry, string json)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.Ordinal))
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
