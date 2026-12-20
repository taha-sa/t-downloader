using System.Text.RegularExpressions;

namespace TDownloader.Core.Util;

/// <summary>
/// Toplu indirme için çok satırlı URL ayrıştırma ve IDM tarzı joker (wildcard) genişletme.
/// Örnek: https://host/file_[01-20].zip, https://host/part_[a-d].bin
/// </summary>
public static partial class BatchUrlExpander
{
    public const int DefaultMaxResults = 5000;

    [GeneratedRegex(@"\[(\d+)-(\d+)\]|\[([a-zA-Z])-([a-zA-Z])\]", RegexOptions.CultureInvariant)]
    private static partial Regex WildcardRegex();

    public static IReadOnlyList<string> ExpandLines(string? text, int maxResults = DefaultMaxResults)
    {
        if (string.IsNullOrWhiteSpace(text) || maxResults <= 0) return Array.Empty<string>();
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            foreach (var url in Expand(line, maxResults - results.Count))
            {
                if (IsValidHttpUrl(url) && seen.Add(url))
                {
                    results.Add(url);
                    if (results.Count >= maxResults) return results;
                }
            }
        }
        return results;
    }

    public static IReadOnlyList<string> Expand(string pattern, int maxResults = DefaultMaxResults)
    {
        if (string.IsNullOrWhiteSpace(pattern) || maxResults <= 0) return Array.Empty<string>();
        var match = WildcardRegex().Match(pattern);
        if (!match.Success) return new[] { pattern.Trim() };

        var results = new List<string>();
        string prefix = pattern[..match.Index];
        string suffix = pattern[(match.Index + match.Length)..];

        if (match.Groups[1].Success)
        {
            string s1 = match.Groups[1].Value;
            string s2 = match.Groups[2].Value;
            if (!long.TryParse(s1, out long a) || !long.TryParse(s2, out long b))
                return new[] { pattern.Trim() };
            int pad = (s1.Length > 1 && s1.StartsWith('0')) || (s2.Length > 1 && s2.StartsWith('0'))
                ? Math.Max(s1.Length, s2.Length) : 0;
            int step = a <= b ? 1 : -1;
            for (long i = a; step > 0 ? i <= b : i >= b; i += step)
            {
                string token = pad > 0 ? i.ToString().PadLeft(pad, '0') : i.ToString();
                var expanded = Expand(prefix + token + suffix, maxResults - results.Count);
                results.AddRange(expanded);
                if (results.Count >= maxResults) break;
            }
            return results;
        }

        char c1 = match.Groups[3].Value[0];
        char c2 = match.Groups[4].Value[0];
        // Sadece aynı büyük/küçük harf grubu içinde aralık genişletilir.
        if (char.IsLower(c1) != char.IsLower(c2))
            return new[] { pattern.Trim() };
        int cStep = c1 <= c2 ? 1 : -1;
        for (int c = c1; cStep > 0 ? c <= c2 : c >= c2; c += cStep)
        {
            var expanded = Expand(prefix + (char)c + suffix, maxResults - results.Count);
            results.AddRange(expanded);
            if (results.Count >= maxResults) break;
        }
        return results;
    }

    public static bool IsValidHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
}
