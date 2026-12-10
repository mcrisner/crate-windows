using System.Text.RegularExpressions;

namespace Crate.Core;

/// Recognizes "slow down" answers from Spotify, YouTube and SoundCloud.
public static class RateLimit
{
    // A bare 429 also turns up in IDs and progress, so it needs context.
    // "Sign in to confirm your age" is not a bot check.
    static readonly Regex re = new(string.Join("|",
        @"http(?: error|/\S+)?:? 429\b", @"status(?: ?code)?['"": =]+429\b", @"\b429:? (?:client error|too many)", @"error code:? 429\b",
        "too many requests", @"rate[- ]?limit(?:ed|ing)?\b", "confirm you.?.?re not a bot", @"not a (?:bot|robot)\b", "captcha", "unusual traffic"),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex after = new(@"retry[- ]after[^0-9\n]{0,12}(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool Matches(string text) => re.IsMatch(text);
    public static int? RetryAfter(string text) => after.Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    internal static RateLimited? Error(string text) => Matches(text) ? new RateLimited(RetryAfter(text), text) : null;

    /// The rate limit behind an error, if that's what it is.
    public static RateLimited? From(Exception e) => e switch
    {
        RateLimited r => r,
        ProcessError p => Error(p.Result.Combined),
        _ => Error(e.Message),
    };
}

/// Slows Crate down when a service pushes back, then speeds up again.
public sealed class Backoff
{
    public int Hits { get; private set; }
    public int? Limit { get; private set; }
    int good;

    /// Seconds to wait: what the service asked for, or 30 s doubling to 15 min.
    /// One fewer download at once each time, down to one.
    public double Hit(int? retryAfter, int limit)
    {
        Hits++;
        good = 0;
        Limit = Math.Max(1, (Limit ?? limit) - 1);
        return Math.Max(Math.Min(900, 30 * Math.Pow(2, Math.Min(Hits, 6) - 1)), retryAfter ?? 0);
    }

    /// After five good ones, one step back toward normal.
    public void Ok(int limit)
    {
        if (Hits == 0 || ++good < 5) return;
        good = 0;
        Hits--;
        Limit = Math.Min(limit, (Limit ?? limit) + 1);
        if (Hits == 0) Limit = null;
    }

    public int Allowed(int full) => Math.Min(full, Limit ?? full);
}

/// What went wrong, read from an engine's output.
public enum FailureKind { network, rateLimited, noMatch, engine, other }

public static class Failure
{
    static readonly string[] net = ["timed out", "timeout", "connectionerror", "connection reset", "temporary failure in name resolution",
        "max retries exceeded", "502", "503", "504", "network is unreachable", "remote end closed", "ssl"];
    // getaddrinfo is how Windows reports a failed name lookup.
    static readonly string[] win = ["getaddrinfo failed"];

    public static FailureKind Classify(string text)
    {
        var t = text.ToLowerInvariant();
        bool Has(params string[] s) => s.Any(x => t.Contains(x, StringComparison.Ordinal));
        if (RateLimit.Matches(text)) return FailureKind.rateLimited;
        if (Has("lookuperror", "no results found", "no songs found", "finished without producing audio")) return FailureKind.noMatch;
        if (Has(net) || Has(win)) return FailureKind.network;
        if (Has("traceback", "modulenotfounderror", "attributeerror", "keyerror", "unable to extract", "sign in to confirm", "requested format is not available")) return FailureKind.engine;
        return FailureKind.other;
    }
}
