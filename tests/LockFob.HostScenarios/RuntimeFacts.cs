// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LockFob.HostScenarios;

public static class RuntimeFacts
{
    public static string Framework => RuntimeInformation.FrameworkDescription;

    public static string Architecture => RuntimeInformation.ProcessArchitecture.ToString();

    public static bool IsBrowser => RuntimeInformation.IsOSPlatform(OSPlatform.Create("BROWSER"));

    /// <summary>False in the browser (no reliable public threading check); true elsewhere.</summary>
    public static bool IsMultithreaded => !IsBrowser;

    /// <summary>
    /// <c>RuntimeFeature.IsDynamicCodeSupported</c> (false under Native AOT); null on netstandard2.0, where it is not
    /// available.
    /// </summary>
    public static bool? IsDynamicCodeSupported =>
#if NET
        System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
#else
        null;
#endif

    /// <summary>TargetFrameworkAttribute of the loaded LockFob assembly.</summary>
    public static string LibraryTarget =>
        typeof(AsyncLock).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ?? "unknown";
}
