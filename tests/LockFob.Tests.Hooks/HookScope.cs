// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.ExceptionServices;
using LockFob.Internal;

namespace LockFob.Tests.Hooks;

/// <summary>
/// Installs <see cref="TestHooks.Handler"/> for the lifetime of the scope. Each rule of the scope runs its action
/// exactly once, the first time its hook point is hit with a subject that matches its predicate.
/// </summary>
/// <remarks>
/// <para>The handler is process-wide static state, so only one scope may be active at a time and tests that use
/// it must not run in parallel (see <see cref="NonParallelHookTests"/> and <c>xunit.runner.json</c>). An action
/// runs synchronously on the thread that hit the hook point; the library never hits a hook while holding its
/// internal lock, so the action may call back into the lock under test. Rules are independent: a hit is offered
/// to every rule, in the order they were added.</para>
/// <para>An exception thrown by an action (e.g. a failed assertion) is caught so it cannot escape into the
/// library and wedge it mid-operation; the first one is stored and rethrown from <see cref="Dispose"/>. Because
/// the scope is normally disposed by a <see langword="using"/> statement, that rethrow happens even while the
/// body is already unwinding with its own exception, and then REPLACES (masks) the body's exception: when a test
/// fails with an exception that came from a hook action, the body may have failed too.</para>
/// </remarks>
internal sealed class HookScope : IDisposable
{
    private readonly Action<HookPoint, object?> _handler;
    private readonly Rule _first;

    /// <summary>Copy-on-write; read by the handler on arbitrary threads.</summary>
    private Rule[] _rules;
    private ExceptionDispatchInfo? _actionException;

    private HookScope(Rule first)
    {
        _first = first;
        _rules = [first];
        _handler = Handle;
    }

    /// <summary>Gets a value indicating whether the first rule's action has run (or started running).</summary>
    public bool Fired => _first.Fired;

    /// <summary>
    /// Installs a handler that runs <paramref name="action"/> the first time <paramref name="point"/> is hit
    /// with a subject for which <paramref name="when"/> returns <see langword="true"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another hook handler is already installed.</exception>
    public static HookScope On(HookPoint point, Func<object?, bool> when, Action action)
    {
        var scope = new HookScope(new Rule(point, when, action));
        if (Interlocked.CompareExchange(ref TestHooks.Handler, scope._handler, null) is not null)
        {
            throw new InvalidOperationException("A test hook handler is already installed; hook scopes cannot overlap.");
        }

        return scope;
    }

    /// <summary>
    /// Adds another rule to this scope: <paramref name="action"/> runs the first time <paramref name="point"/> is
    /// hit with a subject for which <paramref name="when"/> returns <see langword="true"/>. Add rules before
    /// triggering the operation under test (a hit racing with this call may or may not see the new rule).
    /// </summary>
    /// <returns>The rule, whose <see cref="Rule.Fired"/> reports whether its action ran.</returns>
    public Rule Also(HookPoint point, Func<object?, bool> when, Action action)
    {
        var rule = new Rule(point, when, action);
        Rule[] current;
        do
        {
            current = Volatile.Read(ref _rules);
        }
        while (Interlocked.CompareExchange(ref _rules, [.. current, rule], current) != current);

        return rule;
    }

    /// <summary>Removes the handler installed by this scope, then rethrows the first exception an action threw.</summary>
    public void Dispose()
    {
        // Only remove our own handler (Dispose twice, or after another scope took over, is harmless).
        Interlocked.CompareExchange(ref TestHooks.Handler, null, _handler);

        // Rethrow once: a second Dispose (or one during unwinding after the first rethrow) does nothing.
        Interlocked.Exchange(ref _actionException, null)?.Throw();
    }

    private void Handle(HookPoint point, object? subject)
    {
        foreach (var rule in Volatile.Read(ref _rules))
        {
            if (rule.TryClaim(point, subject))
            {
                try
                {
                    rule.Action();
                }
#pragma warning disable CA1031 // Do not catch general exception types: rethrown from Dispose.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    // Keep the first failure; published atomically so Dispose on another thread sees it whole.
                    Interlocked.CompareExchange(ref _actionException, ExceptionDispatchInfo.Capture(ex), null);
                }
            }
        }
    }

    /// <summary>One single-shot rule of a <see cref="HookScope"/>.</summary>
    internal sealed class Rule
    {
        private readonly HookPoint _point;
        private readonly Func<object?, bool> _when;
        private int _fired;

        internal Rule(HookPoint point, Func<object?, bool> when, Action action)
        {
            ArgumentNullException.ThrowIfNull(when);
            ArgumentNullException.ThrowIfNull(action);
            _point = point;
            _when = when;
            Action = action;
        }

        /// <summary>Gets a value indicating whether the action has run (or started running).</summary>
        public bool Fired => Volatile.Read(ref _fired) != 0;

        internal Action Action { get; }

        /// <summary>
        /// Claims the single shot if the hit matches. Claimed before the action runs, so a re-entrant hit of the
        /// same point from inside the action does not run it again.
        /// </summary>
        internal bool TryClaim(HookPoint point, object? subject) =>
            point == _point
            && Volatile.Read(ref _fired) == 0
            && _when(subject)
            && Interlocked.Exchange(ref _fired, 1) == 0;
    }
}

/// <summary>Collection for every test that installs a <see cref="HookScope"/>: never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NonParallelHookTests
{
    /// <summary>The collection name.</summary>
    public const string Name = "Hooks";
}
