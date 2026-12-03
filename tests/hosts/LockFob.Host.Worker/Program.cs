// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Host.Worker;
using LockFob.HostScenarios;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

HostSettings settings = HostSettings.FromEnvironment();
if (settings.ResultsPath is null)
{
    Console.Error.WriteLine("Usage: set LOCKFOB_HOST_RESULTS=<report.json> [LOCKFOB_HOST_VARIANT=default] [LOCKFOB_HOST_FILTER=name;name]");
    return 2;
}

HostReport report;
try
{
    if (settings.Variant != "default")
    {
        report = HarnessFailure(settings, $"unknown LOCKFOB_HOST_VARIANT '{settings.Variant}' (expected default)");
    }
    else
    {
        var state = new WorkerState(settings);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder([]);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(o =>
        {
            o.ShutdownTimeout = TimeSpan.FromSeconds(10);
            // Worker.ShutdownCancelsWaits depends on the sequential stop in reverse registration order: the waiters
            // (registered after the holder) see their stopping token cancelled before the holder stops. Set
            // explicitly so a changed default cannot silently reorder the stop.
            o.ServicesStopConcurrently = false;
        });
        builder.Services.AddSingleton(state);

        // Registration order matters: the holder takes the locks before the waiters queue behind it.
        builder.Services.AddSingleton<IHostedService>(sp => new HolderService(state));
        for (int i = 0; i < WorkerState.WaiterCount; i++)
        {
            int index = i;
            builder.Services.AddSingleton<IHostedService>(sp => new WaiterService(state, index));
        }
        for (int i = 0; i < WorkerState.ContendingServiceCount; i++)
        {
            int index = i;
            builder.Services.AddSingleton<IHostedService>(sp => new ContendingService(state, index));
        }
        builder.Services.AddSingleton<IHostedService>(sp => new ScenarioService(state, sp.GetRequiredService<IHostApplicationLifetime>()));

        Exception? runFailure = null;
        using (IHost host = builder.Build())
        {
            try
            {
                await host.RunAsync();
            }
            catch (Exception ex)
            {
                runFailure = ex;
            }
        }

        if (state.Report is null)
        {
            report = HarnessFailure(settings, "the scenario service produced no report: " + (state.CoordinatorFailure ?? runFailure)?.ToString());
        }
        else
        {
            report = state.Report;
            if (settings.Filter is null || settings.Filter.Contains(ScenarioService.ShutdownCancelsWaitsName))
                report.Scenarios.Add(await ScenarioService.CheckShutdownAsync(state, runFailure));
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
    Host = "Worker",
    Variant = settings.Variant,
    Framework = RuntimeFacts.Framework,
    Architecture = RuntimeFacts.Architecture,
    IsBrowser = RuntimeFacts.IsBrowser,
    IsMultithreaded = RuntimeFacts.IsMultithreaded,
    LibraryTarget = RuntimeFacts.LibraryTarget,
    DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
    HarnessError = error,
};
