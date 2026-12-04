// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>Process helpers shared by the launchers.</summary>
internal static class ProcessTree
{
    /// <summary>Kills the process with its whole tree and waits (bounded) for it to go.</summary>
    public static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already exited, or not killable; the wait below bounds the damage.
        }
        process.WaitForExit(30_000);
    }
}

/// <summary>Thread-safe ring of the last N output lines.</summary>
internal sealed class OutputTail(int capacity)
{
    private readonly Queue<string> _lines = new();

    public void Add(string? line)
    {
        if (line is null)
            return;
        lock (_lines)
        {
            if (_lines.Count == capacity)
                _lines.Dequeue();
            _lines.Enqueue(line);
        }
    }

    public override string ToString()
    {
        lock (_lines)
            return string.Join("\n", _lines);
    }
}
