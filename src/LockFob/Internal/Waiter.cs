// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Internal;

/// <summary>Why a pending wait is being abandoned.</summary>
internal enum AbortReason
{
    Canceled,
    TimedOut,
}

/// <summary>
/// Intrusive doubly-linked-list links. Lets one <see cref="WaiterQueue{TNode}"/> hold waiters of
/// different handle types (e.g. reader and writer waiters of a reader/writer lock).
/// </summary>
internal interface IWaiterNode
{
    IWaiterNode? Prev { get; set; }

    IWaiterNode? Next { get; set; }

    bool IsQueued { get; set; }
}

/// <summary>
/// A pending acquisition. The task completes asynchronously (continuations never run inline on the
/// releasing thread).
/// </summary>
internal abstract class Waiter<T> : TaskCompletionSource<T>, IWaiterNode
{
    /// <summary>
    /// True once <see cref="WaitArming.Arm{T}"/> observed the waiter still queued. Written only under
    /// the owner's lock; whoever later removes the waiter (also under that lock) and sees
    /// <c>Armed == true</c> must call <see cref="WaitArming.Disarm{T}"/> exactly once.
    /// </summary>
    internal bool Armed;

    /// <summary>The token the wait observes (used e.g. for <c>TrySetCanceled(Token)</c>).</summary>
    internal CancellationToken Token;

    /// <summary>Whether a timeout faults the task (true) or completes it with a "not acquired" result (false).</summary>
    internal bool ThrowOnTimeout;

    internal CancellationTokenRegistration Registration;

    internal ITimer? Timer;

    protected Waiter()
        : base(TaskCreationOptions.RunContinuationsAsynchronously)
    {
    }

    // IWaiterNode members: owned by WaiterQueue, mutated only under the owner's SyncLock.
    public IWaiterNode? Prev { get; set; }

    public IWaiterNode? Next { get; set; }

    public bool IsQueued { get; set; }

    /// <summary>
    /// Abandons the wait. Called never under the owner's lock. The implementation takes the owner's
    /// lock, removes the waiter if still queued, and — only if it removed it — completes the task and then calls
    /// <see cref="WaitArming.Disarm{T}"/> (when <see cref="Armed"/> was set), passing
    /// <paramref name="fromCancellationCallback"/> through unchanged (complete before disarm: ruling R9). It may
    /// be invoked after the waiter was already granted or removed; it must then do nothing.
    /// </summary>
    /// <param name="reason">Why the wait is abandoned.</param>
    /// <param name="fromCancellationCallback">
    /// Who is calling: <c>true</c> only from the waiter's own cancellation-token callback (registered
    /// by <see cref="WaitArming.Arm{T}"/>, which passes <c>(Canceled, true)</c>); the timeout timer
    /// passes <c>(TimedOut, false)</c>; any other caller passes <c>false</c>. Never derive it from
    /// <paramref name="reason"/>.
    /// </param>
    internal abstract void Abort(AbortReason reason, bool fromCancellationCallback);
}
