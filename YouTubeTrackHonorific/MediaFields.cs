using System;

namespace YouTubeTrackHonorific;

internal static class MediaFields
{
    public static string AppHint(string source)
    {
        if (source.Contains("firefox", StringComparison.OrdinalIgnoreCase))
            return "Firefox hint";
        if (source.Contains("msedge", StringComparison.OrdinalIgnoreCase))
            return "Edge hint";
        if (source.Contains("brave", StringComparison.OrdinalIgnoreCase))
            return "Brave hint";
        if (source.Contains("chrome", StringComparison.OrdinalIgnoreCase))
            return "Chrome hint";
        if (source.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            return "Spotify hint";
        return "Unidentified app";
    }

    public static string SiteHint(string? artist, string? title, string? album)
    {
        var matches = GetSiteHint(artist) | GetSiteHint(title) | GetSiteHint(album);
        return matches switch
        {
            1 => "YouTube label or host",
            2 => "YouTube Music label or host",
            3 => "Multiple YouTube labels or hosts",
            _ => "None"
        };
    }

    private static int GetSiteHint(string? value)
    {
        var text = Normalize(value);
        if (text.Length == 0 || text.Length > 512)
            return 0;

        if (text.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (text.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            text = uri.Host;
        }

        if (text.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (text.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("m.youtube.com", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static string Normalize(string? value) => value?.Trim() ?? string.Empty;

    internal sealed class RedactedField
    {
        private string previous = string.Empty;
        private int revision;

        public string Observe(string? value)
        {
            // A per-session counter tracks field transitions without revealing the text.
            var clean = Normalize(value);
            if (clean.Length > 4096)
                clean = clean[..4096];
            if (!string.Equals(clean, previous, StringComparison.Ordinal))
            {
                previous = clean;
                revision++;
            }

            return clean.Length == 0 ? "—" : $"#{revision}";
        }
    }
}
