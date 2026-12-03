// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Self;

public class CommonScenariosTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public void Names_AreExactlyTheCatalogList()
    {
        Assert.Equal(
            [
                "AsyncLock.Contention", "AsyncLock.CancelAndTimeout", "AsyncLock.CrossThreadRelease", "AsyncLock.TryLockWhileHeld",
                "ReaderWriter.Mixed", "ReaderWriter.UpgradeDowngrade", "ReaderWriter.CancelAndTimeout", "ReaderWriter.CrossThreadRelease",
                "Keyed.Contention", "Keyed.CancelAndTimeout", "Keyed.CrossThreadRelease",
                "Reentrant.Nesting", "Reentrant.CancelAndTimeout", "Reentrant.CrossThreadRelease",
            ],
            CommonScenarios.Names);
        Assert.Equal(CommonScenarios.Names, CommonScenarios.All.Select(s => s.Name));
    }

    [Fact]
    public async Task AllPass_OnThreadPool()
    {
        HostReport r = await Task.Run(() => ScenarioRunner.RunAsync("Self", "pool",
            new ScenarioEnvironment(() => Check.True(SynchronizationContext.Current is null, "no context"), false, true),
            CommonScenarios.All)).WaitAsync(Bound, TestContext.Current.CancellationToken);

        AssertAllPassed(r);
    }

    [Fact]
    public async Task AllPass_UnderSingleThreadedContext()
    {
        HostReport r = await SingleThreadedSynchronizationContext.Run(ctx =>
            ScenarioRunner.RunAsync("Self", "single", OnContextThread(ctx), CommonScenarios.All))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        AssertAllPassed(r);
    }

    [Theory]
    [InlineData("AsyncLock.CrossThreadRelease")]
    [InlineData("ReaderWriter.CrossThreadRelease")]
    [InlineData("Keyed.CrossThreadRelease")]
    [InlineData("Reentrant.CrossThreadRelease")]
    public async Task CrossThreadRelease_DetectsInlineResumption(string name)
    {
        IScenario[] scenario = [CommonScenarios.All.Single(s => s.Name == name)];

        // A correct single-threaded context: the waiter resumes later, on the context's own thread.
        HostReport good = await SingleThreadedSynchronizationContext.Run(ctx =>
            ScenarioRunner.RunAsync("Self", "single", OnContextThread(ctx), scenario))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        ScenarioResult ok = Assert.Single(good.Scenarios);
        Assert.True(ok.Status == ScenarioStatus.Passed, ok.Message);

        // A broken context whose Post runs callbacks inline: the waiter resumes on the releaser's pool thread,
        // inside its Dispose(). An AssertContext that checks the thread id catches it (the failure may come from the
        // main body's AssertContext as well, so this case alone does not prove the marker check; byFlag below does).
        HostReport byThread = await RunUnderInlineContext(broken => new ScenarioEnvironment(
            () => Check.Equal(broken.OwnerThreadId, Environment.CurrentManagedThreadId, "on the context's thread"),
            false, false), scenario);
        ScenarioResult s1 = Assert.Single(byThread.Scenarios);
        Assert.Equal(ScenarioStatus.Failed, s1.Status);
        Assert.StartsWith("on the context's thread", s1.Message, StringComparison.Ordinal);

        // Same broken context, but an AssertContext that only checks SynchronizationContext.Current (which the
        // inline Post does install): the scenario's own release-in-progress check still catches it.
        HostReport byFlag = await RunUnderInlineContext(broken => new ScenarioEnvironment(
            () => Check.True(SynchronizationContext.Current == broken, "on the context"),
            false, false), scenario);
        ScenarioResult s2 = Assert.Single(byFlag.Scenarios);
        Assert.Equal(ScenarioStatus.Failed, s2.Status);
        Assert.Contains("inline", s2.Message, StringComparison.Ordinal);
    }

    private static ScenarioEnvironment OnContextThread(SingleThreadedSynchronizationContext ctx) =>
        new(() =>
        {
            Check.True(SynchronizationContext.Current == ctx, "on the single-threaded context");
            Check.Equal(ctx.ThreadId, Environment.CurrentManagedThreadId, "on the context's thread");
        }, isSingleThreaded: false, canBlockThreads: false);

    /// <summary>
    /// Starts the scenarios on a dedicated thread with an <see cref="InlineSynchronizationContext"/> installed. The
    /// thread stays blocked until the run ends, so no pool thread can share its managed thread id meanwhile.
    /// </summary>
    private static Task<HostReport> RunUnderInlineContext(
        Func<InlineSynchronizationContext, ScenarioEnvironment> makeEnv, IReadOnlyList<IScenario> scenarios)
    {
        var done = new TaskCompletionSource<HostReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var context = new InlineSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(context);
                Task<HostReport> run = ScenarioRunner.RunAsync("Self", "broken", makeEnv(context), scenarios);
                SynchronizationContext.SetSynchronizationContext(null);
                done.TrySetResult(run.GetAwaiter().GetResult());
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "InlineSynchronizationContext owner",
        };
        thread.Start();
        return done.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    private static void AssertAllPassed(HostReport r)
    {
        Assert.Equal(CommonScenarios.Names, r.Scenarios.Select(s => s.Name));
        Assert.All(r.Scenarios, s => Assert.True(s.Status == ScenarioStatus.Passed, s.Name + ": " + s.Status + " " + s.Message));
    }

    /// <summary>
    /// Deliberately broken: <see cref="Post"/> runs the callback inline on the posting thread (installing itself as
    /// the current context meanwhile), as a context that never marshals would.
    /// </summary>
    private sealed class InlineSynchronizationContext : SynchronizationContext
    {
        /// <summary>Gets the managed thread id of the thread that created (and installed) this context.</summary>
        public int OwnerThreadId { get; } = Environment.CurrentManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state)
        {
            SynchronizationContext? old = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(old);
            }
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
