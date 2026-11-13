namespace CoffeeMoon.StoreSync.Core.Retry;

/// <summary>
/// Bounded exponential backoff with jitter.
/// The delay is computed rather than slept here so it can be asserted in tests without any
/// wall-clock dependency, and so the caller stays in control of cancellation.
/// </summary>
public sealed class BackoffPolicy
{
    /// <summary>Default policy for transient Naver and Notion failures.</summary>
    public static BackoffPolicy Default { get; } = new(
        maxAttempts: 5,
        baseDelay: TimeSpan.FromSeconds(2),
        maxDelay: TimeSpan.FromMinutes(2),
        jitterRatio: 0.25);

    /// <summary>Initializes a policy.</summary>
    /// <param name="maxAttempts">Total attempts including the first, at least one.</param>
    /// <param name="baseDelay">Delay before the second attempt.</param>
    /// <param name="maxDelay">Ceiling applied to every computed delay.</param>
    /// <param name="jitterRatio">Fraction of the delay randomized, between 0 and 1.</param>
    public BackoffPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay, double jitterRatio)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(baseDelay.Ticks);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay.Ticks, baseDelay.Ticks);
        ArgumentOutOfRangeException.ThrowIfNegative(jitterRatio);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(jitterRatio, 1.0);

        MaxAttempts = maxAttempts;
        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
        JitterRatio = jitterRatio;
    }

    /// <summary>Total attempts including the first.</summary>
    public int MaxAttempts { get; }

    /// <summary>Delay before the second attempt.</summary>
    public TimeSpan BaseDelay { get; }

    /// <summary>Upper bound on any single delay.</summary>
    public TimeSpan MaxDelay { get; }

    /// <summary>Fraction of the computed delay that is randomized.</summary>
    public double JitterRatio { get; }

    /// <summary>True when another attempt is permitted after the given attempt number.</summary>
    /// <param name="attempt">1-based number of the attempt that just failed.</param>
    public bool ShouldRetry(int attempt) => attempt >= 1 && attempt < MaxAttempts;

    /// <summary>
    /// Delay to wait after the given failed attempt, ignoring jitter.
    /// Exposed separately so tests can assert the doubling sequence deterministically.
    /// </summary>
    /// <param name="attempt">1-based number of the attempt that just failed.</param>
    public TimeSpan GetDelayWithoutJitter(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        // 2^(attempt-1) * baseDelay, saturating at maxDelay. The shift is bounded to avoid
        // overflowing the multiplication on a long-running retry loop.
        int exponent = Math.Min(attempt - 1, 20);
        double multiplier = Math.Pow(2, exponent);
        double ticks = BaseDelay.Ticks * multiplier;

        return ticks >= MaxDelay.Ticks ? MaxDelay : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>
    /// Delay to wait after the given failed attempt, including jitter and any server-supplied
    /// Retry-After value. A server hint always wins, but is still capped by <see cref="MaxDelay"/>
    /// so a malformed header cannot stall the queue indefinitely.
    /// </summary>
    /// <param name="attempt">1-based number of the attempt that just failed.</param>
    /// <param name="retryAfter">Value from a Retry-After header, when present.</param>
    /// <param name="random">Randomness source; defaults to <see cref="Random.Shared"/>.</param>
    public TimeSpan GetDelay(int attempt, TimeSpan? retryAfter = null, Random? random = null)
    {
        if (retryAfter is TimeSpan hint && hint > TimeSpan.Zero)
        {
            return hint > MaxDelay ? MaxDelay : hint;
        }

        TimeSpan baseline = GetDelayWithoutJitter(attempt);
        if (JitterRatio <= 0 || baseline <= TimeSpan.Zero)
        {
            return baseline;
        }

        Random source = random ?? Random.Shared;

        // Jitter is applied symmetrically around the baseline so the average delay is unchanged.
        double offsetRatio = ((source.NextDouble() * 2) - 1) * JitterRatio;
        double ticks = baseline.Ticks * (1 + offsetRatio);
        long clamped = (long)Math.Clamp(ticks, 0, MaxDelay.Ticks);

        return TimeSpan.FromTicks(clamped);
    }
}
