// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Collections.Concurrent;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts;

/// <summary>Runs each (host, variant) at most once per test process; every row of that host shares the run.</summary>
internal static class HostRunCache
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<HostRun>>> s_runs = new(StringComparer.Ordinal);

    public static Task<HostRun> GetAsync(HostEntry entry, ManifestHost built, string repoRoot) =>
        s_runs.GetOrAdd(entry.Id, _ => new Lazy<Task<HostRun>>(
            // Not tied to any one test's token: the run is shared; the launcher's own watchdog bounds it.
            () => HostReportArchive.RunAsMatrixAsync(() => CreateLauncher(entry, repoRoot).RunAsync(entry, built, CancellationToken.None)))).Value;

    /// <summary>The launcher for an entry. Kinds without an implementation fail (never skip).</summary>
    public static IHostLauncher CreateLauncher(HostEntry entry, string repoRoot) => entry.Launcher switch
    {
        LauncherKind.Process => new ProcessLauncher(repoRoot),
        LauncherKind.Server => new ServerLauncher(repoRoot),
        LauncherKind.IisExpress => new IisExpressLauncher(repoRoot),
        LauncherKind.Browser => new BrowserLauncher(repoRoot),
        LauncherKind.MacApp => new MacAppLauncher(repoRoot),
        LauncherKind.Simulator => new SimulatorLauncher(repoRoot),
        LauncherKind.Emulator => new EmulatorLauncher(repoRoot),
        _ => throw new NotSupportedException($"{entry.Id}: launcher {entry.Launcher} is not implemented."),
    };
}
