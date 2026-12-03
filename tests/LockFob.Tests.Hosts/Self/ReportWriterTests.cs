// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Self;

public class ReportWriterTests
{
    [Fact]
    public void RoundTrip_PreservesAllFields()
    {
        var report = new HostReport
        {
            Host = "Wpf",
            Variant = "net481",
            Framework = ".NET Framework 4.8.9310.0",
            Architecture = "X64",
            IsBrowser = true,
            IsMultithreaded = false,
            LibraryTarget = ".NETStandard,Version=v2.0",
            DynamicCode = false,
            ContextType = "System.Windows.Threading.DispatcherSynchronizationContext",
            HarnessError = "oops \"x\"",
            Scenarios =
            {
                new ScenarioResult { Name = "A.B", Status = ScenarioStatus.Passed, DurationMs = 12.5, Message = null },
                new ScenarioResult { Name = "C", Status = ScenarioStatus.Failed, DurationMs = 0.25, Message = "q\"uote \\ back\nline\r\ttab \u0001 é 中 \U0001F600" },
                new ScenarioResult { Name = "D", Status = ScenarioStatus.Skipped, DurationMs = 0, Message = "needs threads" },
            },
        };

        HostReport back = HostReportReader.Parse(HostReportWriter.ToJson(report));

        Assert.Equal(report.Schema, back.Schema);
        Assert.Equal(report.Host, back.Host);
        Assert.Equal(report.Variant, back.Variant);
        Assert.Equal(report.Framework, back.Framework);
        Assert.Equal(report.Architecture, back.Architecture);
        Assert.Equal(report.IsBrowser, back.IsBrowser);
        Assert.Equal(report.IsMultithreaded, back.IsMultithreaded);
        Assert.Equal(report.LibraryTarget, back.LibraryTarget);
        Assert.Equal(report.DynamicCode, back.DynamicCode);
        Assert.Equal(report.ContextType, back.ContextType);
        Assert.Equal(report.HarnessError, back.HarnessError);
        Assert.Equal(report.Scenarios.Count, back.Scenarios.Count);
        for (int i = 0; i < report.Scenarios.Count; i++)
        {
            Assert.Equal(report.Scenarios[i].Name, back.Scenarios[i].Name);
            Assert.Equal(report.Scenarios[i].Status, back.Scenarios[i].Status);
            Assert.Equal(report.Scenarios[i].DurationMs, back.Scenarios[i].DurationMs);
            Assert.Equal(report.Scenarios[i].Message, back.Scenarios[i].Message);
        }
    }

    [Fact]
    public void DynamicCode_IsOptional()
    {
        Assert.True(HostReportReader.Parse(HostReportWriter.ToJson(new HostReport { DynamicCode = true })).DynamicCode);
        Assert.Null(HostReportReader.Parse(HostReportWriter.ToJson(new HostReport())).DynamicCode);

        // A schema 1 report written before dynamicCode existed is still read; the value is unknown.
        HostReport old = HostReportReader.Parse("""
            { "schema": 1, "host": "Console", "variant": "default", "framework": ".NET 10.0.0", "architecture": "X64",
              "isBrowser": false, "isMultithreaded": true, "libraryTarget": ".NETCoreApp,Version=v10.0",
              "contextType": null, "harnessError": null, "scenarios": [] }
            """);
        Assert.Null(old.DynamicCode);
    }

    [Fact]
    public void LoneSurrogate_IsEscaped()
    {
        // Lone high, lone low, reversed pair; a valid pair (U+1F600) stays raw.
        string json = HostReportWriter.ToJson(new HostReport
        {
            Host = "X",
            Scenarios = { new ScenarioResult { Name = "A", Message = "a\uD800b\uDC00c\uDC00\uD800d\U0001F600" } },
        });

        Assert.Contains("a\\ud800b\\udc00c\\udc00\\ud800d\U0001F600", json, StringComparison.Ordinal);
        string withoutPair = json.Replace("\U0001F600", "", StringComparison.Ordinal);
        Assert.DoesNotContain(withoutPair, char.IsSurrogate);
    }

    [Fact]
    public void WriteToFile_CreatesDirectoryAndReadsBack()
    {
        string root = Path.Combine(Path.GetTempPath(), "lockfob-report-" + Guid.NewGuid().ToString("N"));
        string dir = Path.Combine(root, "sub", "dir");
        string path = Path.Combine(dir, "report.json");
        try
        {
            HostReportWriter.WriteToFile(new HostReport { Host = "Console", Variant = "default" }, path);

            HostReport back = HostReportReader.Parse(File.ReadAllText(path));
            Assert.Equal("Console", back.Host);
            Assert.Equal("default", back.Variant);
            Assert.Equal(["report.json"], Directory.GetFiles(dir).Select(Path.GetFileName));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NullContextType_RoundTrips()
    {
        HostReport back = HostReportReader.Parse(HostReportWriter.ToJson(new HostReport { Host = "Console" }));
        Assert.Null(back.ContextType);
        Assert.Null(back.HarnessError);
    }

    [Fact]
    public void PartialJson_IsRejected()
    {
        string json = HostReportWriter.ToJson(new HostReport
        {
            Host = "Console",
            Scenarios = { new ScenarioResult { Name = "A", Status = ScenarioStatus.Passed, Message = "hello" } },
        });
        string truncated = json.Substring(0, json.IndexOf("hello", StringComparison.Ordinal) + 2);
        Assert.Throws<InvalidDataException>(() => HostReportReader.Parse(truncated));
    }

    [Fact]
    public void WrongSchema_IsRejected()
    {
        string json = HostReportWriter.ToJson(new HostReport { Host = "X" }).Replace("\"schema\": 1", "\"schema\": 2");
        Assert.Throws<InvalidDataException>(() => HostReportReader.Parse(json));
    }
}
