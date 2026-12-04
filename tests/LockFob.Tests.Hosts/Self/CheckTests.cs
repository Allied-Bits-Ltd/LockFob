// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Self;

public class CheckTests
{
    [Fact]
    public async Task ThrowsAsync_RethrowsScenarioFailedExceptionUnchanged()
    {
        var inner = new ScenarioFailedException("inner check");
        ScenarioFailedException ex = await Assert.ThrowsAsync<ScenarioFailedException>(
            () => Check.ThrowsAsync<InvalidOperationException>(() => throw inner, "outer"));
        Assert.Same(inner, ex);
    }

    [Fact]
    public async Task ThrowsAsync_OfScenarioFailedException_ReturnsIt()
    {
        var inner = new ScenarioFailedException("inner check");
        ScenarioFailedException ex = await Check.ThrowsAsync<ScenarioFailedException>(() => throw inner, "outer");
        Assert.Same(inner, ex);
    }

    [Fact]
    public async Task ThrowsAsync_WrongException_FailsWithTypeName()
    {
        ScenarioFailedException ex = await Assert.ThrowsAsync<ScenarioFailedException>(
            () => Check.ThrowsAsync<InvalidOperationException>(() => throw new ArgumentException("x"), "outer"));
        Assert.Equal("outer: expected InvalidOperationException, got ArgumentException", ex.Message);
    }
}
