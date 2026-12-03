// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Host.Worker;

/// <summary>State shared by the coordinator and the worker services of one host run.</summary>
internal sealed class WorkerState
{
    public const int ContendingServiceCount = 4;
    public const int AcquisitionsPerService = 500;
    public const int WaiterCount = 8;

    public WorkerState(HostSettings settings) => Settings = settings;

    public HostSettings Settings { get; }

    // ---- Worker.ContendingServices ----
    public AsyncLock ContentionLock { get; } = new();

    public AsyncReaderWriterLock ContentionRw { get; } = new();

    public AsyncKeyedLock<int> ContentionKeyed { get; } = new();

    public int InsideLock;
    public int InsideWriters;
    public int InsideReaders;
    public int[] InsideKey { get; } = new int[4];
    public int CompletedAcquisitions;
    public ErrorBag ContentionErrors { get; } = new();
    public TaskCompletionSource ContentionStart { get; } = NewSignal();
    public CountdownSignal ContentionDone { get; } = new(ContendingServiceCount);

    // ---- Worker.ShutdownCancelsWaits ----
    public AsyncLock ShutdownLock { get; } = new();

    public AsyncReaderWriterLock ShutdownRw { get; } = new();

    public TaskCompletionSource HolderReady { get; } = NewSignal();
    public CountdownSignal WaitersQueued { get; } = new(WaiterCount);
    public CountdownSignal WaitersDone { get; } = new(WaiterCount);
    public ErrorBag ShutdownErrors { get; } = new();
    public int Cancelled;
    public bool HolderReleasedAfterStop;
    public bool HolderReleased;

    // ---- Coordinator results ----
    public HostReport? Report { get; set; }

    public Exception? CoordinatorFailure { get; set; }

    public static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Thread-safe list of failure messages.</summary>
internal sealed class ErrorBag
{
    private readonly List<string> _errors = [];

    public void Add(string error)
    {
        lock (_errors)
            _errors.Add(error);
    }

    public string? Summary()
    {
        lock (_errors)
            return _errors.Count == 0 ? null : string.Join("; ", _errors.Take(5)) + (_errors.Count > 5 ? $" (+{_errors.Count - 5} more)" : "");
    }
}

/// <summary>Completes when it was signalled the given number of times.</summary>
internal sealed class CountdownSignal(int count)
{
    private readonly TaskCompletionSource _tcs = WorkerState.NewSignal();
    private int _remaining = count;

    public Task Task => _tcs.Task;

    public void Signal()
    {
        if (Interlocked.Decrement(ref _remaining) == 0)
            _tcs.TrySetResult();
    }
}
