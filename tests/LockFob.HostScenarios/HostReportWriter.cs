// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace LockFob.HostScenarios;

/// <summary>Hand-written JSON writer (no package dependency, keeps netstandard2.0/AOT/WASM hosts lean).</summary>
public static class HostReportWriter
{
    public static string ToJson(HostReport report)
    {
        if (report is null)
            throw new ArgumentNullException(nameof(report));
        var sb = new StringBuilder();
        sb.Append("{ \"schema\": ").Append(report.Schema.ToString(CultureInfo.InvariantCulture));
        Prop(sb, "host", report.Host);
        Prop(sb, "variant", report.Variant);
        Prop(sb, "framework", report.Framework);
        Prop(sb, "architecture", report.Architecture);
        sb.Append(", \"isBrowser\": ").Append(report.IsBrowser ? "true" : "false");
        sb.Append(", \"isMultithreaded\": ").Append(report.IsMultithreaded ? "true" : "false");
        Prop(sb, "libraryTarget", report.LibraryTarget);
        sb.Append(", \"dynamicCode\": ").Append(report.DynamicCode switch { true => "true", false => "false", _ => "null" });
        Prop(sb, "contextType", report.ContextType);
        Prop(sb, "harnessError", report.HarnessError);
        sb.Append(", \"scenarios\": [");
        bool first = true;
        foreach (ScenarioResult s in report.Scenarios)
        {
            if (!first)
                sb.Append(',');
            first = false;
            sb.Append("\n  { \"name\": ");
            Str(sb, s.Name);
            sb.Append(", \"status\": \"").Append(s.Status.ToString().ToLowerInvariant()).Append('"');
            sb.Append(", \"durationMs\": ").Append(s.DurationMs.ToString("R", CultureInfo.InvariantCulture));
            Prop(sb, "message", s.Message);
            sb.Append(" }");
        }
        sb.Append("\n] }\n");
        return sb.ToString();
    }

    /// <summary>Writes to a temp file then moves it, so a crash never leaves a half report.</summary>
    public static void WriteToFile(HostReport report, string path)
    {
        if (path is null)
            throw new ArgumentNullException(nameof(path));
        string json = ToJson(report);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
#if NET
        File.Move(tmp, path, overwrite: true);
#else
        if (File.Exists(path))
            File.Delete(path);
        File.Move(tmp, path);
#endif
    }

    private static void Prop(StringBuilder sb, string name, string? value)
    {
        sb.Append(", \"").Append(name).Append("\": ");
        Str(sb, value);
    }

    private static void Str(StringBuilder sb, string? value)
    {
        if (value is null)
        {
            sb.Append("null");
            return;
        }
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c).Append(value[++i]);
                }
                else
                {
                    // A lone surrogate is not valid UTF-8 output; escape it so the file stays well-formed.
                    sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                }
                continue;
            }

            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
