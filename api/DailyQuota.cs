/// <summary>
/// A hard ceiling on how many questions the API answers per UTC day, so a flood of visitors (or one script with many
/// addresses) cannot run up the Azure OpenAI bill: the per-address rate limit and the deployment's tokens-per-minute
/// quota only slow spending down, they do not stop it. One question is one chat request that passed validation, taken
/// before anything is sent to Azure; a request that later fails still counts, so the cap is never exceeded. The count
/// lives in memory (like the rate limiter) and starts again from zero when the app restarts or the UTC day changes.
/// </summary>
internal sealed class DailyQuota
{
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DateOnly _day;
    private int _used;
    private bool _denialReported;

    /// <param name="limit">Questions allowed per UTC day; 0 means no cap.</param>
    public DailyQuota(int limit, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentNullException.ThrowIfNull(time);
        Limit = limit;
        _time = time;
    }

    public int Limit { get; }

    /// <summary>Takes one question from today's allowance, or says how long until there is a new allowance.</summary>
    public QuotaDecision TryTake()
    {
        if (Limit == 0) return new QuotaDecision(true, TimeSpan.Zero, false);

        var now = _time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        lock (_gate)
        {
            if (today != _day)
            {
                _day = today;
                _used = 0;
                _denialReported = false;
            }

            if (_used < Limit)
            {
                _used++;
                return new QuotaDecision(true, TimeSpan.Zero, false);
            }

            var firstDenial = !_denialReported;
            _denialReported = true;
            var nextMidnight = new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            return new QuotaDecision(false, nextMidnight - now, firstDenial);
        }
    }
}

/// <param name="Allowed">The question may be answered.</param>
/// <param name="RetryAfter">When refused: the time until the next UTC midnight.</param>
/// <param name="FirstDenialToday">When refused: true only for the first refusal of the day (so it is logged once).</param>
internal readonly record struct QuotaDecision(bool Allowed, TimeSpan RetryAfter, bool FirstDenialToday);
