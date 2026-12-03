// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>Thrown by <see cref="Check"/> when a scenario assertion does not hold.</summary>
public sealed class ScenarioFailedException : Exception
{
    public ScenarioFailedException(string message) : base(message) { }
}
