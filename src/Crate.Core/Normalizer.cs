using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Crate.Core;

/// One way of reading a track's name, used for metadata dedupe. TitleKey is
/// "base title#version1+version2", so a remix never matches the original.
public sealed record NameKey(string TitleKey, HashSet<string> Artists)
{
    public bool Matches(NameKey o) => TitleKey == o.TitleKey && Artists.Overlaps(o.Artists);
    public bool Equals(NameKey? o) => o != null && TitleKey == o.TitleKey && Artists.SetEquals(o.Artists);
    public override int GetHashCode() => TitleKey.GetHashCode();
}

public static partial class Normalizer
{
    public const int Version = 2;

    /// Parenthesized text that does not make a different recording.
    static readonly Regex[] ignorable = new[]
    {
        @"^original( mix)?$", @"^remaster(ed)?( \d{4})?$", @"^\d{4} remaster(ed)?$", "^explicit$", "^clean$",
        "^official( music)? (video|audio)$", "^(official )?lyric(s)?( video)?$", "^audio$", "^hq$", "^hd$",
        "^free (dl|download)$", "^out now$", "^visuali[sz]er$", "^radio$",
    }.Select(p => new Regex(p, RegexOptions.CultureInvariant)).ToArray();

    const string promo = @"(?:free ?dl|free ?download|out now!?|download for full mix|premiere|supported by [^\])]*|official (?:music )?video|official audio|\d+k freebie)";
    const RegexOptions ic = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly Regex promoGroup = new(@"\s*[\(\[]\s*" + promo + @"\s*[\)\]]\s*", ic);
    static readonly Regex promoEnd = new(@"\s+(?:free ?dl|free ?download|official audio)\s*$", ic);
    static readonly Regex spaces = new(@"\s{2,}");

    /// Removes promo tags from an upload's title: "(FREE DL)", "[Out Now]", a
    /// trailing "Free Download". Version names are never touched.
    public static string WithoutPromo(string title)
    {
        var s = spaces.Replace(promoEnd.Replace(promoGroup.Replace(title, " "), ""), " ").Trim();
        return s.Length == 0 ? title : s;
    }

    /// Lowercase, strip accents and width variants.
    public static string Fold(string s)
    {
        var w = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= '\uFF01' and <= '\uFF5E') w.Append((char)(c - 0xFEE0));
            else if (c == '\u3000') w.Append(' ');
            else if (c is >= '\uFF61' and <= '\uFFDC') w.Append(c.ToString().Normalize(NormalizationForm.FormKC));
            else w.Append(c);
        }
        var o = new StringBuilder(w.Length);
        // A lone surrogate can't be normalized.
        string d; try { d = w.ToString().Normalize(NormalizationForm.FormD); } catch (ArgumentException) { d = w.ToString(); }
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) o.Append(c);
        return o.ToString().ToLowerInvariant().Replace("ß", "ss");
    }

    /// Letters and digits only, single spaces.
    internal static string Squash(string s)
    {
        var o = new StringBuilder();
        foreach (var r in Fold(s).EnumerateRunes())
        {
            var c = Rune.GetUnicodeCategory(r);
            bool keep = Rune.IsLetter(r) || Rune.IsNumber(r)
                || c is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (keep) o.Append(r.ToString()); else o.Append(' ');
        }
        return string.Join(' ', o.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    static readonly Regex artistSplit = new(
        @"\s*(?:,|&|\+|/|;|\bfeat\.?(?=\s)|\bft\.?(?=\s)|\bfeaturing\b|\bwith\b|\s+x\s+|\s+and\s+|\bvs\.?(?=\s))\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static HashSet<string> ArtistTokens(IEnumerable<string> artists) =>
        artists.SelectMany(a => artistSplit.Split(a)).Select(Squash).Where(k => k.Length > 0).ToHashSet();

    static readonly Regex featInTitle = new(
        @"[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+([^\)\]]+)[\)\]]|\s(?:feat\.?|ft\.?|featuring)\s+([^\(\[]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex groupRE = new(@"[\(\[\{]([^\)\]\}]*)[\)\]\}]");

    internal static (string Key, List<string> Featured) TitleKey(string title)
    {
        var featured = new List<string>();
        var t = title;
        foreach (var m in featInTitle.Matches(title).Reverse())
        {
            for (int g = 1; g <= 2; g++) if (m.Groups[g].Success) featured.Add(m.Groups[g].Value);
            t = t[..m.Index] + " " + t[(m.Index + m.Length)..];
        }
        var versions = new List<string>();
        foreach (Match m in groupRE.Matches(t))
        {
            var inner = Squash(m.Groups[1].Value);
            if (inner.Length == 0 || ignorable.Any(r => r.IsMatch(inner))) continue;
            versions.Add(inner);
        }
        versions.Sort(StringComparer.Ordinal);
        return (Squash(groupRE.Replace(t, " ")) + "#" + string.Join('+', versions), featured);
    }

    /// All plausible readings of a (title, artists) pair. trustArtists is true
    /// for platform metadata (Spotify, Apple Music), false for files and
    /// SoundCloud uploads, where the title often reads "Artist - Title".
    public static List<NameKey> Keys(string title, IEnumerable<string> artists, bool trustArtists)
    {
        var list = artists.ToList();
        var o = new HashSet<NameKey>();
        void Add(string t, IEnumerable<string> a)
        {
            var (k, feat) = TitleKey(t);
            var tokens = ArtistTokens(a.Concat(feat));
            if (!k.StartsWith('#') && tokens.Count > 0) o.Add(new NameKey(k, tokens));
        }
        Add(title, list);
        int i = title.IndexOf(" - ", StringComparison.Ordinal);
        if (i >= 0)
        {
            string left = title[..i], right = title[(i + 3)..];
            Add($"{left} ({right})", list);
            if (!trustArtists) Add(right, list.Prepend(left));
        }
        return o.ToList();
    }
}
