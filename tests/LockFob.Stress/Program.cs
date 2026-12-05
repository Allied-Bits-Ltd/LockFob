// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// LockFob stress runner.
//
//   dotnet run -c Release --project tests/LockFob.Stress -- [--scenario <name|all>] [--seconds <n>]
//       [--context <none|single|scheduler>] [--starve] [--stall-seconds <n>]
//
// Scenarios: mutex-forkjoin, keyed-churn, rw-mixed, rw-upgrade, reentrant-tree, cancel-storm. With "all" they run
// concurrently for --seconds (default 60). Each scenario gets its own context instance: none = thread pool,
// single = a single-threaded SynchronizationContext, scheduler = a custom TaskScheduler (concurrent side of a
// ConcurrentExclusiveSchedulerPair). --starve sets ThreadPool min threads to 2/2 and keeps pool threads busy with
// blocking work. --stall-seconds (default 20) is the watchdog's no-progress limit.
//
// Exit codes: 0 clean (possibly with environmental-stall warnings); 1 oracle violation or quiescence failure;
// 2 deadlock (a waiter that should have been granted was not); 3 workers did not finish after the stop request
// although no dump shows a grantable waiter; 64 bad arguments.

using System.Diagnostics;
using System.Globalization;
using LockFob.Stress;

const int ExitViolation = 1;
const int ExitHung = 3;
const int ExitUsage = 64;

string scenarioArg = "all";
int seconds = 60;
string contextArg = "none";
bool starve = false;
int stallSeconds = 20;

try
{
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--scenario":
                scenarioArg = args[++i];
                break;
            case "--seconds":
                seconds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                break;
            case "--context":
                contextArg = args[++i];
                break;
            case "--starve":
                starve = true;
                break;
            case "--stall-seconds":
                stallSeconds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                break;
            default:
                throw new ArgumentException($"Unknown argument '{args[i]}'.");
        }
    }

    if (scenarioArg != "all" && !Scenario.All.Contains(scenarioArg))
    {
        throw new ArgumentException($"Unknown scenario '{scenarioArg}'. Known: all, {string.Join(", ", Scenario.All)}.");
    }

    _ = RunContext.Create(contextArg); // validates
}
catch (Exception ex) when (ex is ArgumentException or FormatException or IndexOutOfRangeException)
{
    Console.Error.WriteLine(ex.Message);
    return ExitUsage;
}

var names = scenarioArg == "all" ? Scenario.All : [scenarioArg];
var contexts = names.Select(_ => RunContext.Create(contextArg)).ToList();
var scenarios = names.Select((n, i) => Scenario.Create(n, contexts[i])).ToList();

Console.WriteLine(
    $"LockFob stress: scenarios={string.Join(",", names)} seconds={seconds} context={contextArg} starve={starve} " +
    $"stall-limit={stallSeconds}s cpus={Environment.ProcessorCount} runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

using var starver = starve ? new Starver() : null;
if (starver is not null)
{
    ThreadPool.GetMinThreads(out int minWorker, out int minIo);
    Console.WriteLine($"starve: SetMinThreads(2,2) {(starver.MinThreadsSet ? "succeeded" : "FAILED")}; min threads now {minWorker}/{minIo}");
}

using var stop = new CancellationTokenSource();
var clock = Stopwatch.StartNew();
int exitCode = 0;
int environmentalStalls;

using (var watchdog = new Watchdog(
    scenarios,
    TimeSpan.FromSeconds(stallSeconds),
    () => starver is null ? string.Empty : $"starver-items={starver.Items} blocked={starver.Blocked} pool-threads={ThreadPool.ThreadCount} pending-work={ThreadPool.PendingWorkItemCount}"))
{
    var runs = scenarios.Select(s => s.RunAsync(stop.Token)).ToArray();
    var all = Task.WhenAll(runs);
    // Cancellable delays: once the race is decided, their timers are stopped (CA2027).
    using (var runTimer = new CancellationTokenSource())
    {
        _ = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(seconds), runTimer.Token));
        runTimer.Cancel();
    }

    stop.Cancel();

    // Holders finish their current iteration; give them generous time (the watchdog keeps running meanwhile).
    var drainLimit = TimeSpan.FromSeconds(Math.Max(60, stallSeconds * 3));
    bool drained;
    using (var drainTimer = new CancellationTokenSource())
    {
        drained = await Task.WhenAny(all, Task.Delay(drainLimit, drainTimer.Token)) == all;
        drainTimer.Cancel();
    }

    if (!drained)
    {
        Console.WriteLine($"Workers did not finish within {drainLimit.TotalSeconds:F0} s of the stop request.");
        foreach (var s in scenarios.Where(s => !s.Finished))
        {
            Console.WriteLine($"Scenario '{s.Name}' still running:");
            if (Watchdog.PrintDumps(s))
            {
                // Same rule as the watchdog: exit 2 only if a second dump 500 ms later still shows it.
                Watchdog.ConfirmAndExit(s, "drain timeout");
            }
        }

        Environment.Exit(ExitHung);
    }

    environmentalStalls = watchdog.EnvironmentalStalls;
}

clock.Stop();
foreach (var c in contexts)
{
    c.Dispose();
}

Console.WriteLine();
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Ran {clock.Elapsed.TotalSeconds:F1} s (context={contextArg}, starve={starve})"));
Console.WriteLine($"{"scenario",-16} {"ops",14} {"abandoned",12} {"violations",10} {"max stall",10}  quiescence");
long totalOps = 0;
long totalViolations = 0;
foreach (var s in scenarios)
{
    var failures = s.CheckQuiescence().ToList();
    totalOps += s.Stats.Ops;
    totalViolations += s.Stats.ViolationCount + failures.Count;
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"{s.Name,-16} {s.Stats.Ops,14:N0} {s.Stats.Abandoned,12:N0} {s.Stats.ViolationCount,10} {(s.MaxStall.TotalSeconds < 0.1 ? "<0.1s" : s.MaxStall.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture) + "s"),10}  {(failures.Count == 0 ? "ok" : "FAILED")}"));
    foreach (string v in s.Stats.Violations)
    {
        Console.WriteLine("    violation: " + v);
    }

    foreach (string f in failures)
    {
        Console.WriteLine("    quiescence: " + f);
    }
}

if (totalViolations > 0)
{
    exitCode = ExitViolation;
}

string verdict = exitCode == 0 ? "PASS" : "FAIL";
Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"SUMMARY: {verdict} ops={totalOps:N0} violations={totalViolations} environmental-stalls={environmentalStalls}"));
if (environmentalStalls > 0)
{
    Console.WriteLine("WARNING: the watchdog reported environmental stalls (no evidence of a lock bug); see the log above.");
}

return exitCode;
