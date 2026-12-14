using DiscordStreamNotifyBot;
using Prometheus;
using System.Text;
using System.Text.RegularExpressions;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class DiscordRateLimitMetricsTests
{
    private static async Task<string> ScrapeAsync(CollectorRegistry registry)
    {
        using var stream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static (NotifierMetrics Metrics, CollectorRegistry Registry) CreateMetrics()
    {
        var registry = Metrics.NewCustomRegistry();
        return (new NotifierMetrics(Metrics.WithCustomRegistry(registry)), registry);
    }

    private static void AssertSeriesIs(string exposition, string metricName, string labelsFragment, double expected)
    {
        var pattern = new Regex(
            Regex.Escape(metricName) + @"\{[^}]*" + Regex.Escape(labelsFragment) + @"[^}]*\}\s+" + expected.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + @"\s*$",
            RegexOptions.Multiline);
        Assert.True(pattern.IsMatch(exposition),
            $"找不到 {metricName} {{{labelsFragment}}} = {expected}\n---\n{exposition}");
    }

    [Fact]
    public async Task Constructor_PreinitializesAllFiniteLabelCombinationsToZero()
    {
        var (metrics, registry) = CreateMetrics();

        string exposition = await ScrapeAsync(registry);

        AssertSeriesIs(exposition, "discord_stream_notify_discord_http_429_responses_total", "scope=\"global\",category=\"crosspost\"", 0);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_http_429_responses_total", "scope=\"route\",category=\"message\"", 0);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_bucket_exhausted_responses_total", "category=\"scheduled_event\"", 0);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_rate_limit_retry_after_seconds_count", "scope=\"global\"", 0);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_rate_limit_retry_after_seconds_count", "scope=\"route\"", 0);
        _ = metrics;
    }

    [Fact]
    public async Task Record_429WithoutRetryAfter_Increments429OnlyNotRetryAfterHistogram()
    {
        var (metrics, registry) = CreateMetrics();

        metrics.RecordDiscordRateLimitObservation(
            new DiscordRateLimitObservation(DiscordRateLimitKind.Http429, "global", "crosspost", null));

        string exposition = await ScrapeAsync(registry);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_http_429_responses_total", "scope=\"global\",category=\"crosspost\"", 1);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_rate_limit_retry_after_seconds_count", "scope=\"global\"", 0);
    }

    [Fact]
    public async Task Record_429WithRetryAfter_IncrementsBoth()
    {
        var (metrics, registry) = CreateMetrics();

        metrics.RecordDiscordRateLimitObservation(
            new DiscordRateLimitObservation(DiscordRateLimitKind.Http429, "route", "message", 7));

        string exposition = await ScrapeAsync(registry);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_http_429_responses_total", "scope=\"route\",category=\"message\"", 1);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_rate_limit_retry_after_seconds_count", "scope=\"route\"", 1);
    }

    [Fact]
    public async Task Record_BucketExhausted_IncrementsOnlyBucketCounter()
    {
        var (metrics, registry) = CreateMetrics();

        metrics.RecordDiscordRateLimitObservation(
            new DiscordRateLimitObservation(DiscordRateLimitKind.BucketExhausted, "route", "other", null));

        string exposition = await ScrapeAsync(registry);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_bucket_exhausted_responses_total", "category=\"other\"", 1);
        AssertSeriesIs(exposition, "discord_stream_notify_discord_http_429_responses_total", "scope=\"route\",category=\"other\"", 0);
    }
}
