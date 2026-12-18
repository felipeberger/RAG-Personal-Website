using ApiTests.Helpers;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ApiTests;

/// <summary>The daily ceiling on questions (api/DailyQuota.cs), on a clock the test controls.</summary>
public class DailyQuotaTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static int Take(DailyQuota quota, int times) =>
        Enumerable.Range(0, times).Count(_ => quota.TryTake().Allowed);

    [Fact]
    public void AllowsExactlyTheLimit_ThenRefuses()
    {
        var quota = new DailyQuota(3, new ManualTime(Morning));

        Assert.Equal(3, Take(quota, 3));
        Assert.False(quota.TryTake().Allowed);
        Assert.False(quota.TryTake().Allowed);
    }

    [Fact]
    public void StaysRefusedUntilUtcMidnight_ThenStartsAgain()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 18, 23, 59, 58, TimeSpan.Zero));
        var quota = new DailyQuota(1, time);
        Assert.True(quota.TryTake().Allowed);
        Assert.False(quota.TryTake().Allowed);

        time.Advance(TimeSpan.FromSeconds(1)); // 23:59:59 is still the same day
        Assert.False(quota.TryTake().Allowed);

        time.Advance(TimeSpan.FromSeconds(1)); // 00:00:00 the next day
        Assert.True(quota.TryTake().Allowed);
        Assert.False(quota.TryTake().Allowed);
    }

    [Fact]
    public void ADayIsTheUtcDay_NotTheLocalOne()
    {
        // 13:59 UTC on the 18th is 00:59 on the 19th in Sydney; the allowance must not reset then.
        var time = new ManualTime(new DateTimeOffset(2026, 12, 18, 13, 59, 0, TimeSpan.Zero));
        var quota = new DailyQuota(1, time);
        Assert.True(quota.TryTake().Allowed);

        time.Advance(TimeSpan.FromMinutes(2));

        Assert.False(quota.TryTake().Allowed);
    }

    [Fact]
    public void ARefusalSaysHowLongUntilTheNextUtcMidnight()
    {
        var quota = new DailyQuota(1, new ManualTime(Morning)); // 10:00 -> 14 hours to go
        quota.TryTake();

        var refused = quota.TryTake();

        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromHours(14), refused.RetryAfter);
    }

    [Fact]
    public void TheFirstRefusalOfTheDayIsFlaggedOnce_AndAgainTheNextDay()
    {
        var time = new ManualTime(Morning);
        var quota = new DailyQuota(1, time);
        quota.TryTake();

        var first = quota.TryTake();
        var second = quota.TryTake();
        time.Advance(TimeSpan.FromDays(1));
        quota.TryTake();
        var nextDay = quota.TryTake();

        Assert.True(first.FirstDenialToday);
        Assert.False(second.FirstDenialToday);
        Assert.True(nextDay.FirstDenialToday);
    }

    [Fact]
    public void AnAllowedQuestionIsNeverFlaggedAsADenial()
    {
        var quota = new DailyQuota(2, new ManualTime(Morning));

        Assert.All(Enumerable.Range(0, 2).Select(_ => quota.TryTake()), d => Assert.False(d.FirstDenialToday));
    }

    [Fact]
    public void ZeroMeansNoCap()
    {
        var quota = new DailyQuota(0, new ManualTime(Morning));

        Assert.Equal(10_000, Take(quota, 10_000));
    }

    [Fact]
    public void ANegativeLimit_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new DailyQuota(-1, new ManualTime(Morning)));

    [Fact]
    public void ManyThreadsAtOnce_NeverGetMoreThanTheLimit()
    {
        // The race is a few instructions wide, so use real threads released together and repeat it on fresh quotas
        // (without the lock this overshoots within a handful of rounds).
        const int Limit = 20, Threads = 32, AttemptsPerThread = 200, Rounds = 100;

        for (var round = 0; round < Rounds; round++)
        {
            var quota = new DailyQuota(Limit, new ManualTime(Morning));
            var allowed = 0;
            using var go = new ManualResetEventSlim();
            var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
            {
                go.Wait();
                for (var i = 0; i < AttemptsPerThread; i++)
                    if (quota.TryTake().Allowed) Interlocked.Increment(ref allowed);
            })).ToList();
            threads.ForEach(t => t.Start());

            go.Set();
            threads.ForEach(t => t.Join());

            Assert.True(allowed == Limit, $"round {round}: {allowed} questions were allowed with a limit of {Limit}");
        }
    }

    [Fact]
    public void AClockThatStepsBackIntoAnEarlierDay_DoesNotKeepTheOldCount()
    {
        // If the clock is corrected backwards the count starts over rather than staying stuck.
        var time = new ManualTime(Morning);
        var quota = new DailyQuota(1, time);
        quota.TryTake();
        Assert.False(quota.TryTake().Allowed);

        time.Advance(TimeSpan.FromDays(-1));

        Assert.True(quota.TryTake().Allowed);
    }

    // ---------- The setting ----------

    [Fact]
    public void TheDefaultAndTheShippedSettingAreFiveHundred()
    {
        var appsettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var shipped = new ConfigurationBuilder().AddJsonFile(appsettings, optional: false).Build();

        Assert.Equal(500, new AiSettings().DailyQuestionLimit);
        Assert.Equal(500, shipped.GetSection("AzureOpenAI").Get<AiSettings>()!.DailyQuestionLimit);
    }

    [Fact]
    public void TheLimitCanBeSetFromTheEnvironmentStyleKey()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AzureOpenAI:DailyQuestionLimit"] = "40" })
            .Build();

        Assert.Equal(40, configured.GetSection("AzureOpenAI").Get<AiSettings>()!.DailyQuestionLimit);
    }
}
