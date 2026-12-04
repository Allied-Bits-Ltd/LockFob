// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace LockFob.Stress;

/// <summary>Where scenario code runs; every task a scenario starts (workers and forks) goes through <see cref="Start"/>.</summary>
internal abstract class RunContext : IDisposable
{
    public abstract string Name { get; }

    /// <summary>Creates a fresh context for one scenario.</summary>
    public static RunContext Create(string kind) => kind switch
    {
        "none" => new ThreadPoolContext(),
        "single" => new SingleThreadContext(),
        "scheduler" => new SchedulerContext(),
        _ => throw new ArgumentException($"Unknown context '{kind}' (expected none|single|scheduler).", nameof(kind)),
    };

    /// <summary>Starts <paramref name="body"/> in this context; awaits inside it resume in the same context.</summary>
    public abstract Task Start(Func<Task> body);

    public virtual void Dispose()
    {
    }

    /// <summary>No context: thread-pool tasks, continuations run anywhere.</summary>
    private sealed class ThreadPoolContext : RunContext
    {
        public override string Name => "none";

        public override Task Start(Func<Task> body) => Task.Run(body);
    }

    /// <summary>A custom task scheduler (the concurrent side of a ConcurrentExclusiveSchedulerPair, max 4 at once).</summary>
    private sealed class SchedulerContext : RunContext
    {
        private readonly ConcurrentExclusiveSchedulerPair _pair = new(TaskScheduler.Default, maxConcurrencyLevel: 4);

        public override string Name => "scheduler";

        public override Task Start(Func<Task> body) =>
            Task.Factory.StartNew(body, CancellationToken.None, TaskCreationOptions.DenyChildAttach, _pair.ConcurrentScheduler).Unwrap();

        public override void Dispose()
        {
            _pair.Complete();
            base.Dispose();
        }
    }

    /// <summary>A single-threaded SynchronizationContext: one dedicated thread runs every posted callback in order.</summary>
    private sealed class SingleThreadContext : RunContext
    {
        private readonly SingleThreadSynchronizationContext _sc = new();

        public override string Name => "single";

        public override Task Start(Func<Task> body)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sc.Post(
                _ =>
                {
                    Task t;
                    try
                    {
                        t = body();
                    }
                    catch (Exception ex)
                    {
                        _ = tcs.TrySetException(ex);
                        return;
                    }

                    _ = t.ContinueWith(
                        c =>
                        {
                            if (c.IsFaulted)
                            {
                                _ = tcs.TrySetException(c.Exception!.InnerExceptions);
                            }
                            else if (c.IsCanceled)
                            {
                                _ = tcs.TrySetCanceled();
                            }
                            else
                            {
                                _ = tcs.TrySetResult();
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                },
                null);
            return tcs.Task;
        }

        public override void Dispose()
        {
            _sc.Dispose();
            base.Dispose();
        }
    }
}

/// <summary>Runs every posted callback on one dedicated thread, with itself installed as the current context.</summary>
internal sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
    private readonly Thread _thread;

    public SingleThreadSynchronizationContext()
    {
        _thread = new Thread(Pump) { IsBackground = true, Name = "stress-single-context" };
        _thread.Start();
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // Completed: late continuations after the scenario finished run on the pool instead.
            _ = ThreadPool.UnsafeQueueUserWorkItem(s => d(s), state, preferLocal: false);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("Synchronous Send is not supported by the stress context.");

    public override SynchronizationContext CreateCopy() => this;

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (Thread.CurrentThread != _thread)
        {
            _ = _thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private void Pump()
    {
        SetSynchronizationContext(this);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            callback(state);
        }
    }
}

/// <summary>
/// Thread-pool starvation (<c>--starve</c>): min threads 2/2, plus blocking work items (sleeps that re-queue
/// themselves). A dedicated thread tops the number of blocking items up as the pool grows (target: all pool threads
/// but one, capped), so the pool's thread injection never catches up and the starvation does not fade.
/// </summary>
internal sealed class Starver : IDisposable
{
    private const int MaxItems = 512;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _topUp;
    private int _items;
    private int _blocked;

    public Starver()
    {
        MinThreadsSet = ThreadPool.SetMinThreads(2, 2);
        _topUp = new Thread(TopUp) { IsBackground = true, Name = "stress-starver" };
        _topUp.Start();
    }

    /// <summary>Whether <see cref="ThreadPool.SetMinThreads"/> accepted 2/2.</summary>
    public bool MinThreadsSet { get; }

    /// <summary>Blocking items currently sleeping on a pool thread.</summary>
    public int Blocked => Volatile.Read(ref _blocked);

    /// <summary>Blocking items alive (queued or sleeping).</summary>
    public int Items => Volatile.Read(ref _items);

    public void Dispose()
    {
        _stop.Cancel();
        _ = _topUp.Join(TimeSpan.FromSeconds(5));
    }

    private static int Target() =>
        Math.Min(MaxItems, Math.Max(Environment.ProcessorCount + 2, ThreadPool.ThreadCount - 1));

    private void TopUp()
    {
        do
        {
            int target = Target();
            while (Volatile.Read(ref _items) < target)
            {
                _ = Interlocked.Increment(ref _items);
                Queue();
            }
        }
        while (!_stop.Token.WaitHandle.WaitOne(250));
    }

    private void Queue() => _ = ThreadPool.QueueUserWorkItem(_ => Block());

    private void Block()
    {
        if (_stop.IsCancellationRequested)
        {
            _ = Interlocked.Decrement(ref _items);
            return;
        }

        _ = Interlocked.Increment(ref _blocked);
        Thread.Sleep(Random.Shared.Next(200, 2000));
        _ = Interlocked.Decrement(ref _blocked);
        Queue();
    }
}
