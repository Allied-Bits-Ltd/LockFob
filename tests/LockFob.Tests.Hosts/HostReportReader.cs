// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Text.Json;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts;

internal static class HostReportReader
{
    public static HostReport Parse(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Host report is not a JSON object.");
            int schema = root.GetProperty("schema").GetInt32();
            if (schema != 1)
                throw new InvalidDataException($"Unsupported host report schema {schema} (expected 1).");

            var report = new HostReport
            {
                Schema = schema,
                Host = root.GetProperty("host").GetString() ?? "",
                Variant = root.GetProperty("variant").GetString() ?? "",
                Framework = root.GetProperty("framework").GetString() ?? "",
                Architecture = root.GetProperty("architecture").GetString() ?? "",
                IsBrowser = root.GetProperty("isBrowser").GetBoolean(),
                IsMultithreaded = root.GetProperty("isMultithreaded").GetBoolean(),
                LibraryTarget = root.GetProperty("libraryTarget").GetString() ?? "",
                // Optional (added after schema 1 shipped): absent or null = unknown.
                DynamicCode = root.TryGetProperty("dynamicCode", out JsonElement dc) && dc.ValueKind != JsonValueKind.Null ? dc.GetBoolean() : null,
                ContextType = root.GetProperty("contextType").GetString(),
                HarnessError = root.GetProperty("harnessError").GetString(),
            };
            foreach (JsonElement s in root.GetProperty("scenarios").EnumerateArray())
            {
                string status = s.GetProperty("status").GetString() ?? "";
                report.Scenarios.Add(new ScenarioResult
                {
                    Name = s.GetProperty("name").GetString() ?? "",
                    Status = status switch
                    {
                        "passed" => ScenarioStatus.Passed,
                        "failed" => ScenarioStatus.Failed,
                        "skipped" => ScenarioStatus.Skipped,
                        _ => throw new InvalidDataException($"Unknown scenario status '{status}'."),
                    },
                    DurationMs = s.GetProperty("durationMs").GetDouble(),
                    Message = s.GetProperty("message").GetString(),
                });
            }
            return report;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Host report is malformed or incomplete JSON: " + ex.Message, ex);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Host report does not match schema 1: " + ex.Message, ex);
        }
    }
}
