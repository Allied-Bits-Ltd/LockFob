// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// ASP.NET Core host. Listens (Kestrel) on the URL in LOCKFOB_HOST_URL and implements the server contract that the
// orchestrator's ServerLauncher drives:
//   GET  /ready                  200 once the app is serving.
//   POST /scenario/{name}        runs one common scenario inside the request; 200 with the ScenarioResult JSON.
//   POST /burst/{name}?i={n}     one participant of a load scenario.
//   GET  /report                 the full HostReport JSON accumulated so far (contextType = the context observed
//                                inside requests).
//   POST /shutdown               stops the app; the process then exits with the report's exit code.
// Endpoints added for the load scenarios (beyond the contract above):
//   POST /begin/{name}?n={n}     starts a load scenario that expects n burst requests (StarvedPool sets
//                                ThreadPool.SetMinThreads(2, 2) here; AbortedRequests takes the holder here).
//   GET  /status/{name}          {"queued":q,"ended":e}: waits queued behind the holder and burst requests ended.
//   POST /release/{name}         releases the holder of AbortedRequests.
//   POST /finish/{name}          finalises and records a load scenario; the request body (text) carries the
//                                launcher's client-side problems, if any, into the scenario's message.
//   POST /check/aborted          finalises and records AspNetCore.AbortedRequests (IsHeld false, TryLock succeeds,
//                                every aborted wait ended in OperationCanceledException).

using LockFob.Host.AspNetCore;
using LockFob.HostScenarios;

string? url = Environment.GetEnvironmentVariable("LOCKFOB_HOST_URL");
if (string.IsNullOrWhiteSpace(url))
{
    Console.Error.WriteLine("Usage: set LOCKFOB_HOST_URL=http://127.0.0.1:<port> [LOCKFOB_HOST_VARIANT=default]");
    return 2;
}

HostSettings settings = HostSettings.FromEnvironment();
var state = new ServerState("AspNetCore", settings.Variant);
if (settings.Variant != "default")
    state.SetHarnessError($"unknown LOCKFOB_HOST_VARIANT '{settings.Variant}' (expected default)");

try
{
    WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
    });
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.WebHost.UseUrls(url);
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton(state);

    WebApplication app = builder.Build();
    Endpoints.Map(app);
    await app.RunAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine("The AspNetCore host failed: " + ex);
    return 2;
}

return state.BuildReport().ExitCode;
