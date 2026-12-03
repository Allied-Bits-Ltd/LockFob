// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>Per-host context check and capabilities handed to every scenario.</summary>
public sealed class ScenarioEnvironment
{
    private readonly Action _assertContext;
    private readonly Action<string>? _log;

    public ScenarioEnvironment(Action assertContext, bool isSingleThreaded, bool canBlockThreads, Action<string>? log = null)
    {
        _assertContext = assertContext ?? throw new ArgumentNullException(nameof(assertContext));
        IsSingleThreaded = isSingleThreaded;
        CanBlockThreads = canBlockThreads;
        _log = log;
    }

    public bool IsSingleThreaded { get; }

    public bool CanBlockThreads { get; }

    /// <summary>Throws (typically <see cref="ScenarioFailedException"/>) when not on the host's expected context.</summary>
    public void AssertContext() => _assertContext();

    public void Log(string message) => _log?.Invoke(message);
}
