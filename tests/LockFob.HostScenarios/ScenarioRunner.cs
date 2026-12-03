// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;

namespace LockFob.HostScenarios;

/// <summary>
/// Runs scenarios sequentially and reports each as passed, failed or skipped.
/// </summary>
/// <remarks>
/// The per-scenario watchdog only interrupts a scenario that yields: a scenario body that blocks synchronously
/// before its first await never returns its task, so the watchdog cannot start and the runner is stuck with it.
/// The host-process timeout of the orchestrator covers that case.
/// </remarks>
public static class ScenarioRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Runs scenarios sequentially on the caller's context, each under a watchdog timeout.</summary>
    public static async Task<HostReport> RunAsync(string host, string variant, ScenarioEnvironment env,
        IReadOnlyList<IScenario> scenarios, IReadOnlyCollection<string>? filter = null, TimeSpan? perScenarioTimeout = null)
    {
        TimeSpan timeout = perScenarioTimeout ?? DefaultTimeout;
        var report = new HostReport
        {
            Host = host,
            Variant = variant,
            Framework = RuntimeFacts.Framework,
            Architecture = RuntimeFacts.Architecture,
            IsBrowser = RuntimeFacts.IsBrowser,
            IsMultithreaded = RuntimeFacts.IsMultithreaded,
            LibraryTarget = RuntimeFacts.LibraryTarget,
            DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
            ContextType = SynchronizationContext.Current?.GetType().FullName,
        };

        foreach (IScenario scenario in scenarios)
        {
            if (filter is not null && !filter.Contains(scenario.Name))
                continue;
            report.Scenarios.Add(await RunOneAsync(scenario, env, timeout).ConfigureAwait(true));
        }
        return report;
    }

    private static async Task<ScenarioResult> RunOneAsync(IScenario scenario, ScenarioEnvironment env, TimeSpan timeout)
    {
        var result = new ScenarioResult { Name = scenario.Name };
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource();
        using var delayCts = new CancellationTokenSource();
        try
        {
            string? skip = (scenario as Scenario)?.SkipWhen?.Invoke(env);
            if (skip is not null)
            {
                result.Status = ScenarioStatus.Skipped;
                result.Message = skip;
                return result;
            }

            Task run = scenario.RunAsync(env, cts.Token);
            Task winner = await Task.WhenAny(run, Task.Delay(timeout, delayCts.Token)).ConfigureAwait(true);
            if (winner != run)
            {
                cts.Cancel();
                result.Status = ScenarioStatus.Failed;
                result.Message = TimeoutMessage(timeout);
                // Observe a late fault so it does not surface as an unobserved task exception.
                _ = run.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            else
            {
                delayCts.Cancel();
                await run.ConfigureAwait(true);
                result.Status = ScenarioStatus.Passed;
            }
        }
        catch (ScenarioFailedException ex)
        {
            result.Status = ScenarioStatus.Failed;
            result.Message = ex.Message;
        }
        catch (Exception ex)
        {
            result.Status = ScenarioStatus.Failed;
            result.Message = ex.GetType().Name + ": " + ex.Message;
        }
        result.DurationMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private static string TimeoutMessage(TimeSpan timeout) =>
        timeout >= TimeSpan.FromSeconds(1)
            ? "timed out after " + ((long)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s"
            : "timed out after " + ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + " ms";
}
