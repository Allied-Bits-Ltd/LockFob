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
    /// Detaches the cancellation registration and disposes the timer. Call OUTSIDE the owner's lock,
    /// exactly once, by whoever the exactly-once rule designates (see type remarks).
    /// </summary>
    /// <param name="w">The waiter.</param>
    /// <param name="fromCancellationCallback">
    /// True when the caller is running inside <paramref name="w"/>'s own cancellation callback
    /// (i.e. <see cref="Waiter{T}.Abort"/> with <see cref="AbortReason.Canceled"/>).
    /// </param>
    /// <remarks>
    /// On .NET (Core 3.0+) <c>CancellationTokenRegistration.Unregister()</c> is used: it never blocks
    /// and is a harmless no-op if the callback already ran or is running. netstandard2.0 has no
    /// <c>Unregister()</c>, so <c>Dispose()</c> is used there; <c>Dispose()</c> waits for a callback
    /// that is executing concurrently on another thread. That wait is bounded and deadlock-prone only
    /// if the caller holds a lock the callback needs — which is why Disarm is always called outside
    /// the owner's lock (the callback, <see cref="Waiter{T}.Abort"/>, takes only that lock). When the
    /// disarming party IS the cancellation callback, the registration has already fired and is
    /// skipped entirely, so the callback never waits on itself.
    /// </remarks>
    internal static void Disarm<T>(Waiter<T> w, bool fromCancellationCallback)
    {
        var registration = w.Registration;
        w.Registration = default;
#if NET
        _ = fromCancellationCallback;
        registration.Unregister();
#else
        if (!fromCancellationCallback)
        {
            registration.Dispose();
        }
#endif

        var timer = w.Timer;
        w.Timer = null;
        timer?.Dispose();
    }

    /// <summary>Per-T cached callbacks (one delegate pair per closed waiter type, created once).</summary>
    private static class Callbacks<T>
    {
        internal static readonly Action<object?> OnCancel =
            static state => ((Waiter<T>)state!).Abort(AbortReason.Canceled);

        internal static readonly TimerCallback OnTimeout =
            static state => ((Waiter<T>)state!).Abort(AbortReason.TimedOut);
    }
}
