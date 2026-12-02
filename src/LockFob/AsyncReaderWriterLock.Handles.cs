// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob;

public sealed partial class AsyncReaderWriterLock
{
    /// <summary>
    /// Releases a read acquisition obtained through <see cref="ReadLockAsync(CancellationToken)"/>,
    /// <see cref="ReadLockAsync(TimeSpan, CancellationToken)"/>,
    /// <see cref="TryReadLockAsync(TimeSpan, CancellationToken)"/> or <see cref="TryReadLock"/>.
    /// </summary>
    /// <remarks>
    /// Each read acquisition carries its own token. Disposing the releaser releases that acquisition only if it
    /// is still active, so disposing a releaser (or a copy of it) more than once never releases another reader.
    /// Disposing a default releaser does nothing. Disposal may happen on any thread and never throws.
    /// </remarks>
    public readonly struct ReadReleaser : IDisposable
    {
        private readonly AsyncReaderWriterLock? _owner;
        private readonly ulong _token;

        internal ReadReleaser(AsyncReaderWriterLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents a read acquisition.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the read acquisition if it is still active, granting queued requests that become
        /// compatible; otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.ReleaseRead(_token);
    }

    /// <summary>
    /// Releases a write acquisition obtained through <see cref="WriteLockAsync(CancellationToken)"/>,
    /// <see cref="WriteLockAsync(TimeSpan, CancellationToken)"/>,
    /// <see cref="TryWriteLockAsync(TimeSpan, CancellationToken)"/> or <see cref="TryWriteLock"/>.
    /// </summary>
    /// <remarks>
    /// The releaser carries the token of its acquisition. Disposing it releases the lock only if that acquisition
    /// still holds it, so disposing a releaser (or a copy of it) more than once never releases a later writer.
    /// Disposing a default releaser does nothing. Disposal may happen on any thread and never throws.
    /// </remarks>
    public readonly struct WriteReleaser : IDisposable
    {
        private readonly AsyncReaderWriterLock? _owner;
        private readonly ulong _token;

        internal WriteReleaser(AsyncReaderWriterLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents a write acquisition.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the write acquisition if it still holds the lock, granting queued requests in FIFO order;
        /// otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.ReleaseWrite(_token);

        /// <summary>
        /// Atomically converts this write acquisition into a read acquisition: no other writer can acquire the
        /// lock in between. Queued read requests at the head of the queue are then granted together with it; a
        /// queued write request (and everything behind it) keeps waiting.
        /// </summary>
        /// <returns>
        /// A new <see cref="ReadReleaser"/> for the read acquisition; dispose it to release read access.
        /// </returns>
        /// <remarks>
        /// After a successful call this releaser (and every copy of it) is stale: disposing it does nothing, and
        /// calling this method on it again throws. Queued requests granted by the downgrade are completed before
        /// this method returns; their continuations run asynchronously.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser, or its write acquisition was already released or downgraded. The
        /// lock's state is not changed.
        /// </exception>
        public ReadReleaser DowngradeToRead() =>
            _owner is null
                ? throw new InvalidOperationException("A default write releaser does not represent a write acquisition.")
                : _owner.DowngradeWrite(_token);
    }
}
