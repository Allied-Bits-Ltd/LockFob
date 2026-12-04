// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

namespace LockFob.Tests.Internal;

public class ValidationTests
{
    public static TheoryData<long, bool> Boundaries => new()
    {
        { Timeout.InfiniteTimeSpan.Ticks, true },
        { TimeSpan.Zero.Ticks, true },
        { TimeSpan.TicksPerMillisecond, true },
        { 0xFFFFFFFEL * TimeSpan.TicksPerMillisecond, true },
        { -2 * TimeSpan.TicksPerMillisecond, false },
        { TimeSpan.MinValue.Ticks, false },
        { 0xFFFFFFFFL * TimeSpan.TicksPerMillisecond, false },
        { TimeSpan.MaxValue.Ticks, false },
    };

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void TimeoutBoundaries(long ticks, bool accepted)
    {
        var timeout = TimeSpan.FromTicks(ticks);
        if (accepted)
        {
            Validation.ThrowIfInvalidTimeout(timeout, "timeout");
        }
        else
        {
            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => Validation.ThrowIfInvalidTimeout(timeout, "timeout"));
            Assert.Equal("timeout", ex.ParamName);
        }
    }
}
