// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>Settings for host processes, read from LOCKFOB_HOST_* environment variables.</summary>
public sealed class HostSettings
{
    public string? ResultsPath { get; set; }

    public string Variant { get; set; } = "default";

    public IReadOnlyCollection<string>? Filter { get; set; }

    public string? Diag { get; set; }

    private static readonly char[] Separators = { ';' };

    public static HostSettings FromEnvironment()
    {
        string? filter = Get("LOCKFOB_HOST_FILTER");
        return new HostSettings
        {
            ResultsPath = Get("LOCKFOB_HOST_RESULTS"),
            Variant = Get("LOCKFOB_HOST_VARIANT") ?? "default",
            Filter = filter?.Split(Separators, StringSplitOptions.RemoveEmptyEntries),
            Diag = Get("LOCKFOB_HOST_DIAG"),
        };
    }

    private static string? Get(string name)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }
}
