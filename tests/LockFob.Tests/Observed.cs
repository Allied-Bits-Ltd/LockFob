// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.CompilerServices;

namespace LockFob.Tests;

/// <summary>
/// A pending acquisition as tests observe it: its status is read from the <see cref="ValueTask{TResult}"/> itself,
/// so a grant, cancellation or timeout is visible the moment it happens. (A <see cref="Task{TResult}"/> made with
/// <c>AsTask()</c> from a pending pooled acquisition completes one thread-pool hop later, which would make "not yet
/// granted" assertions pass vacuously.) The result is read at most once, by <see cref="Task"/> (await, Result).
/// </summary>
/// <typeparam name="T">The handle type.</typeparam>
internal sealed class Observed<T> : IObserved
{
    private readonly ValueTask<T> _value;
    private Task<T>? _task;

    public Observed(ValueTask<T> value)
    {
        _value = value;
        Source = ObservedExtensions.SourceOf(value);
    }

    public bool IsCompleted => Snapshot() != TaskStatus.WaitingForActivation;

    public bool IsCompletedSuccessfully => Snapshot() == TaskStatus.RanToCompletion;

    public bool IsCanceled => Snapshot() == TaskStatus.Canceled;

    public bool IsFaulted => Snapshot() == TaskStatus.Faulted;

    public TaskStatus Status => Snapshot();

    /// <summary>The acquisition as a task. Reads the result (once): the first access consumes the value task.</summary>
    public Task<T> Task => _task ??= _value.AsTask();

    public T Result => Task.Result;

    public AggregateException? Exception => IsCompleted ? Task.Exception : null;

    public TaskAwaiter<T> GetAwaiter() => Task.GetAwaiter();

    /// <summary>
    /// The value task's own status while it can still be read; once a task made from it has completed, that task's.
    /// (Reading the value task fails only while that task is reading its result, i.e. completing.)
    /// </summary>
    private TaskStatus Snapshot()
    {
        if (_task is { IsCompleted: true })
        {
            return _task.Status;
        }

        try
        {
            return _value.IsCompletedSuccessfully ? TaskStatus.RanToCompletion
                : _value.IsCanceled ? TaskStatus.Canceled
                : _value.IsFaulted ? TaskStatus.Faulted
                : TaskStatus.WaitingForActivation;
        }
        catch (InvalidOperationException) when (_task is not null)
        {
            // The pooled waiter was read and reset by the task: the task is about to complete.
            SpinWait.SpinUntil(() => _task.IsCompleted);
            return _task.Status;
        }
    }

    public ConfiguredTaskAwaitable<T> ConfigureAwait(bool continueOnCapturedContext) => Task.ConfigureAwait(continueOnCapturedContext);

    /// <summary>
    /// For waiting (<c>Task.WhenAll</c>, <c>CompletesWithin</c>, <c>ThrowsAnyAsync</c>). Do not keep the result in a
    /// <see cref="Task{TResult}"/>-typed variable whose status is checked later: that status lags the grant.
    /// </summary>
    public static implicit operator Task<T>(Observed<T> observed) => observed.Task;

    /// <summary>The waiter (or task) behind the value task, for identity checks; captured before anything reads it.</summary>
    public object? Source { get; }
}

/// <summary>Status view of an <see cref="Observed{T}"/> of any handle type (for mixed collections).</summary>
internal interface IObserved
{
    bool IsCompleted { get; }

    TaskStatus Status { get; }
}

internal static class ObservedExtensions
{
    /// <summary>Wraps a pending acquisition for status checks (see <see cref="Observed{T}"/>).</summary>
    public static Observed<T> Observe<T>(this ValueTask<T> value) => new(value);

    /// <summary>
    /// The object behind a value task (the library's waiter, or a task), for lifetime checks with
    /// <see cref="WeakReference"/>. Does not read the result.
    /// </summary>
    public static object? SourceOf<T>(ValueTask<T> value) =>
        typeof(ValueTask<T>).GetField("_obj", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(value);
}
