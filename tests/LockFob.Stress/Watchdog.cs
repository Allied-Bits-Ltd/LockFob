// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using LockFob.Internal;

namespace LockFob.Stress;

/// <summary>
/// Watches every scenario's progress counter from a dedicated thread (never the thread pool, so pool starvation
/// cannot silence it). After <c>stallLimit</c> without progress it prints the internal state dumps and how many
/// holders are inside their protected sections. Only a dump that shows a waiter the grant rule should already
/// have granted (confirmed by a second dump) is reported as a deadlock and exits with code 2; any other stall is
/// environmental (scheduling, starvation, a slow machine): it is reported and the run continues.
/// </summary>
internal sealed class Watchdog : IDisposable
{
    public const int DeadlockExitCode = 2;

    private static readonly TimeSpan s_sample = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_heartbeat = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_grantCheck = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_confirmDelay = TimeSpan.FromMilliseconds(500);

    private readonly IReadOnlyList<Scenario> _scenarios;
    private readonly TimeSpan _stallLimit;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Func<string>? _extraStatus;
    private int _environmentalStalls;

    public Watchdog(IReadOnlyList<Scenario> scenarios, TimeSpan stallLimit, Func<string>? extraStatus = null)
    {
        _scenarios = scenarios;
        _stallLimit = stallLimit;
        _extraStatus = extraStatus;
        _thread = new Thread(Run) { IsBackground = true, Name = "stress-watchdog" };
        _thread.Start();
    }

    /// <summary>Stalls reported without evidence of a lock bug.</summary>
    public int EnvironmentalStalls => Volatile.Read(ref _environmentalStalls);

    public void Dispose()
    {
        _stop.Set();
        _ = _thread.Join(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }

    /// <summary>Prints the dumps of <paramref name="s"/>; returns whether any shows an ungranted grantable waiter.</summary>
    public static bool PrintDumps(Scenario s)
    {
        bool grantable = false;
        Console.WriteLine($"  inside protected sections: {s.Inside}");
        foreach (var dump in s.Dump())
        {
            grantable |= dump.HasGrantableWaiter;
            foreach (string line in dump.Text.Split('\n'))
            {
                Console.WriteLine("  " + line.TrimEnd('\r'));
            }
        }

        return grantable;
    }

    /// <summary>Takes a fresh set of dumps (no printing) and reports whether any shows a grantable waiter.</summary>
    public static bool AnyGrantable(Scenario s)
    {
        foreach (StateDump dump in s.Dump())
        {
            if (dump.HasGrantableWaiter)
            {
                return true;
            }
        }

        return false;
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        var lastProgress = new long[_scenarios.Count];
        var lastChange = new TimeSpan[_scenarios.Count];
        var alarmed = new bool[_scenarios.Count];
        var nextHeartbeat = s_heartbeat;
        var nextGrantCheck = s_grantCheck;

        while (!_stop.Wait(s_sample))
        {
            var now = clock.Elapsed;
            for (int i = 0; i < _scenarios.Count; i++)
            {
                var s = _scenarios[i];
                long p = s.Stats.Progress;
                if (p != lastProgress[i] || s.Finished)
                {
                    lastProgress[i] = p;
                    lastChange[i] = now;
                    alarmed[i] = false;
                    continue;
                }

                var gap = now - lastChange[i];
                if (gap > s.MaxStall)
                {
                    s.MaxStall = gap;
                }

                if (gap >= _stallLimit && !alarmed[i])
                {
                    alarmed[i] = true;
                    Alarm(s, gap);
                }
            }

            // Progress alone cannot reveal a lost wake-up while other waiters keep being abandoned (abandons count as
            // progress), so sample the grant predicate of every primitive about once per second regardless.
            if (now >= nextGrantCheck)
            {
                nextGrantCheck = now + s_grantCheck;
                foreach (var s in _scenarios)
                {
                    if (!s.Finished && AnyGrantable(s))
                    {
                        ConfirmAndExit(s, "grant-predicate sample");
                    }
                }
            }

            if (now >= nextHeartbeat)
            {
                nextHeartbeat += s_heartbeat;
                long ops = 0;
                foreach (var s in _scenarios)
                {
                    ops += s.Stats.Ops;
                }

                string extra = _extraStatus is null ? string.Empty : " " + _extraStatus();
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{now.TotalSeconds,5:F0}s] ops={ops:N0}{extra}"));
            }
        }
    }

    /// <summary>
    /// Grants are made atomically under each primitive's lock, so a grantable-but-ungranted waiter should never be
    /// observable. Confirms with a fresh snapshot <see cref="s_confirmDelay"/> later; if it persists, prints the
    /// dumps and exits with <see cref="DeadlockExitCode"/>. Returns (does nothing) if the second snapshot is clean.
    /// </summary>
    public static void ConfirmAndExit(Scenario s, string trigger)
    {
        Thread.Sleep(s_confirmDelay);
        if (!AnyGrantable(s))
        {
            Console.WriteLine($"WATCHDOG: '{s.Name}' showed a grantable waiter ({trigger}) that was gone 500 ms later; not a deadlock.");
            return;
        }

        lock (Console.Out)
        {
            Console.WriteLine(
                $"WATCHDOG: DEADLOCK in '{s.Name}' ({trigger}) - a waiter that should have been granted was not (confirmed by a second dump 500 ms later):");
            _ = PrintDumps(s);
            Console.Out.Flush();
            Environment.Exit(DeadlockExitCode);
        }
    }

    private void Alarm(Scenario s, TimeSpan gap)
    {
        lock (Console.Out)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"WATCHDOG: scenario '{s.Name}' made no progress for {gap.TotalSeconds:F1} s"));
            if (PrintDumps(s))
            {
                ConfirmAndExit(s, "no-progress alarm");
            }

            _ = Interlocked.Increment(ref _environmentalStalls);
            Console.WriteLine(
                "WATCHDOG: environmental stall - no ungranted grantable waiter in the dump (holders are slow or not scheduled); continuing.");
        }
    }
}
