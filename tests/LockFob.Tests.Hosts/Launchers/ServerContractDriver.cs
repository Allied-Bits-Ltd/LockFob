// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Drives the server contract over HTTP for one catalog entry: each common scenario through
/// <c>POST /scenario/{name}</c>, each load scenario (recognised by its name suffix) through
/// <c>/begin</c>, concurrent <c>/burst</c> requests and <c>/finish</c> (<c>/check/aborted</c> for AbortedRequests),
/// then <c>GET /report</c> and <c>POST /shutdown</c>.
/// </summary>
/// <remarks>
/// Client-side problems of a load scenario (failed or timed-out burst requests) are sent in the body of its
/// <c>/finish</c> request, so they appear in that scenario's message. Anything else that goes wrong (a non-200 answer,
/// a scenario this driver does not know) is returned from <see cref="RunScenariosAsync"/> and fails the run.
/// </remarks>
internal sealed class ServerContractDriver(HttpClient http, HostEntry entry)
{
    public const int AbortedWaits = 50;

    private const int MaxReportedClientProblems = 5;

    private static readonly TimeSpan BurstTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StarvedPoolTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Runs every catalog scenario of the entry; returns the problems not recorded by the server, or null.</summary>
    public async Task<string?> RunScenariosAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        var common = new HashSet<string>(CommonScenarios.Names, StringComparer.Ordinal);
        foreach (string name in entry.Scenarios)
        {
            if (common.Contains(name))
                await PostAsync("scenario/" + Uri.EscapeDataString(name), null, problems, ct).ConfigureAwait(false);
            else if (name.EndsWith(".KeyedBurst", StringComparison.Ordinal) || name.EndsWith(".ReaderWriterBurst", StringComparison.Ordinal))
                await BurstAsync(name, BurstTimeout, problems, ct).ConfigureAwait(false);
            else if (name.EndsWith(".StarvedPool", StringComparison.Ordinal))
                await BurstAsync(name, StarvedPoolTimeout, problems, ct).ConfigureAwait(false);
            else if (name.EndsWith(".AbortedRequests", StringComparison.Ordinal))
                await AbortedAsync(name, problems, ct).ConfigureAwait(false);
            else
                problems.Add($"the server launcher has no driver for scenario {name}");
        }
        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    public async Task<HostReport> GetReportAsync(CancellationToken ct)
    {
        using HttpResponseMessage response = await http.GetAsync(Relative("report"), ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"GET /report returned {(int)response.StatusCode}: {body}"));
        HostReportArchive.Save(entry, body);
        return HostReportReader.Parse(body);
    }

    public async Task ShutdownAsync(CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await http.PostAsync(Relative("shutdown"), null, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // The server may close the connection while stopping; whether it exits is checked by the launcher.
        }
    }

    /// <summary>All <see cref="HostEntry.BurstRequests"/> requests of a load scenario at once, under a per-scenario watchdog.</summary>
    private async Task BurstAsync(string name, TimeSpan timeout, List<string> problems, CancellationToken ct)
    {
        string escaped = Uri.EscapeDataString(name);
        int count = entry.BurstRequests;
        if (!await PostAsync(string.Create(CultureInfo.InvariantCulture, $"begin/{escaped}?n={count}"), null, problems, ct).ConfigureAwait(false))
            return;

        var client = new List<string>();
        using (var scenarioCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            scenarioCts.CancelAfter(timeout);
            var requests = new Task<string?>[count];
            for (int i = 0; i < count; i++)
                requests[i] = SendBurstAsync(escaped, i, scenarioCts.Token, ct);
            foreach (string? p in await Task.WhenAll(requests).ConfigureAwait(false))
                if (p is not null)
                    client.Add(p);
            ct.ThrowIfCancellationRequested();
            if (scenarioCts.IsCancellationRequested)
                client.Insert(0, string.Create(CultureInfo.InvariantCulture, $"requests still running after {timeout.TotalSeconds:0} s were cancelled"));
        }

        await PostAsync("finish/" + escaped, Summary(client), problems, ct).ConfigureAwait(false);
    }

    private async Task<string?> SendBurstAsync(string escapedName, int i, CancellationToken scenario, CancellationToken run)
    {
        try
        {
            using HttpResponseMessage response = await http.PostAsync(
                Relative(string.Create(CultureInfo.InvariantCulture, $"burst/{escapedName}?i={i}")), null, scenario).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"request {i}: HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (!run.IsCancellationRequested)
        {
            return string.Create(CultureInfo.InvariantCulture, $"request {i}: cancelled by the scenario watchdog");
        }
        catch (HttpRequestException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"request {i}: {ex.Message}");
        }
    }

    /// <summary>
    /// Queues <see cref="AbortedWaits"/> requests behind the server's holder, aborts them once all are queued, waits
    /// until every handler has ended, releases the holder and lets the server check the lock.
    /// </summary>
    private async Task AbortedAsync(string name, List<string> problems, CancellationToken ct)
    {
        string escaped = Uri.EscapeDataString(name);
        if (!await PostAsync(string.Create(CultureInfo.InvariantCulture, $"begin/{escaped}?n={AbortedWaits}"), null, problems, ct).ConfigureAwait(false))
            return;

        var client = new List<string>();
        using (var abort = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var requests = new Task<string?>[AbortedWaits];
            for (int i = 0; i < AbortedWaits; i++)
                requests[i] = SendAbortedAsync(escaped, i, abort.Token, ct);

            (int queued, _) = await PollStatusAsync(escaped, s => s.Queued >= AbortedWaits, ct).ConfigureAwait(false);
            if (queued < AbortedWaits)
                client.Add(string.Create(CultureInfo.InvariantCulture, $"only {queued} of {AbortedWaits} waits were queued within {StatusTimeout.TotalSeconds:0} s"));

            abort.Cancel();
            foreach (string? p in await Task.WhenAll(requests).ConfigureAwait(false))
                if (p is not null)
                    client.Add(p);
        }

        (_, int ended) = await PollStatusAsync(escaped, s => s.Ended >= AbortedWaits, ct).ConfigureAwait(false);
        if (ended < AbortedWaits)
            client.Add(string.Create(CultureInfo.InvariantCulture, $"only {ended} of {AbortedWaits} aborted requests ended on the server within {StatusTimeout.TotalSeconds:0} s"));

        await PostAsync("release/" + escaped, null, problems, ct).ConfigureAwait(false);
        await PostAsync("check/aborted", Summary(client), problems, ct).ConfigureAwait(false);
    }

    private async Task<string?> SendAbortedAsync(string escapedName, int i, CancellationToken abort, CancellationToken run)
    {
        try
        {
            using HttpResponseMessage response = await http.PostAsync(
                Relative(string.Create(CultureInfo.InvariantCulture, $"burst/{escapedName}?i={i}")), null, abort).ConfigureAwait(false);
            return string.Create(CultureInfo.InvariantCulture, $"request {i} completed with HTTP {(int)response.StatusCode} instead of being aborted");
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested && !run.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"request {i}: {ex.Message}");
        }
    }

    private readonly record struct Status(int Queued, int Ended);

    /// <summary>Polls <c>/status</c> until <paramref name="done"/> or <see cref="StatusTimeout"/>; returns the last status.</summary>
    private async Task<Status> PollStatusAsync(string escapedName, Func<Status, bool> done, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            string body = await http.GetStringAsync(Relative("status/" + escapedName), ct).ConfigureAwait(false);
            Status status;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                status = new Status(doc.RootElement.GetProperty("queued").GetInt32(), doc.RootElement.GetProperty("ended").GetInt32());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new InvalidDataException($"GET /status/{escapedName} returned an unreadable answer: {body}", ex);
            }
            if (done(status) || sw.Elapsed > StatusTimeout)
                return status;
            await Task.Delay(StatusPollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>POSTs and records a non-200 answer as a problem; returns whether the answer was 200.</summary>
    private async Task<bool> PostAsync(string relative, string? body, List<string> problems, CancellationToken ct)
    {
        using var content = body is null ? null : new StringContent(body, Encoding.UTF8, "text/plain");
        using HttpResponseMessage response = await http.PostAsync(Relative(relative), content, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK)
            return true;
        string answer = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        problems.Add(string.Create(CultureInfo.InvariantCulture, $"POST /{relative} returned {(int)response.StatusCode}: {answer}"));
        return false;
    }

    private static string? Summary(List<string> client)
    {
        if (client.Count == 0)
            return null;
        string more = client.Count > MaxReportedClientProblems
            ? string.Create(CultureInfo.InvariantCulture, $" (+{client.Count - MaxReportedClientProblems} more)")
            : "";
        return string.Join("; ", client.Take(MaxReportedClientProblems)) + more;
    }

    private static Uri Relative(string path) => new(path, UriKind.Relative);
}
