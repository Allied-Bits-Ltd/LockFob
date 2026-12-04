// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>Outcome of one host run.</summary>
/// <param name="Report">The parsed report, or null when none was produced.</param>
/// <param name="ExitCode">Process exit code (-1 when the process did not exit by itself).</param>
/// <param name="OutputTail">Last lines of combined stdout/stderr.</param>
/// <param name="Failure">Why the run produced no usable report (timeout, crash, unreadable report), or null.</param>
internal sealed record HostRun(HostReport? Report, int ExitCode, string OutputTail, string? Failure);

internal interface IHostLauncher
{
    Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct);
}
