// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;

namespace LockFob.Tests.Hosts;

/// <summary>
/// Fingerprint of the sources the host builds depend on, so that host binaries built from older sources are detected.
/// build/test-hosts.ps1 (Get-SourceStamp) computes the same value before it builds, writes it to each manifest row
/// (<c>stamp</c>) and lists its inputs (<c>stampInputs</c>: repository-relative files and directories); the orchestrator
/// recomputes it from those inputs. Algorithm (both sides must match): every existing input file, and every file under
/// an input directory except files whose names start with '.' (such as .DS_Store) and directories named <c>bin</c> or
/// <c>obj</c> (any case) or starting with '.'; paths relative to the repository root with '/' separators, sorted
/// ordinally; for each, the line
/// <c>path:SHA256(content)</c> (uppercase hex) and '\n'; the stamp is the uppercase-hex SHA-256 of the UTF-8 text.
/// </summary>
internal static class SourceStamp
{
    public static string Compute(string repoRoot, IEnumerable<string> inputs)
    {
        var paths = new List<string>();
        foreach (string input in inputs)
        {
            string rel = input.Replace('\\', '/').TrimEnd('/');
            string full = Path.Combine(repoRoot, rel);
            if (File.Exists(full))
                paths.Add(rel);
            else if (Directory.Exists(full))
                Collect(repoRoot, rel, paths);
        }
        paths.Sort(StringComparer.Ordinal);

        var text = new StringBuilder();
        foreach (string p in paths)
        {
            byte[] hash = SHA256.HashData(File.ReadAllBytes(Path.Combine(repoRoot, p)));
            text.Append(p).Append(':').Append(Convert.ToHexString(hash)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Collect(string repoRoot, string rel, List<string> paths)
    {
        string full = Path.Combine(repoRoot, rel);
        foreach (string f in Directory.GetFiles(full))
        {
            string name = Path.GetFileName(f);
            if (!name.StartsWith('.'))
                paths.Add(rel + "/" + name);
        }
        foreach (string d in Directory.GetDirectories(full))
        {
            string name = Path.GetFileName(d);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith('.'))
            {
                continue;
            }
            Collect(repoRoot, rel + "/" + name, paths);
        }
    }
}
