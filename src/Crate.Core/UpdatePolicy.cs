using System.Text.RegularExpressions;

namespace Crate.Core;

/// The oldest version allowed to download, written in the newest release's
/// notes as a line like "min-version: 1.2.0".
public static class UpdatePolicy
{
    public const string TooOld = "This version of Crate is too old to download. Update to continue.";
    static readonly Regex line = new(@"^[\s>*_`<!-]*min-version\s*:\s*v?(\d+(?:\.\d+){0,3})", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static Version? Parse(string? v)
    {
        if (v == null) return null;
        var m = Regex.Match(v, @"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        static int N(Group g) => g.Success && int.TryParse(g.Value, out var n) ? n : 0;
        return m.Success ? new Version(N(m.Groups[1]), N(m.Groups[2]), N(m.Groups[3])) : null;
    }

    public static Version? MinVersion(string? notes) => notes != null && line.Match(notes) is { Success: true } m ? Parse(m.Groups[1].Value) : null;
    public static bool IsTooOld(string? current, Version? min) => min != null && Parse(current) is { } c && c < min;

    /// Remembered, so the requirement holds when a later launch is offline.
    public static Version? Remembered { get => Parse(AppSettings.Get("minVersion")); set => AppSettings.Set("minVersion", value?.ToString()); }
}
