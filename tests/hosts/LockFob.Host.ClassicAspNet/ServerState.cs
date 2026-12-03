// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Host.ClassicAspNet;

/// <summary>Results accumulated by the site over its lifetime, and the load scenarios' shared state.</summary>
internal sealed class ServerState
{
    private readonly object _gate = new();
    private readonly List<ScenarioResult> _results = [];
    private readonly Dictionary<string, LoadScenario> _load;
    private string? _contextType;
    private bool _contextSeen;
    private string? _harnessError;

    /// <summary>Prefix of this host's own scenario names (Classic.KeyedBurst, ...).</summary>
    public const string ScenarioPrefix = "Classic";

    public ServerState(string host, string variant)
    {
        Host = host;
        Variant = variant;
        LoadScenario[] load =
        [
            new KeyedBurst(ScenarioPrefix + ".KeyedBurst"),
            new ReaderWriterBurst(ScenarioPrefix + ".ReaderWriterBurst"),
            Aborted = new AbortedRequests(ScenarioPrefix + ".AbortedRequests"),
        ];
        _load = load.ToDictionary(s => s.Name, StringComparer.Ordinal);
    }

    public string Host { get; }

    public string Variant { get; }

    public AbortedRequests Aborted { get; }

    public LoadScenario? FindLoad(string name) => _load.TryGetValue(name, out LoadScenario? s) ? s : null;

    public void SetHarnessError(string error)
    {
        lock (_gate)
            _harnessError ??= error;
    }

    /// <summary>Records the synchronization context type seen inside a request; differing types are a harness error.</summary>
    public void ObserveContext(string? contextType)
    {
        lock (_gate)
        {
            if (!_contextSeen)
            {
                _contextSeen = true;
                _contextType = contextType;
            }
            else if (_contextType != contextType)
            {
                _harnessError ??= $"requests observed different synchronization contexts: '{_contextType}' and '{contextType}'";
            }
        }
    }

    public void Record(ScenarioResult result)
    {
        lock (_gate)
            _results.Add(result);
    }

    public HostReport BuildReport()
    {
        lock (_gate)
        {
            var report = new HostReport
            {
                Host = Host,
                Variant = Variant,
                Framework = RuntimeFacts.Framework,
                Architecture = RuntimeFacts.Architecture,
                IsBrowser = RuntimeFacts.IsBrowser,
                IsMultithreaded = RuntimeFacts.IsMultithreaded,
                LibraryTarget = RuntimeFacts.LibraryTarget,
                DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
                ContextType = _contextType,
                HarnessError = _harnessError,
            };
            foreach (ScenarioResult r in _results)
                report.Scenarios.Add(r);
            return report;
        }
    }
}
