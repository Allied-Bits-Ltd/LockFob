// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace LockFob.Internal;

/// <summary>
/// A human-readable diagnostic snapshot of one primitive's internal state (holder tokens, queued request modes
/// in arrival order, flags), produced by the primitive's internal <c>Describe()</c> method. Each snapshot is taken
/// under the primitive's own lock and runs no user code (no key <c>ToString</c>/<c>GetHashCode</c>, no callbacks).
/// Diagnostics only (stress runner and tests); never part of the public API.
/// </summary>
internal readonly struct StateDump
{
    /// <summary>Maximum number of list items (tokens, queued modes, keyed entries) written before eliding the rest.</summary>
    internal const int MaxItems = 32;

    internal StateDump(string text, bool hasGrantableWaiter)
    {
        Text = text;
        HasGrantableWaiter = hasGrantableWaiter;
    }

    /// <summary>The snapshot as text (one or more lines).</summary>
    internal string Text { get; }

    /// <summary>
    /// True when the snapshot shows a queued request that the grant rule says should already have been granted
    /// (e.g. a free mutex with a non-empty queue, a compatible reader/writer head, an idle scope with waiters).
    /// Grants are made atomically under the lock, so this is never true for a correct implementation.
    /// </summary>
    internal bool HasGrantableWaiter { get; }

    public override string ToString() => Text;

    /// <summary>Describes a mutex core: holder token and queue length. Caller holds <c>state.Sync</c>.</summary>
    internal static void AppendMutexLocked<THandle>(StringBuilder sb, MutexState<THandle> state, out bool grantable)
    {
        _ = sb.Append("holder=").Append(FormatToken(state.HolderToken))
            .Append(" queued=").Append(state.Queue.Count.ToString(CultureInfo.InvariantCulture));
        grantable = state.IsFree && !state.Queue.IsEmpty;
        if (grantable)
        {
            _ = sb.Append(" GRANTABLE-WAITER-NOT-GRANTED");
        }
    }

    /// <summary>Appends a mutex given as a holder token (0 = free) and a queue length; flags a free lock with waiters.</summary>
    internal static void AppendMutex(StringBuilder sb, ulong holderToken, int queued, out bool grantable)
    {
        _ = sb.Append("holder=").Append(FormatToken(holderToken))
            .Append(" queued=").Append(queued.ToString(CultureInfo.InvariantCulture));
        grantable = holderToken == 0 && queued > 0;
        if (grantable)
        {
            _ = sb.Append(" GRANTABLE-WAITER-NOT-GRANTED");
        }
    }

    /// <summary>Formats a holder token (<c>-</c> for 0 = none).</summary>
    internal static string FormatToken(ulong token) =>
        token == 0 ? "-" : "#" + token.ToString(CultureInfo.InvariantCulture);

    /// <summary>A stable identity for an internal object (never calls user overrides).</summary>
    internal static string Id(object o) =>
        "@" + RuntimeHelpers.GetHashCode(o).ToString("x8", CultureInfo.InvariantCulture);
}
