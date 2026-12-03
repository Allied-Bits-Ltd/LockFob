// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

using LockFob.HostScenarios;

namespace LockFob.Tests;

/// <summary>
/// Ruling R11: the primitives make no assumption about the context their callers run in. The shared host scenarios
/// (<see cref="CommonScenarios"/>: contention, cancellation, timeout, hand-off, nesting/upgrade for every primitive) run
/// under a single-threaded <see cref="SynchronizationContext"/> and under a non-default <see cref="TaskScheduler"/>;
/// every continuation must come back to that context, and every scenario must complete (bounded).
/// </summary>
public class ContextTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task R11_FullSuiteScenarios_UnderSingleThreadedContext()
    {
        HostReport? report = null;
        var run = SingleThreadedSynchronizationContext.Run(async context =>
            report = await ScenarioRunner.RunAsync("ContextTests", "single-threaded", new ScenarioEnvironment(() =>
            {
                Check.True(SynchronizationContext.Current == context, "on the single-threaded context");
                Check.Equal(context.ThreadId, Environment.CurrentManagedThreadId, "on the context's thread");
            }, isSingleThreaded: false, canBlockThreads: false), CommonScenarios.All));

        Assert.True(await TestUtil.CompletesWithin(run, s_bound));
        await run;
        AssertAllPassed(report);
    }

    [Fact]
    public async Task R11_FullSuiteScenarios_UnderCustomTaskScheduler()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        var scheduler = pair.ExclusiveScheduler;
        var run = Task.Factory.StartNew(
            () => ScenarioRunner.RunAsync("ContextTests", "exclusive-scheduler", new ScenarioEnvironment(() =>
            {
                Check.True(TaskScheduler.Current == scheduler, "on the exclusive scheduler");
                Check.True(SynchronizationContext.Current is null, "no synchronization context");
            }, isSingleThreaded: false, canBlockThreads: true), CommonScenarios.All),
            CancellationToken.None,
            TaskCreationOptions.None,
            scheduler).Unwrap();

        Assert.True(await TestUtil.CompletesWithin(run, s_bound));
        AssertAllPassed(await run);

        pair.Complete();
        Assert.True(await TestUtil.CompletesWithin(pair.Completion, s_bound));
    }

    private static void AssertAllPassed(HostReport? report)
    {
        Assert.NotNull(report);
        Assert.Equal(CommonScenarios.Names, report.Scenarios.Select(s => s.Name));
        Assert.All(report.Scenarios, s => Assert.True(s.Status == ScenarioStatus.Passed, $"{s.Name}: {s.Status} {s.Message}"));
    }
}

/// <summary>
/// A minimal single-threaded <see cref="SynchronizationContext"/>: posted callbacks run one at a time, in order, on
/// one dedicated thread that pumps until the body's task completes.
/// </summary>
internal sealed class SingleThreadedSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly object _gate = new();
    private bool _completed;

    private SingleThreadedSynchronizationContext()
    {
    }

    /// <summary>Gets the managed thread id of the pumping thread.</summary>
    internal int ThreadId { get; private set; }

    /// <summary>
    /// Runs <paramref name="body"/> on a new thread under a new context and pumps until its task completes. The
    /// returned task completes (on the thread pool) with the body's outcome.
    /// </summary>
    internal static Task Run(Func<SingleThreadedSynchronizationContext, Task> body)
    {
        var context = new SingleThreadedSynchronizationContext();
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            context.ThreadId = Environment.CurrentManagedThreadId;
            SetSynchronizationContext(context);
            Task task;
            try
            {
                task = body(context);
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                task = Task.FromException(ex);
            }

            _ = task.ContinueWith(_ => context.Complete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Exception? pumpFailure = context.Pump();

            if (pumpFailure is not null)
            {
                done.TrySetException(pumpFailure);
            }
            else if (task.IsFaulted)
            {
                done.TrySetException(task.Exception!.InnerExceptions);
            }
            else if (task.IsCanceled)
            {
                done.TrySetCanceled();
            }
            else
            {
                done.TrySetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "SingleThreadedSynchronizationContext",
        };
        thread.Start();
        return done.Task;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (_gate)
        {
            _queue.Enqueue((d, state));
            Monitor.Pulse(_gate);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("Synchronous Send is not supported by this test context.");

    public override SynchronizationContext CreateCopy() => this;

    private void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Runs posted callbacks until completed and drained; returns the first callback exception, if any.</summary>
    private Exception? Pump()
    {
        while (true)
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_gate)
            {
                while (_queue.Count == 0 && !_completed)
                {
                    Monitor.Wait(_gate);
                }

                if (_queue.Count == 0)
                {
                    return null;
                }

                item = _queue.Dequeue();
            }

            try
            {
                item.Callback(item.State);
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return ex;
            }
        }
    }
}
