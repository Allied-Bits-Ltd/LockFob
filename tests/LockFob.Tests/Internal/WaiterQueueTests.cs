// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

namespace LockFob.Tests.Internal;

public class WaiterQueueTests
{
    private static TestWaiter[] Make(int count)
    {
        var owner = new TestOwner();
        var result = new TestWaiter[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = new TestWaiter(owner, i + 1);
        }

        return result;
    }

    [Fact]
    public void Enqueue_Dequeue_IsFifo()
    {
        var q = default(WaiterQueue<TestWaiter>);
        foreach (var w in Make(5))
        {
            q.Enqueue(w);
        }

        Assert.Equal(5, q.Count);
        for (int i = 1; i <= 5; i++)
        {
            var w = q.Dequeue();
            Assert.Equal(i, w.Id);
            Assert.False(w.IsQueued);
        }

        Assert.True(q.IsEmpty);
        Assert.Null(q.Head);
    }

    [Fact]
    public void Remove_Middle_PreservesOrder()
    {
        var q = default(WaiterQueue<TestWaiter>);
        var ws = Make(5);
        foreach (var w in ws)
        {
            q.Enqueue(w);
        }

        Assert.True(q.Remove(ws[2]));
        Assert.False(ws[2].IsQueued);
        Assert.Equal(4, q.Count);
        Assert.Equal(1, q.Dequeue().Id);
        Assert.Equal(2, q.Dequeue().Id);
        Assert.Equal(4, q.Dequeue().Id);
        Assert.Equal(5, q.Dequeue().Id);
        Assert.True(q.IsEmpty);
    }

    [Fact]
    public void Remove_NotQueued_ReturnsFalse()
    {
        var q = default(WaiterQueue<TestWaiter>);
        var ws = Make(2);
        q.Enqueue(ws[0]);

        Assert.False(q.Remove(ws[1]));
        Assert.True(q.Remove(ws[0]));
        Assert.False(q.Remove(ws[0]));
        Assert.True(q.IsEmpty);
    }

    [Fact]
    public void Remove_Head_ThenDequeue_ReturnsNext()
    {
        var q = default(WaiterQueue<TestWaiter>);
        var ws = Make(3);
        foreach (var w in ws)
        {
            q.Enqueue(w);
        }

        Assert.True(q.Remove(ws[0]));
        Assert.Same(ws[1], q.Head);
        Assert.Same(ws[1], q.Dequeue());
        Assert.Same(ws[2], q.Dequeue());
        Assert.True(q.IsEmpty);
    }
}
