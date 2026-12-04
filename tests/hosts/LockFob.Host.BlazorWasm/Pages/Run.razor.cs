// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using LockFob.HostScenarios;
using Microsoft.AspNetCore.Components;

namespace LockFob.Host.BlazorWasm.Pages;

/// <summary>
/// Runs the common scenarios once after the first render, on the renderer's (single) thread, shows the report in
/// the page and POSTs it to <c>/report</c> on the page's own origin (served by the orchestrator's BrowserLauncher).
/// The variant is taken from the <c>variant</c> query parameter (default <c>default</c>).
/// </summary>
public partial class Run
{
    private const string HostName = "BlazorWasm";

    private static readonly string[] s_variants = ["default"];

    [Inject]
    private HttpClient Http { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    private string Status { get; set; } = "running";

    private string ResultText { get; set; } = "";

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;

        string variant = QueryValue("variant") ?? "default";
        HostReport report;
        try
        {
            if (Array.IndexOf(s_variants, variant) < 0)
            {
                report = HarnessFailure(variant, $"unknown variant '{variant}' (expected {string.Join(", ", s_variants)})");
            }
            else
            {
                // Every await of a scenario must resume on the context the page started on (none, or the renderer's),
                // and on the same managed thread: the runtime is single-threaded, which is measured, not assumed.
                SynchronizationContext? entry = SynchronizationContext.Current;
                int entryThread = Environment.CurrentManagedThreadId;
                var env = new ScenarioEnvironment(
                    () =>
                    {
                        Check.True(ReferenceEquals(SynchronizationContext.Current, entry),
                            "SynchronizationContext.Current is the context captured on entry (" + Describe(entry) + "), not "
                            + Describe(SynchronizationContext.Current));
                        Check.Equal(entryThread, Environment.CurrentManagedThreadId, "managed thread id (the page's thread)");
                    },
                    isSingleThreaded: true,
                    canBlockThreads: false);
                report = await ScenarioRunner.RunAsync(HostName, variant, env, CommonScenarios.All);
            }
        }
#pragma warning disable CA1031 // Any exception of the harness becomes the report's harnessError.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            report = HarnessFailure(variant, ex.ToString());
        }

        try
        {
            string json = HostReportWriter.ToJson(report);
            Status = report.HarnessError is not null ? "harness error" : report.ExitCode == 0 ? "passed" : "failed";
            ResultText = json;
            StateHasChanged();
            await PostAsync(json);
        }
#pragma warning disable CA1031 // Whatever broke the reporting, the orchestrator must get a harness error, not a timeout.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Status = "harness error";
            try
            {
                string json = HostReportWriter.ToJson(HarnessFailure(variant, "reporting the results failed: " + ex));
                ResultText = json;
                await PostAsync(json);
            }
#pragma warning disable CA1031 // Nothing left to report to; the page shows why.
            catch (Exception inner)
#pragma warning restore CA1031
            {
                Status += "; no report could be posted: " + inner.Message;
            }
        }
        StateHasChanged();
    }

    /// <summary>POSTs the report to <c>/report</c>; a failed or timed-out request is shown in the page.</summary>
    private async Task PostAsync(string json)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http.PostAsync(new Uri("report", UriKind.Relative), content);
            Status += response.IsSuccessStatusCode
                ? "; report posted"
                : "; POST /report answered " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status += "; POST /report failed: " + ex.Message;
        }
    }

    private static string Describe(SynchronizationContext? context) =>
        context is null ? "null" : context.GetType().FullName + "#" + context.GetHashCode().ToString(CultureInfo.InvariantCulture);

    private string? QueryValue(string name)
    {
        string query = new Uri(Navigation.Uri).Query;
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            string key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            if (key == name)
                return eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private static HostReport HarnessFailure(string variant, string error) => new()
    {
        Host = HostName,
        Variant = variant,
        Framework = RuntimeFacts.Framework,
        Architecture = RuntimeFacts.Architecture,
        IsBrowser = RuntimeFacts.IsBrowser,
        IsMultithreaded = RuntimeFacts.IsMultithreaded,
        LibraryTarget = RuntimeFacts.LibraryTarget,
        DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
        ContextType = SynchronizationContext.Current?.GetType().FullName,
        HarnessError = error,
    };
}
