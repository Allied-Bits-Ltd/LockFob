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
    }
}
