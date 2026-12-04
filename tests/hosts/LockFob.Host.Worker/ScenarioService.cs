// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;
using Microsoft.Extensions.Hosting;

namespace LockFob.Host.Worker;

/// <summary>
/// The coordinator: runs the common scenarios and Worker.ContendingServices from ExecuteAsync, queues the shutdown
/// scenario's waits and then stops the application. The shutdown scenario's result is produced after the host stopped.
/// </summary>
internal sealed class ScenarioService(WorkerState state, IHostApplicationLifetime lifetime) : BackgroundService
{
    public const string ContendingServicesName = "Worker.ContendingServices";
    public const string ShutdownCancelsWaitsName = "Worker.ShutdownCancelsWaits";

    public static readonly ScenarioEnvironment Environment = new(
        () => Check.True(SynchronizationContext.Current is null, "SynchronizationContext.Current is null"),
        isSingleThreaded: false,
        canBlockThreads: true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Do not run scenarios inside the host's startup call.
            await Task.Yield();

            HostReport report = await ScenarioRunner.RunAsync("Worker", "default", Environment, CommonScenarios.All, state.Settings.Filter)
                .ConfigureAwait(false);
            if (Wanted(ContendingServicesName))
            {
                HostReport contending = await ScenarioRunner.RunAsync("Worker", "default", Environment,
                    [new Scenario(ContendingServicesName, ContendingServicesAsync)]).ConfigureAwait(false);
                foreach (ScenarioResult s in contending.Scenarios)
                    report.Scenarios.Add(s);
            }
            state.Report = report;

            // Shutdown phase 1: wait until every wait is queued behind the holder, then stop the application.
            using (var watchdog = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                await Task.WhenAny(state.WaitersQueued.Task, Task.Delay(TimeSpan.FromSeconds(30), watchdog.Token)).ConfigureAwait(false);
                // Do not leave the watchdog timer running once the waiters are queued.
                watchdog.Cancel();
            }
            if (!state.WaitersQueued.Task.IsCompleted)
                state.ShutdownErrors.Add("the waiters were not all queued within 30 s");
        }
        catch (Exception ex)
        {
            state.CoordinatorFailure = ex;
        }
        finally
        {
            lifetime.StopApplication();
        }
    }

    private bool Wanted(string name) => state.Settings.Filter is null || state.Settings.Filter.Contains(name);

    private async Task ContendingServicesAsync(ScenarioEnvironment env, CancellationToken ct)
    {
        env.AssertContext();
        state.ContentionStart.TrySetResult();
        await state.ContentionDone.Task.WaitAsync(ct).ConfigureAwait(false);
        env.AssertContext();

        string? errors = state.ContentionErrors.Summary();
        Check.True(errors is null, errors ?? "");
        Check.Equal(WorkerState.ContendingServiceCount * WorkerState.AcquisitionsPerService, Volatile.Read(ref state.CompletedAcquisitions), "completed acquisitions");
        Check.False(state.ContentionLock.IsHeld, "AsyncLock held after the services finished");
        Check.False(state.ContentionRw.IsReadHeld || state.ContentionRw.IsWriteHeld, "AsyncReaderWriterLock held after the services finished");
        for (int k = 0; k < state.InsideKey.Length; k++)
            Check.False(state.ContentionKeyed.IsHeld(k), $"key {k} held after the services finished");
    }

    /// <summary>The post-shutdown checks of Worker.ShutdownCancelsWaits. <paramref name="runFailure"/> is the exception host.RunAsync threw, if any.</summary>
    public static Task<ScenarioResult> CheckShutdownAsync(WorkerState state, Exception? runFailure)
    {
        var scenario = new Scenario(ShutdownCancelsWaitsName, (_, _) =>
        {
            Check.True(runFailure is null, "the host did not stop cleanly within the shutdown timeout: " + runFailure);
            Check.True(state.CoordinatorFailure is null, "coordinator failed: " + state.CoordinatorFailure);
            string? errors = state.ShutdownErrors.Summary();
            Check.True(errors is null, errors ?? "");
            Check.Equal(WorkerState.WaiterCount, Volatile.Read(ref state.Cancelled), "waits that ended in OperationCanceledException");
            Check.True(state.HolderReleased, "the holder released");

            Check.False(state.ShutdownLock.IsHeld, "AsyncLock held after stop");
            Check.True(state.ShutdownLock.TryLock(out AsyncLock.Releaser l), "TryLock after stop");
            l.Dispose();
            Check.False(state.ShutdownRw.IsReadHeld, "read flag set after stop");
            Check.False(state.ShutdownRw.IsWriteHeld, "write flag set after stop");
            Check.True(state.ShutdownRw.TryWriteLock(out AsyncReaderWriterLock.WriteReleaser w), "TryWriteLock after stop");
            w.Dispose();
            return Task.CompletedTask;
        });
        return RunOne(scenario);
    }

    private static async Task<ScenarioResult> RunOne(IScenario scenario)
    {
        HostReport r = await ScenarioRunner.RunAsync("Worker", "default", Environment, [scenario]).ConfigureAwait(false);
        return r.Scenarios[0];
    }
}
