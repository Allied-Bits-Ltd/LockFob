// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// Waits here are deliberately uncancellable unless an example passes a token.
#pragma warning disable xUnit1051

using Microsoft.Extensions.Time.Testing;

namespace LockFob.Tests;

/// <summary>
/// Compiles and runs the C# examples of README.md, docs/semantics.md and docs/articles/*.md, and the &lt;code&gt;
/// examples of the XML documentation in src/LockFob, and fails if one of those blocks is no longer present (ignoring
/// whitespace) in this file. Edit an example here and in the document together.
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
#pragma warning disable CA2027 // Compiles the documented anti-pattern (docs/semantics.md, "Abandoning an acquisition").
        async Task Example(AsyncLock mutex)
        {
            Task<AsyncLock.Releaser> pending = mutex.LockAsync().AsTask();
            if (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))) != pending)
            {
                return; // wrong: the request is still queued and may be granted later, with no one to release it
            }

            (await pending).Dispose();
        }
#pragma warning restore CA2027

        var free = new AsyncLock();
        await Example(free);
        Assert.False(free.IsHeld);
    }

    [Fact]
    public async Task GettingStarted_Counter()
    {
        var counter = new Counter();

        Assert.Equal(1, await counter.IncrementAsync(CancellationToken.None));
        Assert.Equal(2, await counter.IncrementAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AsyncLock_TryLock()
    {
        var mutex = new AsyncLock();

        if (mutex.TryLock(out AsyncLock.Releaser releaser))
        {
            using (releaser)
            {
                // acquired without waiting
            }
        }

        Assert.True(releaser.IsAcquired);
        Assert.False(mutex.IsHeld);

        using var holder = await mutex.LockAsync();
        Assert.False(mutex.TryLock(out _));
    }

    [Fact]
    public async Task AsyncLock_LockAsyncWithTimeout()
    {
        var cancellationToken = CancellationToken.None;
        var mutex = new AsyncLock();

        try
        {
            using (await mutex.LockAsync(TimeSpan.FromSeconds(5), cancellationToken))
            {
                // acquired within five seconds
            }
        }
        catch (TimeoutException)
        {
            // not acquired; nothing is left queued
        }

        Assert.False(mutex.IsHeld);
    }

    [Fact]
    public async Task AsyncKeyedLock_Comparer()
    {
        var cancellationToken = CancellationToken.None;

        var files = new AsyncKeyedLock<string>(StringComparer.OrdinalIgnoreCase);

        using (await files.LockAsync("report.txt", cancellationToken))
        {
            // a caller that locks "REPORT.TXT" waits for this holder
        }

        Assert.Equal(0, files.Count);

        using (await files.LockAsync("report.txt", cancellationToken))
        {
            Assert.True(files.IsHeld("REPORT.TXT"));
        }
    }

    [Fact]
    public async Task AsyncReaderWriterLock_TryUpgradeAsync()
    {
        var cancellationToken = CancellationToken.None;
        var rw = new AsyncReaderWriterLock();

        // Upgrade granted at once: no other reader.
        await Run(rw, cancellationToken);
        Assert.False(rw.IsUpgradeableReadHeld);
        Assert.False(rw.IsWriteHeld);

        // Upgrade times out: another reader stays.
        var time = new FakeTimeProvider();
        var blocked = new AsyncReaderWriterLock(time);
        using (await blocked.ReadLockAsync(cancellationToken))
        {
            Task pending = Run(blocked, cancellationToken);
            Assert.False(pending.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            await pending;
        }

        Assert.False(blocked.IsReadHeld);
        Assert.False(blocked.IsUpgradeableReadHeld);

        static async Task Run(AsyncReaderWriterLock rw, CancellationToken cancellationToken)
        {
            using (var upgradeable = await rw.UpgradeableReadLockAsync(cancellationToken))
            {
                using var writer = await upgradeable.TryUpgradeAsync(TimeSpan.FromSeconds(1), cancellationToken);
                if (!writer.IsAcquired)
                {
                    // still in upgradeable read mode: the other readers did not leave in time
                    return;
                }

                // exclusive access
            }
        }
    }

    [Fact]
    public async Task ReentrantAsyncLock_ScopeParameter()
    {
        var cancellationToken = CancellationToken.None;
        var log = new List<string>();

        async Task AppendAsync(ReentrantAsyncLock.Scope scope, List<string> log, string entry, CancellationToken cancellationToken)
        {
            using (await scope.LockNestedAsync(cancellationToken))
            {
                log.Add(entry);
            }
        }

        var lck = new ReentrantAsyncLock();
        using (var scope = await lck.LockAsync(cancellationToken))
        {
            await AppendAsync(scope, log, "first", cancellationToken);
            await AppendAsync(scope, log, "second", cancellationToken);
        }

        Assert.Equal(["first", "second"], log);
        Assert.False(lck.IsHeld);
    }

    [Fact]
    public async Task Cancellation_TokenSource()
    {
        var mutex = new AsyncLock();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using (await mutex.LockAsync(cts.Token))
            {
                // acquired
            }
        }
        catch (OperationCanceledException)
        {
            // not acquired; nothing is left queued
        }

        Assert.False(mutex.IsHeld);
    }

    [Fact]
    public async Task TimeProvider_FakeTimeout()
    {
        var time = new FakeTimeProvider();
        var mutex = new AsyncLock(time);

        using var holder = await mutex.LockAsync();
        ValueTask<AsyncLock.Releaser> waiting = mutex.LockAsync(TimeSpan.FromSeconds(30));

        time.Advance(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<TimeoutException>(async () => await waiting);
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
        var docs = new List<string> { "README.md", Path.Combine("docs", "semantics.md") };
        docs.AddRange(Directory.GetFiles(Path.Combine(root, "docs", "articles"), "*.md")
            .Select(path => path.Substring(root.Length + 1))
            .OrderBy(path => path, StringComparer.Ordinal));
        var blockCount = 0;
        foreach (string doc in docs)
        {
            foreach (string block in CSharpBlocks(File.ReadAllText(Path.Combine(root, doc))))
            {
                blockCount++;
                if (!self.Contains(Normalize(block), StringComparison.Ordinal))
                {
                    missing.Add(doc + ":\n" + block);
                }
            }
        }

        // The <code> examples of the XML documentation in the library sources.
        foreach (string source in Directory.GetFiles(Path.Combine(root, "src", "LockFob"), "*.cs").OrderBy(path => path, StringComparer.Ordinal))
        {
            foreach (string block in XmlDocCodeBlocks(File.ReadAllText(source)))
            {
                blockCount++;
                if (!self.Contains(Normalize(block), StringComparison.Ordinal))
                {
                    string relative = source.Substring(root.Length + 1);
                    missing.Add(relative + ":\n" + block);
                }
            }
        }

        Assert.True(blockCount > 0, "No code blocks were found; the document scan is broken.");
        Assert.True(missing.Count == 0, "Document code blocks not found in DocExamplesTests.cs:\n" + string.Join("\n---\n", missing));
    }

    private static IEnumerable<string> XmlDocCodeBlocks(string source)
    {
        var current = new List<string>();
        bool inside = false;
        foreach (string line in source.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("///", StringComparison.Ordinal))
            {
                inside = false;
                continue;
            }

            string text = trimmed.Substring(3);
            if (!inside && text.TrimStart().StartsWith("<code", StringComparison.Ordinal))
            {
                inside = true;
                current.Clear();
            }
            else if (inside && text.TrimStart().StartsWith("</code>", StringComparison.Ordinal))
            {
                inside = false;
                yield return System.Net.WebUtility.HtmlDecode(string.Join("\n", current));
            }
            else if (inside)
            {
                current.Add(text);
            }
        }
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

/// <summary>The example class of docs/articles/getting-started.md.</summary>
public sealed class Counter
{
    private readonly AsyncLock _mutex = new();
    private int _value;

    public async Task<int> IncrementAsync(CancellationToken cancellationToken)
    {
        using (await _mutex.LockAsync(cancellationToken))
        {
            await Task.Yield(); // awaiting while the lock is held is allowed
            return ++_value;
        }
    }
}
