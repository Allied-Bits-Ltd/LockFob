// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

public interface IScenario
{
    string Name { get; }

    Task RunAsync(ScenarioEnvironment env, CancellationToken cancellationToken);
}
