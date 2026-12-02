// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;

namespace LockFob.Internal;

/// <summary>Points at which hooked test builds can inject interleavings.</summary>
internal enum HookPoint
{
    AfterEnqueue,
    BeforeArm,
    AfterArm,
    /// <summary>A waiter has been dequeued for a grant and is about to be completed with ownership.</summary>
    BeforeComplete,

    /// <summary>A waiter has been dequeued by cancellation or timeout and is about to be completed.</summary>
    BeforeAbortComplete,
    KeyedAfterLookup,
    KeyedBeforeRemove,
    ScopeBeforeRelease,
}

/// <summary>
/// Interleaving hooks. Calls to <see cref="Hit"/> are compiled away unless <c>LOCKFOB_TEST_HOOKS</c>
/// is defined at the call site, so release builds carry no cost.
/// </summary>
internal static class TestHooks
{
#if LOCKFOB_TEST_HOOKS
    /// <summary>Static handler; tests that install it must run non-parallel.</summary>
    internal static Action<HookPoint, object?>? Handler;
#endif

    [Conditional("LOCKFOB_TEST_HOOKS")]
    internal static void Hit(HookPoint point, object? subject = null)
    {
#if LOCKFOB_TEST_HOOKS
        Handler?.Invoke(point, subject);
#else
        _ = point;
        _ = subject;
#endif
    }
}
