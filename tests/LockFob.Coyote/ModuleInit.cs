// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.CompilerServices;

namespace LockFob.Coyote;

internal static class ModuleInit
{
    [ModuleInitializer]
    internal static void OptOutOfTelemetry() =>
        Environment.SetEnvironmentVariable("COYOTE_CLI_TELEMETRY_OPTOUT", "1");
}
