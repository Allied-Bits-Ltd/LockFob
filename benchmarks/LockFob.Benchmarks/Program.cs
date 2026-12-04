// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.InteropServices;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using LockFob.Benchmarks;

// Usage: dotnet run -c Release --project benchmarks/LockFob.Benchmarks -- --filter * --job short
//   --validate-only   run only the exclusion-oracle validation pass and exit
// All other arguments go to BenchmarkDotNet. Exit code 1 = a LockFob exclusion/liveness violation (nothing is timed).
// A violation in a third-party library is printed and recorded but does not fail the run.

// BenchmarkDotNet re-launches this executable per benchmark; the child must not repeat validation.
bool isChild = args.Any(a => a.StartsWith("--benchmarkId", StringComparison.Ordinal));
// Informational invocations must not pay for (or be blocked by) the validation pass.
bool informational = args.Any(a => a is "--help" or "-h" or "--info" or "--version" || a.StartsWith("--list", StringComparison.Ordinal));
bool validateOnly = args.Contains("--validate-only");
string[] bdnArgs = args.Where(a => a != "--validate-only").ToArray();

if (!isChild && !informational)
{
    Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}, OS: {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical cores");
    Console.WriteLine("Validation pass (exclusion oracle) ...");
    var results = await Validation.RunAllAsync();
    var thirdParty = results.Where(r => r.IsViolation && r.ThirdParty).ToList();
    var fob = results.Where(r => r.IsViolation && !r.ThirdParty).ToList();
    var notes = results.Where(r => r.IsNote).ToList();

    var lines = results.Select(r => $"{(r.Ok ? "ok" : r.IsNote ? "NOTE" : r.ThirdParty ? "THIRD-PARTY VIOLATION" : "LOCKFOB VIOLATION")}\t{r.Library}\t{r.Scenario}\t{r.Failure}").ToList();
    Directory.CreateDirectory("BenchmarkDotNet.Artifacts");
    File.WriteAllLines(Path.Combine("BenchmarkDotNet.Artifacts", "validation-results.tsv"), lines);

    Console.WriteLine($"Validation: {results.Count} checks, {results.Count(r => r.Ok)} ok, {notes.Count} note(s), {thirdParty.Count} third-party violation(s), {fob.Count} LockFob violation(s).");
    foreach (var r in notes)
    {
        Console.WriteLine($"  NOTE {r.Library} / {r.Scenario}: {r.Failure}");
    }

    if (thirdParty.Count > 0)
    {
        Console.WriteLine("THIRD-PARTY VIOLATIONS (recorded, not a failure of this build; timings for these cases are not meaningful):");
        foreach (var r in thirdParty)
        {
            Console.WriteLine($"  !! {r.Library} / {r.Scenario}: {r.Failure}");
        }
    }

    if (fob.Count > 0)
    {
        Console.Error.WriteLine("LOCKFOB VIOLATIONS - aborting, nothing was timed:");
        foreach (var r in fob)
        {
            Console.Error.WriteLine($"  {r.Library} / {r.Scenario}: {r.Failure}");
        }

        return 1;
    }

    if (validateOnly)
    {
        return 0;
    }
}

BenchmarkSwitcher.FromAssembly(typeof(MutexUncontendedBench).Assembly).Run(bdnArgs, DefaultConfig.Instance.WithSummaryStyle(SummaryStyle.Default.WithMaxParameterColumnWidth(80)));
return 0;
