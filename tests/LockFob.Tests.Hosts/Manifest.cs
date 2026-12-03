// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Text.Json;

namespace LockFob.Tests.Hosts;

/// <summary>One row of the manifest written by build/test-hosts.ps1.</summary>
/// <param name="Status"><c>built</c>, <c>failed</c> or <c>skipped</c>.</param>
/// <param name="Path">Built executable or dll, relative to the repo root (or absolute).</param>
/// <param name="Stamp">The <see cref="SourceStamp"/> of the sources the row was produced from (null in older manifests).</param>
internal sealed record ManifestHost(string Host, string Variant, string Status, string? Path, string? Reason, string? Stamp = null);

/// <param name="StampInputs">The files and directories hashed into each row's <see cref="ManifestHost.Stamp"/> (null in older manifests).</param>
internal sealed record ManifestFile(int Schema, string Environment, IReadOnlyList<ManifestHost> Hosts, IReadOnlyList<string>? StampInputs = null)
{
    /// <summary>The current <see cref="SourceStamp"/> of the manifest's stamp inputs; a marker that matches no row when it lists none.</summary>
    public string CurrentStamp(string repoRoot) =>
        StampInputs is null ? "(the manifest lists no stamp inputs)" : SourceStamp.Compute(repoRoot, StampInputs);

    public ManifestHost? Find(string host, string variant)
    {
        foreach (ManifestHost h in Hosts)
            if (h.Host == host && h.Variant == variant)
                return h;
        return null;
    }
}

internal static class Manifest
{
    public const string RelativePath = "artifacts/hosts/manifest.json";

    /// <summary>LOCKFOB_REPO_ROOT, else the nearest ancestor of the test assembly containing LockFob.slnx; null if none.</summary>
    public static string? FindRepoRoot()
    {
        string? overridden = Environment.GetEnvironmentVariable("LOCKFOB_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(overridden))
            return Path.GetFullPath(overridden);
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "LockFob.slnx")))
                return dir.FullName;
        return null;
    }

    /// <summary>The manifest, or null when it does not exist. A malformed manifest throws.</summary>
    public static ManifestFile? TryLoad(string repoRoot)
    {
        string path = Path.Combine(repoRoot, RelativePath);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
    }

    public static ManifestFile Parse(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            int schema = root.GetProperty("schema").GetInt32();
            if (schema != 1)
                throw new InvalidDataException($"Unsupported host manifest schema {schema} (expected 1).");
            var hosts = new List<ManifestHost>();
            foreach (JsonElement h in root.GetProperty("hosts").EnumerateArray())
            {
                hosts.Add(new ManifestHost(
                    h.GetProperty("host").GetString() ?? "",
                    h.GetProperty("variant").GetString() ?? "",
                    h.GetProperty("status").GetString() ?? "",
                    Optional(h, "path"),
                    Optional(h, "reason"),
                    Optional(h, "stamp")));
            }
            List<string>? stampInputs = null;
            if (root.TryGetProperty("stampInputs", out JsonElement inputs) && inputs.ValueKind == JsonValueKind.Array)
            {
                stampInputs = [];
                foreach (JsonElement i in inputs.EnumerateArray())
                    stampInputs.Add(i.GetString() ?? "");
            }
            return new ManifestFile(schema, root.GetProperty("environment").GetString() ?? "", hosts, stampInputs);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Host manifest is malformed JSON: " + ex.Message, ex);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Host manifest does not match schema 1: " + ex.Message, ex);
        }
    }

    private static string? Optional(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind != JsonValueKind.Null ? v.GetString() : null;
}
