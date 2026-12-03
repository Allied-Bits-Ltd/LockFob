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
