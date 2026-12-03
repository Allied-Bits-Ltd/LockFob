// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// Waits here are deliberately uncancellable unless an example passes a token.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

/// <summary>
/// Compiles and runs the C# examples of README.md and docs/semantics.md, and fails if a C# block in either document
/// is no longer present (ignoring whitespace) in this file. Edit an example here and in the document together.
/// </summary>
public class DocExamplesTests
{
    [Fact]
    public async Task Readme_AsyncLock()
    {
        var cancellationToken = CancellationToken.None;

        var mutex = new AsyncLock();

        using (await mutex.LockAsync(cancellationToken))
        {
            // critical section: one holder at a time, waiters are granted in arrival order
        }

        Assert.False(mutex.IsHeld);
    }

    [Fact]
    public async Task Readme_AsyncKeyedLock()
    {
        var cancellationToken = CancellationToken.None;

        var keyed = new AsyncKeyedLock<string>();

        using (await keyed.LockAsync("customer-42", cancellationToken))
        {
            // one holder per key; other keys proceed independently
        }

        Assert.Equal(0, keyed.Count);
    }

    [Fact]
    public async Task Readme_AsyncReaderWriterLock()
    {
        var cancellationToken = CancellationToken.None;

        var rw = new AsyncReaderWriterLock();

        using (await rw.ReadLockAsync(cancellationToken))
        {
            // any number of readers at once
        }

        using (var upgradeable = await rw.UpgradeableReadLockAsync(cancellationToken))
        {
            // read first, then upgrade atomically if a change is needed
            using (await upgradeable.UpgradeAsync(cancellationToken))
            {
                // exclusive access
            }
        }

        Assert.False(rw.IsReadHeld);
        Assert.False(rw.IsWriteHeld);
    }

    [Fact]
    public async Task Readme_ReentrantAsyncLock()
    {
        var cancellationToken = CancellationToken.None;

        var reentrant = new ReentrantAsyncLock();

        using (var outer = await reentrant.LockAsync(cancellationToken))
        {
            // reenter through the scope you hold, never by calling reentrant.LockAsync() again
            using (await outer.LockNestedAsync(cancellationToken))
            {
                // nested critical section
            }
        }

        Assert.False(reentrant.IsHeld);
    }

    [Fact]
    public async Task Semantics_TryLockAsyncWithTimeout()
    {
        var cancellationToken = CancellationToken.None;
        var mutex = new AsyncLock();

        await Run(mutex, cancellationToken);
        Assert.False(mutex.IsHeld);

        using var holder = await mutex.LockAsync(cancellationToken);
        await Run(mutex, cancellationToken);

        static async Task Run(AsyncLock mutex, CancellationToken cancellationToken)
        {
            using var attempt = await mutex.TryLockAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            if (!attempt.IsAcquired)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task Semantics_Downgrade()
    {
        var cancellationToken = CancellationToken.None;
        var rw = new AsyncReaderWriterLock();

        using (var writer = await rw.WriteLockAsync(cancellationToken))
        {
            // update the shared state

            using (writer.DowngradeToRead())
            {
                // keep reading; no other writer could have run in between
            }
        }

        Assert.False(rw.IsReadHeld);
        Assert.False(rw.IsWriteHeld);
    }

    [Fact]
    public async Task Semantics_BorrowedLease()
    {
        var cancellationToken = CancellationToken.None;
        var log = new List<string>();

        async Task ParentAsync(ReentrantAsyncLock.Scope parent, List<string> log, CancellationToken cancellationToken)
        {
            log.Add("parent: before");          // fine: the parent is the leaf

            using (var child = await parent.LockNestedAsync(cancellationToken))
            {
                log.Add("child");               // fine: the child holds the lease
                // log.Add("parent: during") here would be a bug the lock cannot prevent. Calling
                // parent.EnsureActive() first would throw InvalidOperationException instead of letting it through.
            }

            parent.EnsureActive();              // the lease is back with the parent
            log.Add("parent: after");
        }

        var lck = new ReentrantAsyncLock();
        using (var scope = await lck.LockAsync(cancellationToken))
        {
            await ParentAsync(scope, log, cancellationToken);
        }

        Assert.Equal(["parent: before", "child", "parent: after"], log);
        Assert.False(lck.IsHeld);
    }

    [Fact]
    public async Task BorrowedLease_ParentEnsureActiveThrowsWhileChildActive()
    {
        var lck = new ReentrantAsyncLock();
        using var parent = await lck.LockAsync(CancellationToken.None);
        using (var child = await parent.LockNestedAsync(CancellationToken.None))
        {
            Assert.False(parent.IsActive);
            Assert.Throws<InvalidOperationException>(parent.EnsureActive);
            Assert.True(child.IsActive);
        }

        parent.EnsureActive();
    }

    [Fact]
    public async Task Semantics_AbandonedAcquisitionExample_Compiles()
    {
        // The documented snippet itself (with a free lock the acquisition wins the race).
        async Task Example(AsyncLock mutex)
        {
            Task<AsyncLock.Releaser> pending = mutex.LockAsync().AsTask();
            if (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))) != pending)
            {
                return; // wrong: the request is still queued and may be granted later, with no one to release it
            }

            (await pending).Dispose();
        }

        var free = new AsyncLock();
        await Example(free);
        Assert.False(free.IsHeld);
    }

    [Fact]
    public void DocumentCodeBlocks_AreTestedHere()
    {
        string? root = FindRepoRoot();
        if (root is null)
        {
            Assert.Skip("Repository sources are not available from the test binary directory.");
            return;
        }

        string self = Normalize(File.ReadAllText(Path.Combine(root, "tests", "LockFob.Tests", "DocExamplesTests.cs")));
        var missing = new List<string>();
        foreach (string doc in new[] { "README.md", Path.Combine("docs", "semantics.md") })
        {
            foreach (string block in CSharpBlocks(File.ReadAllText(Path.Combine(root, doc))))
            {
                if (!self.Contains(Normalize(block), StringComparison.Ordinal))
                {
                    missing.Add(doc + ":\n" + block);
                }
            }
        }

        Assert.True(missing.Count == 0, "Document code blocks not found in DocExamplesTests.cs:\n" + string.Join("\n---\n", missing));
    }

    private static string Normalize(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static IEnumerable<string> CSharpBlocks(string markdown)
    {
        var current = new List<string>();
        bool inside = false;
        foreach (string line in markdown.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (!inside && (trimmed.StartsWith("```csharp", StringComparison.Ordinal) || trimmed.StartsWith("```cs", StringComparison.Ordinal) || trimmed.StartsWith("```c#", StringComparison.Ordinal)))
            {
                inside = true;
                current.Clear();
            }
            else if (inside && trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inside = false;
                yield return string.Join("\n", current);
            }
            else if (inside)
            {
                current.Add(trimmed);
            }
        }
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LockFob.slnx"))
                && File.Exists(Path.Combine(dir.FullName, "tests", "LockFob.Tests", "DocExamplesTests.cs")))
            {
                return dir.FullName;
            }
        }

        return null;
    }
}
