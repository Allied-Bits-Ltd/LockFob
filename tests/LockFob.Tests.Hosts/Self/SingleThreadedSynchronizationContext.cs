// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Tests.Hosts.Self;

/// <summary>
/// A minimal single-threaded <see cref="SynchronizationContext"/> (same pattern as in LockFob.Tests): posted
/// callbacks run one at a time, in order, on one dedicated thread that pumps until the body's task completes.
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
    internal static Task<T> Run<T>(Func<SingleThreadedSynchronizationContext, Task<T>> body)
    {
        var context = new SingleThreadedSynchronizationContext();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            context.ThreadId = Environment.CurrentManagedThreadId;
            SetSynchronizationContext(context);
            Task<T> task;
            try
            {
                task = body(context);
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                task = Task.FromException<T>(ex);
            }

            _ = task.ContinueWith(_ => context.Complete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Exception? pumpFailure = context.Pump();

            if (pumpFailure is not null)
                done.TrySetException(pumpFailure);
            else if (task.IsFaulted)
                done.TrySetException(task.Exception!.InnerExceptions);
            else if (task.IsCanceled)
                done.TrySetCanceled();
            else
                done.TrySetResult(task.Result);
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
                    Monitor.Wait(_gate);

                if (_queue.Count == 0)
                    return null;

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
