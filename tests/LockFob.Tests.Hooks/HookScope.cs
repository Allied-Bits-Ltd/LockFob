// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.ExceptionServices;
using LockFob.Internal;

namespace LockFob.Tests.Hooks;

/// <summary>
/// Installs <see cref="TestHooks.Handler"/> for the lifetime of the scope and runs an action exactly once,
/// the first time a given hook point is hit with a subject that matches a predicate.
/// </summary>
/// <remarks>
/// The handler is process-wide static state, so only one scope may be active at a time and tests that use
/// it must not run in parallel (see <see cref="NonParallelHookTests"/> and <c>xunit.runner.json</c>). The action
/// runs synchronously on the thread that hit the hook point; the library never hits a hook while holding
/// its internal lock, so the action may call back into the lock under test. An exception thrown by the action
/// (e.g. a failed assertion) is caught so it cannot escape into the library and wedge it mid-operation; it is
/// stored and rethrown from <see cref="Dispose"/>.
/// </remarks>
internal sealed class HookScope : IDisposable
{
    private readonly HookPoint _point;
    private readonly Func<object?, bool> _when;
    private readonly Action _action;
    private readonly Action<HookPoint, object?> _handler;
    private int _fired;
    private ExceptionDispatchInfo? _actionException;

    private HookScope(HookPoint point, Func<object?, bool> when, Action action)
    {
        _point = point;
        _when = when;
        _action = action;
        _handler = Handle;
    }

    /// <summary>Gets a value indicating whether the action has run (or started running).</summary>
    public bool Fired => Volatile.Read(ref _fired) != 0;

    /// <summary>
    /// Installs a handler that runs <paramref name="action"/> the first time <paramref name="point"/> is hit
    /// with a subject for which <paramref name="when"/> returns <see langword="true"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another hook handler is already installed.</exception>
    public static HookScope On(HookPoint point, Func<object?, bool> when, Action action)
    {
        ArgumentNullException.ThrowIfNull(when);
        ArgumentNullException.ThrowIfNull(action);

        var scope = new HookScope(point, when, action);
        if (Interlocked.CompareExchange(ref TestHooks.Handler, scope._handler, null) is not null)
        {
            throw new InvalidOperationException("A test hook handler is already installed; hook scopes cannot overlap.");
        }

        return scope;
    }

    /// <summary>Removes the handler installed by this scope, then rethrows any exception the action threw.</summary>
    public void Dispose()
    {
        // Only remove our own handler (Dispose twice, or after another scope took over, is harmless).
        Interlocked.CompareExchange(ref TestHooks.Handler, null, _handler);

        // Rethrow once: a second Dispose (or one during unwinding after the first rethrow) does nothing.
        Interlocked.Exchange(ref _actionException, null)?.Throw();
    }

    private void Handle(HookPoint point, object? subject)
    {
        // Claim the single shot before running the action, so a re-entrant hit of the same point from
        // inside the action does not run it again.
        if (point != _point || Volatile.Read(ref _fired) != 0 || !_when(subject))
        {
            return;
        }

        if (Interlocked.Exchange(ref _fired, 1) == 0)
        {
            try
            {
                _action();
            }
#pragma warning disable CA1031 // Do not catch general exception types: rethrown from Dispose.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _actionException = ExceptionDispatchInfo.Capture(ex);
            }
        }
    }
}

/// <summary>Collection for every test that installs a <see cref="HookScope"/>: never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NonParallelHookTests
{
    /// <summary>The collection name.</summary>
    public const string Name = "Hooks";
}
