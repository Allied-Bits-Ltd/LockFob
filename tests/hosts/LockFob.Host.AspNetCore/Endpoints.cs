// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LockFob.HostScenarios;

namespace LockFob.Host.AspNetCore;

/// <summary>The server contract's endpoints (listed in Program.cs).</summary>
internal static class Endpoints
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static void Map(WebApplication app)
    {
        app.MapGet("/ready", () => Results.Ok());

        app.MapPost("/scenario/{name}", RunCommonScenarioAsync);

        app.MapPost("/begin/{name}", (string name, int n, ServerState state) =>
        {
            LoadScenario? s = state.FindLoad(name);
            if (s is null)
                return Results.NotFound($"no load scenario {name}");
            s.Begin(n);
            return Results.Ok();
        });

        app.MapPost("/burst/{name}", async (string name, int i, HttpContext context, IHttpContextAccessor accessor, ServerState state) =>
        {
            LoadScenario? s = state.FindLoad(name);
            if (s is null)
                return Results.NotFound($"no load scenario {name}");
            await s.RunBurstAsync(i, context, accessor).ConfigureAwait(false);
            return Results.Ok();
        });

        app.MapGet("/status/{name}", (string name, ServerState state) =>
        {
            LoadScenario? s = state.FindLoad(name);
            return s is null
                ? Results.NotFound($"no load scenario {name}")
                : Results.Text(string.Create(CultureInfo.InvariantCulture, $"{{\"queued\":{s.Queued},\"ended\":{s.Ended}}}"), "application/json");
        });

        app.MapPost("/release/{name}", (string name, ServerState state) =>
        {
            if (name != state.Aborted.Name)
                return Results.NotFound($"no holder in {name}");
            state.Aborted.Release();
            return Results.Ok();
        });

        app.MapPost("/finish/{name}", async (string name, HttpRequest request, ServerState state) =>
        {
            LoadScenario? s = state.FindLoad(name);
            return s is null ? Results.NotFound($"no load scenario {name}") : await FinishAsync(s, request, state).ConfigureAwait(false);
        });

        app.MapPost("/check/aborted", (HttpRequest request, ServerState state) => FinishAsync(state.Aborted, request, state));

        app.MapGet("/report", (ServerState state) => Results.Text(HostReportWriter.ToJson(state.BuildReport()), "application/json"));

        app.MapPost("/shutdown", (IHostApplicationLifetime lifetime) =>
        {
            lifetime.StopApplication();
            return Results.Ok();
        });
    }

    /// <summary>Runs one common scenario inside the request through the ScenarioRunner and records it.</summary>
    private static async Task<IResult> RunCommonScenarioAsync(string name, HttpContext context, IHttpContextAccessor accessor, ServerState state)
    {
        IScenario? scenario = null;
        foreach (IScenario s in CommonScenarios.All)
            if (s.Name == name)
                scenario = s;
        if (scenario is null)
            return Results.NotFound($"no common scenario {name}");

        var env = new ScenarioEnvironment(
            () =>
            {
                Check.True(SynchronizationContext.Current is null, "SynchronizationContext.Current is null");
                Check.True(ReferenceEquals(accessor.HttpContext, context), "IHttpContextAccessor.HttpContext is the request's");
            },
            isSingleThreaded: false,
            canBlockThreads: true);
        HostReport one = await ScenarioRunner.RunAsync(state.Host, state.Variant, env, [scenario], [name]).ConfigureAwait(false);
        state.ObserveContext(one.ContextType);
        ScenarioResult result = one.Scenarios[0];
        state.Record(result);
        return Results.Json(result, s_json);
    }

    private static async Task<IResult> FinishAsync(LoadScenario scenario, HttpRequest request, ServerState state)
    {
        using var reader = new StreamReader(request.Body);
        string clientProblems = await reader.ReadToEndAsync(request.HttpContext.RequestAborted).ConfigureAwait(false);
        ScenarioResult? result = scenario.Finish(clientProblems);
        if (result is null)
            return Results.Conflict($"{scenario.Name} was already finished");
        state.Record(result);
        return Results.Json(result, s_json);
    }
}
