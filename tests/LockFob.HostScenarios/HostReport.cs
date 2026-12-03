// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

public enum ScenarioStatus
{
    Passed,
    Failed,
    Skipped,
}

public sealed class ScenarioResult
{
    public string Name { get; set; } = "";

    public ScenarioStatus Status { get; set; }

    public double DurationMs { get; set; }

    public string? Message { get; set; }
}

public sealed class HostReport
{
    public int Schema { get; set; } = 1;

    public string Host { get; set; } = "";

    public string Variant { get; set; } = "";

    public string Framework { get; set; } = "";

    public string Architecture { get; set; } = "";

    public bool IsBrowser { get; set; }

    public bool IsMultithreaded { get; set; }

    public string LibraryTarget { get; set; } = "";

    /// <summary>Whether the runtime supports dynamic code (JSON <c>dynamicCode</c>, optional); null = unknown.</summary>
    public bool? DynamicCode { get; set; }

    public string? ContextType { get; set; }

    public string? HarnessError { get; set; }

    public IList<ScenarioResult> Scenarios { get; set; } = new List<ScenarioResult>();

    /// <summary>2 if harnessError, else 1 if any scenario failed, else 0.</summary>
    public int ExitCode
    {
        get
        {
            if (HarnessError is not null)
                return 2;
            foreach (ScenarioResult s in Scenarios)
                if (s.Status == ScenarioStatus.Failed)
                    return 1;
            return 0;
        }
    }
}
