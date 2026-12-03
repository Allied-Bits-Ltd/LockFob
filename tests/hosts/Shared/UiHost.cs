// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using LockFob.HostScenarios;

namespace LockFob.Host.Ui;

/// <summary>
/// Harness shared by the desktop UI hosts: validates the settings, runs the common and UI scenarios on the UI thread,
/// writes the report and keeps the exit code. A harness error reported at any time (unhandled exception) replaces
/// the scenario report and wins over a report written later.
/// </summary>
internal sealed class UiHost
{
    /// <summary>The variant is the target framework this build was compiled for.</summary>
#if NETFRAMEWORK
    public const string OwnVariant = "net481";
#else
    public const string OwnVariant = "net10";
#endif

    private readonly string _host;
    private readonly Type _expectedContextType;
    private readonly object _gate = new();
    private bool _harnessErrorWritten;

    public UiHost(string host, Type expectedContextType, HostSettings settings)
    {
        _host = host;
        _expectedContextType = expectedContextType;
        Settings = settings;
    }

    public HostSettings Settings { get; }

    /// <summary>Exit code for the process: 2 until a report was written.</summary>
    public int ExitCode { get; private set; } = 2;

    public static string Usage(string host) =>
        $"{host} host: set LOCKFOB_HOST_RESULTS=<report.json> [LOCKFOB_HOST_VARIANT={OwnVariant}] [LOCKFOB_HOST_FILTER=name;name]";

    /// <summary>Runs every scenario on the calling (UI) thread and writes the report. Never throws.</summary>
    public async Task<int> RunAsync(Func<TimeSpan, Action, IDisposable> startUiTimer)
    {
        HostReport report;
        try
        {
            string? requested = Environment.GetEnvironmentVariable("LOCKFOB_HOST_VARIANT");
            if (!string.IsNullOrWhiteSpace(requested) && requested != OwnVariant)
            {
                report = HarnessFailure($"LOCKFOB_HOST_VARIANT '{requested}' does not match this build ({OwnVariant})");
            }
            else
            {
                int uiThreadId = Environment.CurrentManagedThreadId;
                var env = new ScenarioEnvironment(() => AssertOnUi(uiThreadId), isSingleThreaded: false, canBlockThreads: false);
                var scenarios = new List<IScenario>(CommonScenarios.All);
                scenarios.AddRange(UiScenarios.Create(startUiTimer));
                report = await ScenarioRunner.RunAsync(_host, OwnVariant, env, scenarios, Settings.Filter);
            }
        }
        catch (Exception ex)
        {
            report = HarnessFailure(ex.ToString());
        }

        lock (_gate)
        {
            if (!_harnessErrorWritten)
                Write(report);
            return ExitCode;
        }
    }

    /// <summary>Writes a harness-error report (replacing any earlier report) and returns the exit code (2).</summary>
    public int ReportHarnessError(string error)
    {
        lock (_gate)
        {
            if (!_harnessErrorWritten)
            {
                _harnessErrorWritten = true;
                Write(HarnessFailure(error));
            }
            return ExitCode;
        }
    }

    private void AssertOnUi(int uiThreadId)
    {
        int thread = Environment.CurrentManagedThreadId;
        Type? context = SynchronizationContext.Current?.GetType();
        if (thread != uiThreadId || context != _expectedContextType)
        {
            throw new ScenarioFailedException(string.Format(CultureInfo.InvariantCulture,
                "not on the UI context: thread {0} (UI thread {1}), SynchronizationContext {2} (expected {3})",
                thread, uiThreadId, context?.FullName ?? "null", _expectedContextType.FullName));
        }
    }

    private void Write(HostReport report)
    {
        try
        {
            HostReportWriter.WriteToFile(report, Settings.ResultsPath!);
            ExitCode = report.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Could not write the host report to " + Settings.ResultsPath + ": " + ex);
            ExitCode = 2;
        }
    }

    private HostReport HarnessFailure(string error) => new()
    {
        Host = _host,
        Variant = OwnVariant,
        Framework = RuntimeFacts.Framework,
        Architecture = RuntimeFacts.Architecture,
        IsBrowser = RuntimeFacts.IsBrowser,
        IsMultithreaded = RuntimeFacts.IsMultithreaded,
        LibraryTarget = RuntimeFacts.LibraryTarget,
        HarnessError = error,
    };
}

/// <summary>Runs an action once when disposed (timer stoppers).</summary>
internal sealed class DisposeAction : IDisposable
{
    private Action? _action;

    public DisposeAction(Action action) => _action = action;

    public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
}
