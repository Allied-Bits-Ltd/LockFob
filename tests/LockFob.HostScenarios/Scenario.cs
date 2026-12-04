// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>Delegate-based scenario. <c>skipWhen</c> returning non-null skips with that reason.</summary>
public sealed class Scenario : IScenario
{
    private readonly Func<ScenarioEnvironment, CancellationToken, Task> _body;

    public Scenario(string name, Func<ScenarioEnvironment, CancellationToken, Task> body,
        Func<ScenarioEnvironment, string?>? skipWhen = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _body = body ?? throw new ArgumentNullException(nameof(body));
        SkipWhen = skipWhen;
    }

    public string Name { get; }

    public Func<ScenarioEnvironment, string?>? SkipWhen { get; }

    public Task RunAsync(ScenarioEnvironment env, CancellationToken cancellationToken) => _body(env, cancellationToken);
}
