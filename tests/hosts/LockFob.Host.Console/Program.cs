// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime;
using LockFob.Host.Console;
using LockFob.HostScenarios;

HostSettings settings = HostSettings.FromEnvironment();
string[] variants = ["default", "servergc", "restricted-pool"];
if (settings.ResultsPath is null)
{
    Console.Error.WriteLine("Usage: set LOCKFOB_HOST_RESULTS=<report.json> [LOCKFOB_HOST_VARIANT=default|servergc|restricted-pool]");
    Console.Error.WriteLine("       [LOCKFOB_HOST_FILTER=name;name] [LOCKFOB_HOST_DIAG=hang|crash|drop:<scenario>]");
    return 2;
}

HostReport report;
try
{
    if (settings.Diag == "hang")
        Thread.Sleep(Timeout.Infinite);

    if (Array.IndexOf(variants, settings.Variant) < 0)
    {
        report = HarnessFailure(settings, $"unknown LOCKFOB_HOST_VARIANT '{settings.Variant}' (expected {string.Join(", ", variants)})");
    }
    else if (settings.Diag is not null && settings.Diag != "crash" && !settings.Diag.StartsWith("drop:", StringComparison.Ordinal))
    {
        report = HarnessFailure(settings, $"unknown LOCKFOB_HOST_DIAG '{settings.Diag}' (expected hang, crash or drop:<scenario>)");
    }
    else if (settings.Variant == "servergc" && !GCSettings.IsServerGC)
    {
        report = HarnessFailure(settings, "variant servergc but server GC is off");
    }
    else
    {
        var env = new ScenarioEnvironment(
            () => Check.True(SynchronizationContext.Current is null, "SynchronizationContext.Current is null"),
            isSingleThreaded: false,
            canBlockThreads: true);
        var scenarios = new List<IScenario>(CommonScenarios.All) { ConsoleScenarios.ParallelContention(settings.Variant) };
        report = await ScenarioRunner.RunAsync("Console", settings.Variant, env, scenarios, settings.Filter);

        if (ConsoleScenarios.Note is not null)
        {
            foreach (ScenarioResult s in report.Scenarios)
                if (s.Name == ConsoleScenarios.ParallelContentionName && s.Message is null)
                    s.Message = ConsoleScenarios.Note;
        }

        if (settings.Diag == "crash")
            Environment.FailFast("LOCKFOB_HOST_DIAG=crash");

        if (settings.Diag is not null && settings.Diag.StartsWith("drop:", StringComparison.Ordinal))
        {
            string dropped = settings.Diag.Substring("drop:".Length);
            for (int i = report.Scenarios.Count - 1; i >= 0; i--)
                if (report.Scenarios[i].Name == dropped)
                    report.Scenarios.RemoveAt(i);
        }
    }
}
catch (Exception ex)
{
    report = HarnessFailure(settings, ex.ToString());
}

try
{
    HostReportWriter.WriteToFile(report, settings.ResultsPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine("Could not write the host report to " + settings.ResultsPath + ": " + ex);
    return 2;
}
return report.ExitCode;

static HostReport HarnessFailure(HostSettings settings, string error) => new()
{
    Host = "Console",
    Variant = settings.Variant,
    Framework = RuntimeFacts.Framework,
    Architecture = RuntimeFacts.Architecture,
    IsBrowser = RuntimeFacts.IsBrowser,
    IsMultithreaded = RuntimeFacts.IsMultithreaded,
    LibraryTarget = RuntimeFacts.LibraryTarget,
    DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
    HarnessError = error,
};
