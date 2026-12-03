// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.HostScenarios;

/// <summary>Minimal assertions for scenarios (no test framework dependency).</summary>
public static class Check
{
    public static void True(bool condition, string what)
    {
        if (!condition)
            throw new ScenarioFailedException(what);
    }

    public static void False(bool condition, string what)
    {
        if (condition)
            throw new ScenarioFailedException(what);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new ScenarioFailedException($"{what}: expected <{expected}>, actual <{actual}>");
    }

    public static async Task<TEx> ThrowsAsync<TEx>(Func<Task> action, string what) where TEx : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TEx ex)
        {
            return ex;
        }
        catch (ScenarioFailedException)
        {
            // A failed check inside the action is the real failure: report it unchanged.
            throw;
        }
        catch (Exception ex)
        {
            throw new ScenarioFailedException($"{what}: expected {typeof(TEx).Name}, got {ex.GetType().Name}");
        }
        throw new ScenarioFailedException($"{what}: expected {typeof(TEx).Name}, nothing was thrown");
    }

    /// <summary>Accepts any <see cref="OperationCanceledException"/> (including TaskCanceledException).</summary>
    public static async Task CancelledAsync(Func<Task> action, string what)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new ScenarioFailedException($"{what}: expected cancellation, got {ex.GetType().Name}");
        }
        throw new ScenarioFailedException($"{what}: expected cancellation, nothing was thrown");
    }
}
