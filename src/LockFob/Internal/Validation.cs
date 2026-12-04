// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.CompilerServices;

namespace LockFob.Internal;

internal static class Validation
{
    /// <summary>Largest finite timeout in milliseconds accepted by the BCL timers (<c>uint.MaxValue - 1</c>).</summary>
    internal const uint MaxTimeoutMs = 0xFFFFFFFE;

    private static readonly TimeSpan s_maxTimeout = TimeSpan.FromTicks(MaxTimeoutMs * TimeSpan.TicksPerMillisecond);

    /// <summary>Accepts <see cref="Timeout.InfiniteTimeSpan"/> or a value in <c>0 .. MaxTimeoutMs</c> ms.</summary>
    internal static void ThrowIfInvalidTimeout(TimeSpan timeout, string paramName)
    {
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout > s_maxTimeout))
        {
            ThrowTimeoutOutOfRange(timeout, paramName);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTimeoutOutOfRange(TimeSpan timeout, string paramName) =>
        throw new ArgumentOutOfRangeException(
            paramName,
            timeout,
            "The timeout must be Timeout.InfiniteTimeSpan or between 0 and 4294967294 milliseconds.");
}
