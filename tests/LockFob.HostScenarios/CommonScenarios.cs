// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>
/// Scenarios every host runs, for all four primitives. Rules: no <c>ConfigureAwait(false)</c> (every await resumes
/// on the host's context), <see cref="ScenarioEnvironment.AssertContext"/> after every await, exclusion counters
/// checked inside every critical section, and each scenario ends with a clean-state check followed by a synchronous
/// try-acquire that must succeed (proving no waiter was left behind).
/// </summary>
public static partial class CommonScenarios
{
    private const int Workers = 4;
    private const int Rounds = 10;

    /// <summary>A wait that is expected to time out.</summary>
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(20);

    private static readonly IScenario[] s_all =
    [
        new Scenario("AsyncLock.Contention", AsyncLockContentionAsync),
        new Scenario("AsyncLock.CancelAndTimeout", AsyncLockCancelAndTimeoutAsync),
        new Scenario("AsyncLock.CrossThreadRelease", AsyncLockCrossThreadReleaseAsync),
        new Scenario("AsyncLock.TryLockWhileHeld", AsyncLockTryLockWhileHeldAsync),
        new Scenario("ReaderWriter.Mixed", ReaderWriterMixedAsync),
        new Scenario("ReaderWriter.UpgradeDowngrade", ReaderWriterUpgradeDowngradeAsync),
        new Scenario("ReaderWriter.CancelAndTimeout", ReaderWriterCancelAndTimeoutAsync),
        new Scenario("ReaderWriter.CrossThreadRelease", ReaderWriterCrossThreadReleaseAsync),
        new Scenario("Keyed.Contention", KeyedContentionAsync),
        new Scenario("Keyed.CancelAndTimeout", KeyedCancelAndTimeoutAsync),
        new Scenario("Keyed.CrossThreadRelease", KeyedCrossThreadReleaseAsync),
        new Scenario("Reentrant.Nesting", ReentrantNestingAsync),
        new Scenario("Reentrant.CancelAndTimeout", ReentrantCancelAndTimeoutAsync),
        new Scenario("Reentrant.CrossThreadRelease", ReentrantCrossThreadReleaseAsync),
    ];

    private static readonly string[] s_names = Array.ConvertAll(s_all, s => s.Name);

    /// <summary>All common scenarios, in catalog order.</summary>
    public static IReadOnlyList<IScenario> All => s_all;

    /// <summary>The names of <see cref="All"/>, in catalog order.</summary>
    public static IReadOnlyList<string> Names => s_names;

    private static Task RunWorkers(Func<int, Task> worker)
    {
        var tasks = new Task[Workers];
        for (int i = 0; i < Workers; i++)
            tasks[i] = worker(i);
        return Task.WhenAll(tasks);
    }
}
