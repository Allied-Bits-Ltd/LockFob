// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;

namespace LockFob.Internal;

/// <summary>
/// Attaches and detaches a waiter's cancellation registration and timeout timer.
/// </summary>
/// <remarks>
/// <para>Exactly-once disarm rule:</para>
/// <list type="bullet">
/// <item><see cref="Waiter{T}.Armed"/> is written only under the owner's lock, and removal of a waiter
/// from the owner's queue also happens only under that lock.</item>
/// <item>Whoever removes a waiter (grant, cancel, timeout) and sees <c>Armed == true</c> calls
/// <see cref="Disarm{T}"/>, after leaving the lock.</item>
/// <item>The arming thread, when it finds the waiter no longer queued, never sets <c>Armed</c> and
/// disarms itself.</item>
/// </list>
/// <para>Removal and the arming check are serialized by the lock and removal happens at most once, so
/// exactly one party disarms. Registrations and timers are created before the lock is taken, so a
/// callback that fires early (including synchronously inside <c>Register</c> for an already-cancelled
/// token) sees <c>Armed == false</c>, leaves disarming to the arming thread, and only removes and
/// completes the waiter.</para>
/// </remarks>
internal static class WaitArming
{
    /// <summary>
    /// Call OUTSIDE the owner's lock, right after the waiter was enqueued (under the lock). Registers
    /// <paramref name="ct"/> and starts a timer (unless <paramref name="timeout"/> is infinite), then
    /// takes <paramref name="ownerLock"/>: if the waiter is still queued it is marked
    /// <see cref="Waiter{T}.Armed"/>; otherwise it is disarmed immediately by this call.
    /// </summary>
    /// <remarks>
    /// If this method throws (e.g. <c>Register</c> on a disposed source, or the time provider's
    /// <c>CreateTimer</c>), anything it attached has been detached again and the waiter is NOT armed;
    /// the owner must then remove the waiter from its queue (under its lock) and complete or fail it
    /// itself. A cancellation callback may already have aborted the waiter before the throw, so the
    /// owner's removal must tolerate the waiter no longer being queued.
    /// </remarks>
    [SuppressMessage("Design", "CA1068:CancellationToken parameters must come last", Justification = "Internal helper; parameter order mirrors the public (ct, timeout) overload shape fixed by the design.")]
    internal static void Arm<T>(Waiter<T> w, SyncLock ownerLock, CancellationToken ct, TimeSpan timeout, TimeProvider time)
    {
        TestHooks.Hit(HookPoint.BeforeArm, w);

        w.Token = ct;
        bool hasTimeout = timeout != Timeout.InfiniteTimeSpan;
        if (!ct.CanBeCanceled && !hasTimeout)
        {
            // Nothing to attach; Armed stays false so nobody needs to disarm.
            TestHooks.Hit(HookPoint.AfterArm, w);
            return;
        }

        // Cached static delegates with the waiter itself as state: no per-call allocation besides the
        // registration/timer. The callbacks reference the waiter only until disarmed.
        // ExecutionContext flow is suppressed so neither the registration (netstandard2.0 Register) nor
        // the timer captures the caller's context (AsyncLocals etc.); Abort does not need it.
        bool restoreFlow = !ExecutionContext.IsFlowSuppressed();
        if (restoreFlow)
        {
            ExecutionContext.SuppressFlow();
        }

        try
        {
            if (ct.CanBeCanceled)
            {
#if NET
                w.Registration = ct.UnsafeRegister(Callbacks<T>.OnCancel, w);
#else
                w.Registration = ct.Register(Callbacks<T>.OnCancel, w);
#endif
            }

            if (hasTimeout)
            {
                w.Timer = time.CreateTimer(Callbacks<T>.OnTimeout, w, timeout, Timeout.InfiniteTimeSpan);
            }
        }
        catch
        {
            // Armed is still false, so no callback that already ran will disarm: undo whatever was
            // attached here, then let the owner deal with the (unarmed) waiter.
            Disarm(w, fromCancellationCallback: false);
            throw;
        }
        finally
        {
            if (restoreFlow)
            {
                ExecutionContext.RestoreFlow();
            }
        }

        bool disarmNow;
        lock (ownerLock)
        {
            disarmNow = !w.IsQueued;
            if (!disarmNow)
            {
                w.Armed = true;
            }
        }

        if (disarmNow)
        {
            // This thread is never the cancellation callback here: a synchronous callback inside
            // Register has already returned, so a blocking Dispose cannot self-wait.
            Disarm(w, fromCancellationCallback: false);
        }

        TestHooks.Hit(HookPoint.AfterArm, w);
    }

    /// <summary>
    /// Detaches the cancellation registration and disposes the timer. Must be called outside every lock
    /// that <see cref="Waiter{T}.Abort"/> can take (in particular the owner's lock), exactly once, by
    /// whoever the exactly-once rule designates (see type remarks).
    /// </summary>
    /// <param name="w">The waiter.</param>
    /// <param name="fromCancellationCallback">
    /// True only when the caller is running inside <paramref name="w"/>'s own cancellation-token
    /// callback, i.e. it is <see cref="Waiter{T}.Abort"/> invoked with
    /// <c>fromCancellationCallback: true</c> (passed only by that callback). Never inferred from the
    /// abort reason.
    /// </param>
    /// <remarks>
    /// On .NET (Core 3.0+) <c>CancellationTokenRegistration.Unregister()</c> is used: it never blocks
    /// and is a harmless no-op if the callback already ran or is running. netstandard2.0 has no
    /// <c>Unregister()</c>, so <c>Dispose()</c> is used there; <c>Dispose()</c> waits for a callback
    /// that is executing concurrently on another thread. That wait is bounded and deadlock-prone only
    /// if the caller holds a lock the callback needs — which is why Disarm must be called outside every
    /// lock that the callback (<see cref="Waiter{T}.Abort"/>) can take. When the
    /// disarming party IS the cancellation callback, the registration has already fired and is
    /// skipped entirely, so the callback never waits on itself.
    /// </remarks>
    internal static void Disarm<T>(Waiter<T> w, bool fromCancellationCallback)
    {
        var registration = w.Registration;
        w.Registration = default;
#if NET
        // False when the callback already ran or is running (or there was none: default registration). A callback
        // that started on another thread may still be inside Abort, so the waiter must never be reused; when the
        // disarming party is that callback itself, it touches the waiter no more once Abort returns.
        if (!registration.Unregister() && registration != default && !fromCancellationCallback)
        {
            w.Poison();
        }
#else
        if (!fromCancellationCallback)
        {
            registration.Dispose();
        }
#endif

        var timer = w.Timer;
        w.Timer = null;
        if (timer is not null)
        {
            // A timer callback can be in flight after Dispose: never reuse the waiter.
            w.Poison();
            try
            {
                timer.Dispose();
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch
#pragma warning restore CA1031
            {
                // ITimer comes from a user-supplied TimeProvider. Disarm runs on the release path, which must
                // never throw (I-5), and after the waiter has already been completed; letting a misbehaving
                // TimeProvider's exception escape here would fail a release that already handed off ownership
                // (or wedge the lock). The worst outcome of swallowing is a timer that later fires and finds the
                // waiter already completed and dequeued, which is a no-op.
            }
        }
    }

    /// <summary>Per-T cached callbacks (one delegate pair per closed waiter type, created once).</summary>
    private static class Callbacks<T>
    {
        internal static readonly Action<object?> OnCancel =
            static state => ((Waiter<T>)state!).Abort(AbortReason.Canceled, fromCancellationCallback: true);

        internal static readonly TimerCallback OnTimeout =
            static state => ((Waiter<T>)state!).Abort(AbortReason.TimedOut, fromCancellationCallback: false);
    }
}
