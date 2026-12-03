// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LockFob.Tests.Hosts.Self;

/// <summary>Consistency of the catalog with build/test-hosts.ps1, and the source stamp that detects stale host builds.</summary>
public partial class CatalogTests
{
    [GeneratedRegex(@"\$(?<list>portable|windowsOnly|macOnly)\s*=\s*@\((?<items>[^)]*)\)")]
    private static partial Regex HostListRegex();

    [GeneratedRegex(@"'(?<host>[A-Za-z]+)/(?<variant>[A-Za-z0-9.-]+)'")]
    private static partial Regex HostIdRegex();

    [Fact]
    public void BuildScriptHostTables_MatchTheCatalog()
    {
        string root = Manifest.FindRepoRoot() ?? throw new InvalidOperationException("Repository root (LockFob.slnx) not found.");
        string script = File.ReadAllText(Path.Combine(root, "build", "test-hosts.ps1"));

        // $portable / $windowsOnly / $macOnly list every host variant the script builds, by the OSes it is expected on.
        var scriptIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match list in HostListRegex().Matches(script))
            foreach (Match id in HostIdRegex().Matches(list.Groups["items"].Value))
                Assert.True(scriptIds.TryAdd(id.Groups["host"].Value + "/" + id.Groups["variant"].Value, list.Groups["list"].Value), id.Value);
        Assert.Equal(3, HostListRegex().Count(script));

        var catalogIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (HostEntry e in HostCatalog.All)
        {
            string list = e.Platforms switch
            {
                null => "portable",
                [var p] when p == OSPlatform.Windows => "windowsOnly",
                [var p] when p == OSPlatform.OSX => "macOnly",
                _ => "unsupported platform set " + e.PlatformNames,
            };
            catalogIds.Add(e.Id, list);
        }

        Assert.Equal(catalogIds.OrderBy(p => p.Key, StringComparer.Ordinal), scriptIds.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void SourceStamp_TracksSourcesAndIgnoresBuildOutput()
    {
        string root = Path.Combine(Path.GetTempPath(), "lockfob-stamp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(root, "src/LockFob/A.cs", "class A {}");
            Write(root, "src/LockFob/Sub/B.cs", "class B {}");
            Write(root, "global.json", "{}");
            string[] inputs = ["src/LockFob", "global.json", "does/not/exist"];
            string stamp = SourceStamp.Compute(root, inputs);
            Assert.Matches("^[0-9A-F]{64}$", stamp);

            // Build output, hidden directories and dot files (such as an untracked .DS_Store) are not sources.
            Write(root, "src/LockFob/bin/Release/A.dll", "x");
            Write(root, "src/LockFob/Sub/obj/B.o", "x");
            Write(root, "src/LockFob/.vs/state", "x");
            Write(root, "src/LockFob/.DS_Store", "x");
            Write(root, "src/LockFob/Sub/.DS_Store", "x");
            Assert.Equal(stamp, SourceStamp.Compute(root, inputs));

            Write(root, "src/LockFob/Sub/B.cs", "class B { }");
            string edited = SourceStamp.Compute(root, inputs);
            Assert.NotEqual(stamp, edited);

            Write(root, "src/LockFob/C.cs", "");
            string added = SourceStamp.Compute(root, inputs);
            Assert.NotEqual(edited, added);

            Write(root, "global.json", "{ }");
            Assert.NotEqual(added, SourceStamp.Compute(root, inputs));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Write(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
