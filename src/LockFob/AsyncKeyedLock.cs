// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

/// <summary>
/// A set of non-reentrant, first-in-first-out asynchronous mutual-exclusion locks, one per key.
/// </summary>
/// <remarks>
/// <para>For each key the semantics are exactly those of <see cref="AsyncLock"/>: waiters are granted in
/// arrival order, ownership is handed directly to the oldest waiter on release, releases are token-checked,
/// and continuations of granted waits always run asynchronously. Different keys never interact except
/// through the internal map of live keys.</para>
/// <para>Per-key state exists only while the key is held or waited on; it is created on demand and
/// removed as soon as its last holder or waiter leaves. All key comparisons go through the comparer
/// supplied at construction (or <see cref="EqualityComparer{T}.Default"/>); the lock never compares keys
/// itself. If the comparer throws during an acquisition call, the exception propagates from that call and no
/// state for it is left behind. If it throws on a release, cancellation or timeout exit path, the exception is
/// swallowed and a retired entry may remain until the next acquisition of that key (see <see cref="Count"/>). Keys are retained (referenced) only while they are held or waited on.</para>
/// <para>The lock is not reentrant: a holder of a key that acquires the same key again and awaits the result
/// waits for itself and never completes. A <see cref="Releaser"/> may be disposed on any thread.</para>
/// </remarks>
/// <typeparam name="TKey">The key type.</typeparam>
/// <example>
/// <para>Serialize work per customer while different customers proceed in parallel:</para>
/// <code language="csharp">
/// var keyed = new AsyncKeyedLock&lt;string&gt;();
///
/// using (await keyed.LockAsync("customer-42", cancellationToken))
/// {
///     // one holder per key; other keys proceed independently
/// }
/// </code>
/// <para>Compare keys case-insensitively by passing a comparer:</para>
/// <code language="csharp">
/// var files = new AsyncKeyedLock&lt;string&gt;(StringComparer.OrdinalIgnoreCase);
/// </code>
/// </example>
public sealed class AsyncKeyedLock<TKey>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _map;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a keyed lock that compares keys with <see cref="EqualityComparer{T}.Default"/>.</summary>
    public AsyncKeyedLock()
        : this(null, TimeProvider.System)
    {
    }

    /// <summary>Creates a keyed lock that compares keys with <paramref name="comparer"/>.</summary>
    /// <param name="comparer">
    /// The comparer used for every key comparison, or <see langword="null"/> for
    /// <see cref="EqualityComparer{T}.Default"/>.
    /// </param>
    public AsyncKeyedLock(IEqualityComparer<TKey>? comparer)
        : this(comparer, TimeProvider.System)
    {
    }

    /// <summary>
    /// Creates a keyed lock that compares keys with <paramref name="comparer"/> and uses
    /// <paramref name="timeProvider"/> for timeouts.
    /// </summary>
    /// <param name="comparer">
    /// The comparer used for every key comparison, or <see langword="null"/> for
    /// <see cref="EqualityComparer{T}.Default"/>.
    /// </param>
    /// <param name="timeProvider">The time provider used to create timeout timers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public AsyncKeyedLock(IEqualityComparer<TKey>? comparer, TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _map = new ConcurrentDictionary<TKey, Entry>(comparer ?? EqualityComparer<TKey>.Default);
    }

    /// <summary>Gets the number of keys that are currently held or waited on.</summary>
    /// <remarks>
    /// The value is a snapshot and may be stale as soon as it is returned. It may transiently include a key
    /// whose last holder or waiter is just leaving. Once every releaser has been disposed and every acquisition
    /// task has completed, it is 0, unless the key comparer threw while a release, cancellation or timeout was
    /// removing a retired entry: that entry stays until the next acquisition of its key cleans it up.
    /// </remarks>
    public int Count => _map.Count;

    /// <summary>
    /// Returns a diagnostic snapshot: the key count and, per entry, its holder token, queue length, reference count
    /// and retired flag. Each entry is described under its own lock (the snapshot is not atomic across keys). Keys
    /// are identified by entry identity only, never by calling the key's or comparer's methods.
    /// </summary>
    internal StateDump Describe()
    {
        var sb = new System.Text.StringBuilder("AsyncKeyedLock: Count=")
            .Append(_map.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        bool anyGrantable = false;
        int written = 0;
        foreach (var pair in _map)
        {
            var entry = pair.Value;
            bool grantable;
            if (written++ == StateDump.MaxItems)
            {
                _ = sb.AppendLine().Append("  ...");
            }

            var line = new System.Text.StringBuilder("  entry").Append(StateDump.Id(entry)).Append(": ");
            lock (entry.State.Sync)
            {
                StateDump.AppendMutexLocked(line, entry.State, out grantable);
                _ = line.Append(" refs=").Append(entry.RefCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (entry.Retired)
                {
                    _ = line.Append(" retired");
                }
            }

            anyGrantable |= grantable;
            if (written <= StateDump.MaxItems || grantable)
            {
                _ = sb.AppendLine().Append(line);
            }
        }

        return new StateDump(sb.ToString(), anyGrantable);
    }

    /// <summary>
    /// Returns the entry currently mapped for <paramref name="key"/>, or <see langword="null"/>. White-box test
    /// accessor (snapshot; the entry may be retired or replaced as soon as it is returned).
    /// </summary>
    internal Entry? PeekEntryForTesting(TKey key) => _map.TryGetValue(key, out Entry? entry) ? entry : null;

    /// <summary>Gets a value indicating whether <paramref name="key"/> is currently held.</summary>
    /// <param name="key">The key.</param>
    /// <returns><see langword="true"/> if some acquisition currently holds <paramref name="key"/>.</returns>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public bool IsHeld(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (!_map.TryGetValue(key, out Entry? entry))
        {
            return false;
        }

        lock (entry.State.Sync)
        {
            return !entry.State.IsFree;
        }
    }

    /// <summary>Acquires the lock for <paramref name="key"/> asynchronously, waiting in FIFO order if it is held.</summary>
    /// <param name="key">The key to lock.</param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="Releaser"/> once the key is acquired; dispose the releaser to
    /// release it. Completes synchronously when the key is free and no one is waiting for it.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> is <see langword="null"/>. Thrown synchronously, before any other check.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the key was acquired (also when it is already
    /// canceled on entry, even if the key is free).
    /// </exception>
    /// <remarks>
    /// Exceptions thrown by the key comparer propagate synchronously from this call. If the key is handed to
    /// this caller at the same moment the token is canceled, exactly one outcome wins: either the task completes
    /// with an acquired releaser (which the caller then owns and must dispose) or it is canceled and the caller
    /// never held the key.
    /// </remarks>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "API shape fixed by the design; the overloads differ in their second required parameter (CancellationToken vs TimeSpan), so no call is ambiguous.")]
    public ValueTask<Releaser> LockAsync(TKey key, CancellationToken cancellationToken = default)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        return AcquireAsync(key, Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Acquires the lock for <paramref name="key"/> asynchronously, waiting in FIFO order if it is held, and fails
    /// with <see cref="TimeoutException"/> if it is not acquired within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="key">The key to lock.</param>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if the key is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="Releaser"/> once the key is acquired; dispose the releaser to
    /// release it. Completes synchronously when the key is free and no one is waiting for it.
    /// </returns>
    /// <remarks>
    /// <para>If the key is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with an acquired releaser (which the caller
    /// then owns and must dispose) or it fails and the caller never held the key.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no waiter or reference to the key is left behind. Exceptions thrown by the
    /// key comparer also propagate synchronously from this call.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> is <see langword="null"/>. Thrown synchronously, before any other check.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any check other than the null-key check and
    /// without changing state.
    /// </exception>
    /// <exception cref="TimeoutException">The key was not acquired within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the key was acquired (also when it is already
    /// canceled on entry, even if the key is free).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See LockAsync(TKey, CancellationToken).")]
    public ValueTask<Releaser> LockAsync(TKey key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(key, timeout, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Tries to acquire the lock for <paramref name="key"/> asynchronously, waiting in FIFO order for at most
    /// <paramref name="timeout"/> if it is held.
    /// </summary>
    /// <param name="key">The key to lock.</param>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if the key is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an acquired <see cref="Releaser"/> once the key is acquired, or with a
    /// releaser whose <see cref="Releaser.IsAcquired"/> is <see langword="false"/> if the timeout elapsed first.
    /// Completes synchronously when the key is free and no one is waiting for it.
    /// </returns>
    /// <remarks>
    /// <para>If the key is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with an acquired releaser (which the caller
    /// then owns and must dispose) or the caller never held the key.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no waiter or reference to the key is left behind. Exceptions thrown by the
    /// key comparer also propagate synchronously from this call.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> is <see langword="null"/>. Thrown synchronously, before any other check.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any check other than the null-key check and
    /// without changing state.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the key was acquired (also when it is already
    /// canceled on entry, even if the key is free).
    /// </exception>
    public ValueTask<Releaser> TryLockAsync(TKey key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(key, timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>Acquires the lock for <paramref name="key"/> only if it is free and no one is waiting for it.</summary>
    /// <param name="key">The key to lock.</param>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release the key; otherwise a default releaser whose
    /// <see cref="Releaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if the key was acquired.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// Never waits, never queues and never creates a timer. Fails while anyone is queued for
    /// <paramref name="key"/>, even if the key appears free for a moment. Exceptions thrown by the key comparer
    /// propagate from this call.
    /// </remarks>
    public bool TryLock(TKey key, out Releaser releaser)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        while (true)
        {
            Entry entry = Lookup(key);
            lock (entry.State.Sync)
            {
                if (!entry.Retired)
                {
                    if (entry.State.TryAcquireLocked(out ulong token))
                    {
                        entry.RefCount++;
                        releaser = new Releaser(entry, this, token);
                        return true;
                    }

                    // Not acquired: the key is held or waited on, so other references keep the entry alive, and
                    // no reference was taken here, so there is nothing to give back.
                    releaser = default;
                    return false;
                }
            }

            // Help remove the retired entry, then retry with a fresh one. Remove by the key this call looked up
            // (not entry.Key): with a comparer that breaks its contract, entry.Key might not find the entry that
            // this very lookup returned, and the loop would never make progress.
            RemoveExact(key, entry);
        }
    }

    /// <summary>Gets the entry for <paramref name="key"/>, creating and publishing a new one if needed.</summary>
    private Entry Lookup(TKey key)
    {
        // The factory may run more than once under contention; only the published entry is ever used.
        Entry entry = _map.GetOrAdd(key, static k => new Entry(k));
        TestHooks.Hit(HookPoint.KeyedAfterLookup, entry);
        return entry;
    }

    /// <summary>
    /// Shared acquisition path; <paramref name="timeout"/> is already validated. Order (as in
    /// <see cref="AsyncLock"/>): canceled token (no entry is created), join an entry (helping remove a retired one
    /// and retrying), fast path, zero timeout (fails without a waiter, a timer or a reference), then enqueue and
    /// arm.
    /// </summary>
    private ValueTask<Releaser> AcquireAsync(TKey key, TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<Releaser>(Task.FromCanceled<Releaser>(cancellationToken));
        }

        KeyedWaiter? waiter = null;
        while (true)
        {
            Entry entry = Lookup(key);
            lock (entry.State.Sync)
            {
                if (!entry.Retired)
                {
                    if (entry.State.TryAcquireLocked(out ulong token))
                    {
                        entry.RefCount++;
                        return new ValueTask<Releaser>(new Releaser(entry, this, token));
                    }

                    // Not free. With a zero timeout no reference is taken: the key is held or waited on, so other
                    // references keep the entry alive and there is nothing to give back (as in TryLock).
                    if (timeout != TimeSpan.Zero)
                    {
                        entry.RefCount++;
                        waiter = RentWaiter(entry);
                        waiter.ThrowOnTimeout = throwOnTimeout;
                        entry.State.Queue.Enqueue(waiter);
                    }

                    break;
                }
            }

            // Help remove the retired entry, then retry with a fresh one. Remove by the key this call looked up
            // (not entry.Key): with a comparer that breaks its contract, entry.Key might not find the entry that
            // this very lookup returned, and the loop would never make progress.
            RemoveExact(key, entry);
        }

        if (waiter is null)
        {
            // Zero timeout and the key is not available: fail immediately.
            return throwOnTimeout
                ? new ValueTask<Releaser>(Task.FromException<Releaser>(new TimeoutException()))
                : default;
        }

        TestHooks.Hit(HookPoint.AfterEnqueue, waiter);

        if (cancellationToken.CanBeCanceled || timeout != Timeout.InfiniteTimeSpan)
        {
            Arm(waiter, timeout, cancellationToken);
        }

        return waiter.ValueTask;
    }

    /// <summary>
    /// Attaches cancellation/timeout to an enqueued waiter. If arming throws, the waiter is withdrawn (giving
    /// back its reference to the entry) before the exception propagates.
    /// </summary>
    private void Arm(KeyedWaiter waiter, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Entry entry = waiter.Entry;
        try
        {
            WaitArming.Arm(waiter, entry.State.Sync, cancellationToken, timeout, _timeProvider);
        }
        catch
        {
            // Not armed. Withdraw the waiter; a synchronous cancellation callback may already have removed
            // (and cancelled) it, or a concurrent release may already have granted it.
            // Keep in sync with AsyncLock.Arm (plus the exit of the waiter's entry reference).
            bool removed;
            bool retired = false;
            lock (entry.State.Sync)
            {
                removed = entry.State.Queue.Remove(waiter);
                if (removed)
                {
                    retired = ExitReferenceLocked(entry);
                }
            }

            if (retired)
            {
                RemoveRetiredNoThrow(entry);
            }

            if (!removed)
            {
                // If it was granted, nobody will ever see the releaser: release it once it is delivered.
                waiter.Poison();
                _ = waiter.Task.ContinueWith(
                    static t => t.Result.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            throw;
        }
    }

    // Keep in sync with AsyncLock.Release (plus reference counting and retirement of the entry).
    private void Release(Entry entry, ulong token)
    {
        Waiter<Releaser>? granted;
        ulong grantedToken;
        bool armed = false;
        bool retired = false;
        lock (entry.State.Sync)
        {
            if (!entry.State.ReleaseLocked(token, out granted, out grantedToken))
            {
                // Stale or repeated release: this releaser's acquisition no longer holds the key.
                return;
            }

            if (granted is null)
            {
                retired = ExitReferenceLocked(entry);
            }
            else
            {
                // Hand-off: the holder's reference ends and the waiter's (counted when it queued) continues
                // as the holder's, so RefCount is decremented by exactly one overall.
                entry.RefCount--;
                armed = granted.Armed;
            }
        }

        if (granted is null)
        {
            if (retired)
            {
                RemoveRetiredNoThrow(entry);
            }

            return;
        }

        TestHooks.Hit(HookPoint.BeforeComplete, granted);

        // Complete first, then disarm: ownership is delivered even if disarming misbehaves. A cancellation or
        // timeout callback that fires in between finds the waiter dequeued and does nothing.
        granted.TrySetResult(new Releaser(entry, this, grantedToken));

        if (armed)
        {
            WaitArming.Disarm(granted, fromCancellationCallback: false);
        }

        granted.CompleterDone();
    }

    /// <summary>
    /// Ends one reference (holder or waiter) to <paramref name="entry"/>; retires the entry when it was the
    /// last. Returns true if the caller retired it and must remove it from the map after leaving the entry
    /// lock. Caller holds the entry lock.
    /// </summary>
    private static bool ExitReferenceLocked(Entry entry)
    {
        if (--entry.RefCount == 0)
        {
            entry.Retired = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Removes <paramref name="entry"/> from the map only if the map still maps <paramref name="key"/> to this
    /// very entry. Never call while holding an entry lock. The comparer may throw.
    /// </summary>
    private void RemoveExact(TKey key, Entry entry)
    {
        TestHooks.Hit(HookPoint.KeyedBeforeRemove, entry);
        _ = TryRemoveExactCore(key, entry);
    }

    /// <summary>
    /// The map operation behind <see cref="RemoveExact"/> and <see cref="RemoveRetiredNoThrow"/>. Returns false if
    /// the map no longer maps <paramref name="key"/> to <paramref name="entry"/> (someone already helped remove
    /// it). The comparer may throw.
    /// </summary>
    private bool TryRemoveExactCore(TKey key, Entry entry)
    {
#if NET
        return _map.TryRemove(KeyValuePair.Create(key, entry));
#else
        // Compares values with EqualityComparer<Entry>.Default; Entry does not override Equals, so this is
        // reference equality.
        return ((ICollection<KeyValuePair<TKey, Entry>>)_map).Remove(new KeyValuePair<TKey, Entry>(key, entry));
#endif
    }

    /// <summary>
    /// <see cref="RemoveExact"/> for exit paths (release, cancellation), which must not fail. If the comparer
    /// throws, the retired entry stays in the map; it can no longer be joined, and the next acquisition of its
    /// key removes it (or surfaces the comparer's exception itself).
    /// </summary>
    private void RemoveRetiredNoThrow(Entry entry)
    {
        TestHooks.Hit(HookPoint.KeyedBeforeRemove, entry);
        try
        {
            // Exit paths remove by entry.Key (the key the entry was created for). A false result means someone
            // already helped remove the retired entry, which is fine.
            _ = TryRemoveExactCore(entry.Key, entry);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch
#pragma warning restore CA1031
        {
            // See remarks: a misbehaving comparer must not fail a release or strand a cancelled waiter.
        }
    }

    /// <summary>
    /// Releases a key acquired through <see cref="LockAsync(TKey, CancellationToken)"/>,
    /// <see cref="LockAsync(TKey, TimeSpan, CancellationToken)"/>,
    /// <see cref="TryLockAsync(TKey, TimeSpan, CancellationToken)"/> or <see cref="TryLock"/>.
    /// </summary>
    /// <remarks>
    /// Each releaser carries the per-key state and the token of the acquisition it represents. Disposing it
    /// releases the key only if that acquisition still holds it, so disposing a releaser (or a copy of it) more
    /// than once never releases a later owner of the same key. Disposing a default releaser does nothing.
    /// Disposal may happen on any thread.
    /// </remarks>
    public readonly struct Releaser : IDisposable
    {
        private readonly Entry? _entry;
        private readonly AsyncKeyedLock<TKey>? _owner;
        private readonly ulong _token;

        internal Releaser(Entry entry, AsyncKeyedLock<TKey> owner, ulong token)
        {
            _entry = entry;
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents an acquisition of a key.</summary>
        public bool IsAcquired => _entry is not null;

        /// <summary>
        /// Releases the key if this releaser's acquisition still holds it, handing it to the oldest waiter for
        /// that key if any; otherwise does nothing.
        /// </summary>
        public void Dispose()
        {
            if (_entry is not null)
            {
                _owner!.Release(_entry, _token);
            }
        }
    }

    /// <summary>
    /// Per-key state: the mutex core plus the number of live references (holders and waiters). All fields
    /// are guarded by <c>State.Sync</c>. Once <see cref="Retired"/> is set it is never cleared and the entry is
    /// never joined again; it is never pooled, reused or re-keyed. Must not override
    /// <see cref="object.Equals(object)"/>: map removal relies on reference equality.
    /// </summary>
    internal sealed class Entry
    {
        internal readonly TKey Key;
        internal readonly MutexState<Releaser> State = new();
        internal int RefCount;
        internal bool Retired;

        internal Entry(TKey key)
        {
            Key = key;
        }
    }

#if NET
    // Idle waiters for reuse, shared by all keys of this lock; created by the first wait that has to queue.
    private WaiterPool<KeyedWaiter, Releaser>? _pool;
#endif

    /// <summary>A pooled waiter (.NET) or a new one, for a wait on <paramref name="entry"/>.</summary>
    private KeyedWaiter RentWaiter(Entry entry)
    {
#if NET
        var pool = _pool ??= new WaiterPool<KeyedWaiter, Releaser>();
        var waiter = pool.TryRent();
        if (waiter is not null)
        {
            waiter.Entry = entry;
            return waiter;
        }

        return new KeyedWaiter(this, entry) { Pool = pool };
#else
        return new KeyedWaiter(this, entry);
#endif
    }

    private sealed class KeyedWaiter : Waiter<Releaser>
    {
        private readonly AsyncKeyedLock<TKey> _owner;

        internal KeyedWaiter(AsyncKeyedLock<TKey> owner, Entry entry)
        {
            _owner = owner;
            Entry = entry;
        }

        /// <summary>The entry of the key this wait is for (per use; cleared when the waiter is pooled).</summary>
        internal Entry Entry { get; set; }

        // An idle waiter must not keep the entry, and through it the key, reachable.
        protected override void ResetForReuse() => Entry = null!;

        // Keep in sync with AsyncLock.LockWaiter.Abort (plus the exit of the waiter's entry reference).
        internal override void Abort(AbortReason reason, bool fromCancellationCallback)
        {
            bool removed;
            bool armed = false;
            bool retired = false;
            lock (Entry.State.Sync)
            {
                removed = Entry.State.Queue.Remove(this);
                if (removed)
                {
                    armed = Armed;
                    retired = ExitReferenceLocked(Entry);
                }
            }

            if (!removed)
            {
                // Already granted or aborted by someone else.
                return;
            }

            // Remove a retired entry from the map BEFORE completing the waiter, so the map is empty once every
            // acquisition task has completed.
            if (retired)
            {
                _owner.RemoveRetiredNoThrow(Entry);
            }

            TestHooks.Hit(HookPoint.BeforeAbortComplete, this);

            // Complete first, then disarm (same order as Release).
            if (reason == AbortReason.Canceled)
            {
                TrySetCanceled(Token);
            }
            else if (ThrowOnTimeout)
            {
                TrySetException(new TimeoutException());
            }
            else
            {
                TrySetResult(default);
            }

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback);
            }

            CompleterDone();
        }
    }
}
