// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// Classic ASP.NET host, served by IIS Express (the orchestrator's IisExpressLauncher). Web.config maps every path to
// this handler, which implements the same server contract as the AspNetCore host (see its Program.cs), relative to
// the site root:
//   GET  /ready                  200 once the site is serving.
//   POST /scenario/{name}        runs one common scenario inside the request; 200 with the ScenarioResult JSON.
//   POST /begin/{name}?n={n}     starts a load scenario that expects n burst requests (AbortedRequests takes the
//                                holder here).
//   POST /burst/{name}?i={n}     one participant of a load scenario.
//   GET  /status/{name}          {"queued":q,"ended":e}: waits queued behind the holder and burst requests ended.
//   POST /release/{name}         releases the holder of Classic.AbortedRequests.
//   POST /finish/{name}          finalises and records a load scenario; the request body (text) carries the
//                                launcher's client-side problems, if any, into the scenario's message.
//   POST /check/aborted          finalises and records Classic.AbortedRequests.
//   GET  /report                 the full HostReport JSON accumulated so far (contextType = the context observed
//                                inside requests).
//   POST /shutdown               200 only: IIS Express does not exit on request; the launcher kills its process tree
//                                after fetching /report (and uses the report's exit code).
// Every request runs on ASP.NET's AspNetSynchronizationContext; the context check (RequestContext) requires that
// context and HttpContext.Current being the request's own after every await.

using System.Globalization;
using System.Net;
using System.Text;
using System.Web;
using System.Web.Script.Serialization;
using LockFob.HostScenarios;

namespace LockFob.Host.ClassicAspNet;

/// <summary>The single asynchronous handler of the site: routes the server contract's paths.</summary>
public sealed class ScenarioHandler : HttpTaskAsyncHandler
{
    public override async Task ProcessRequestAsync(HttpContext context)
    {
        ServerState state = SiteApplication.State;
        string path = context.Request.AppRelativeCurrentExecutionFilePath.TrimStart('~').Trim('/');
        int slash = path.IndexOf('/');
        string action = slash < 0 ? path : path.Substring(0, slash);
        string name = slash < 0 ? "" : path.Substring(slash + 1);
        bool post = context.Request.HttpMethod == "POST";
        bool get = context.Request.HttpMethod == "GET";

        switch (action)
        {
            case "ready" when get && name.Length == 0:
                Ok(context);
                return;

            case "scenario" when post:
                await RunCommonScenarioAsync(name, context, state);
                return;

            case "begin" when post:
            {
                LoadScenario? s = state.FindLoad(name);
                if (s is null)
                {
                    NotFound(context, $"no load scenario {name}");
                    return;
                }
                if (!TryGetInt(context, "n", out int n))
                    return;
                s.Begin(n);
                Ok(context);
                return;
            }

            case "burst" when post:
            {
                LoadScenario? s = state.FindLoad(name);
                if (s is null)
                {
                    NotFound(context, $"no load scenario {name}");
                    return;
                }
                if (!TryGetInt(context, "i", out int i))
                    return;
                await s.RunBurstAsync(i, context);
                Ok(context);
                return;
            }

            case "status" when get:
            {
                LoadScenario? s = state.FindLoad(name);
                if (s is null)
                    NotFound(context, $"no load scenario {name}");
                else
                    Write(context, HttpStatusCode.OK, "application/json", FormattableString.Invariant($"{{\"queued\":{s.Queued},\"ended\":{s.Ended}}}"));
                return;
            }

            case "release" when post:
                if (name != state.Aborted.Name)
                {
                    NotFound(context, $"no holder in {name}");
                    return;
                }
                state.Aborted.Release();
                Ok(context);
                return;

            case "finish" when post:
            {
                LoadScenario? s = state.FindLoad(name);
                if (s is null)
                    NotFound(context, $"no load scenario {name}");
                else
                    await FinishAsync(s, context, state);
                return;
            }

            case "check" when post && name == "aborted":
                await FinishAsync(state.Aborted, context, state);
                return;

            case "report" when get && name.Length == 0:
                Write(context, HttpStatusCode.OK, "application/json", HostReportWriter.ToJson(state.BuildReport()));
                return;

            case "shutdown" when post && name.Length == 0:
                Ok(context);
                return;

            default:
                NotFound(context, $"no endpoint {context.Request.HttpMethod} /{path}");
                return;
        }
    }

    /// <summary>Runs one common scenario inside the request through the ScenarioRunner and records it.</summary>
    private static async Task RunCommonScenarioAsync(string name, HttpContext context, ServerState state)
    {
        IScenario? scenario = null;
        foreach (IScenario s in CommonScenarios.All)
            if (s.Name == name)
                scenario = s;
        if (scenario is null)
        {
            NotFound(context, $"no common scenario {name}");
            return;
        }

        var env = new ScenarioEnvironment(
            () =>
            {
                string? problem = RequestContext.Problem(context);
                Check.True(problem is null, problem ?? "");
            },
            isSingleThreaded: false,
            // Blocking the request's context would deadlock continuations posted to it.
            canBlockThreads: false);
        HostReport one = await ScenarioRunner.RunAsync(state.Host, state.Variant, env, [scenario], [name]);
        state.ObserveContext(one.ContextType);
        ScenarioResult result = one.Scenarios[0];
        state.Record(result);
        WriteResult(context, result);
    }

    private static async Task FinishAsync(LoadScenario scenario, HttpContext context, ServerState state)
    {
        string clientProblems;
        using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            clientProblems = await reader.ReadToEndAsync();
        ScenarioResult? result = scenario.Finish(clientProblems);
        if (result is null)
        {
            Write(context, HttpStatusCode.Conflict, "text/plain", $"{scenario.Name} was already finished");
            return;
        }
        state.Record(result);
        WriteResult(context, result);
    }

    private static bool TryGetInt(HttpContext context, string parameter, out int value)
    {
        if (int.TryParse(context.Request.QueryString[parameter], NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        Write(context, HttpStatusCode.BadRequest, "text/plain", $"query parameter {parameter} is missing or not an integer");
        return false;
    }

    private static void WriteResult(HttpContext context, ScenarioResult result)
    {
        var json = new JavaScriptSerializer().Serialize(new Dictionary<string, object?>
        {
            ["name"] = result.Name,
            ["status"] = result.Status.ToString().ToLowerInvariant(),
            ["durationMs"] = result.DurationMs,
            ["message"] = result.Message,
        });
        Write(context, HttpStatusCode.OK, "application/json", json);
    }

    private static void Ok(HttpContext context) => context.Response.StatusCode = (int)HttpStatusCode.OK;

    private static void NotFound(HttpContext context, string message) => Write(context, HttpStatusCode.NotFound, "text/plain", message);

    private static void Write(HttpContext context, HttpStatusCode status, string contentType, string body)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = contentType;
        context.Response.ContentEncoding = Encoding.UTF8;
        context.Response.Write(body);
    }
}
