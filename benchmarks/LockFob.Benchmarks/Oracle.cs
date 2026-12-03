// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Benchmarks;

/// <summary>Inside-counter exclusion oracle (mutex, reader/writer and per-key variants). Only used in validation passes.</summary>
internal sealed class Oracle
{
    private readonly int[]? _keys;
    private int _inside;
    private int _readers;
    private int _writers;
    private int _violations;
    private string? _first;

    public Oracle(int keySpace = 0) => _keys = keySpace > 0 ? new int[keySpace] : null;

    public int Violations => Volatile.Read(ref _violations);

    public string? FirstViolation => Volatile.Read(ref _first);

    public void Fail(string message)
    {
        Interlocked.Increment(ref _violations);
        Interlocked.CompareExchange(ref _first, message, null);
    }

    public void Enter()
    {
        if (Interlocked.Increment(ref _inside) != 1)
        {
            Fail("exclusion violated: more than one holder inside the critical section");
        }
    }

    public void Exit() => Interlocked.Decrement(ref _inside);

    public void EnterKey(int key)
    {
        if (Interlocked.Increment(ref _keys![key]) != 1)
        {
            Fail($"exclusion violated: more than one holder for key {key}");
        }
    }

    public void ExitKey(int key) => Interlocked.Decrement(ref _keys![key]);

    public void EnterRead()
    {
        Interlocked.Increment(ref _readers);
        if (Volatile.Read(ref _writers) != 0)
        {
            Fail("exclusion violated: reader inside while a writer is inside");
        }
    }

    public void ExitRead() => Interlocked.Decrement(ref _readers);

    public void EnterWrite()
    {
        if (Interlocked.Increment(ref _writers) != 1)
        {
            Fail("exclusion violated: more than one writer inside");
        }

        if (Volatile.Read(ref _readers) != 0)
        {
            Fail("exclusion violated: writer inside while a reader is inside");
        }
    }

    public void ExitWrite() => Interlocked.Decrement(ref _writers);
}
