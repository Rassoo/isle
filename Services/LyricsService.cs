using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Isle.Services;

public sealed record LyricLine(TimeSpan At, string Text);

/// <summary>
/// Song lyrics from LRCLIB (lrclib.net): a free, open database, no account or key.
/// Only the song that is playing is looked up; results are kept in memory and on disk.
/// </summary>
public class LyricsService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly Dictionary<string, List<LyricLine>> _cache = new();
    private readonly string _dir;

    static LyricsService() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("Isle/0.3 (Windows desktop island)");

    public LyricsService(string dataDir) => _dir = Path.Combine(dataDir, "lyrics");

    /// <summary>Synced lines (with times) when available, otherwise plain lines (time = -1), null when not found.</summary>
    public async Task<List<LyricLine>> GetAsync(string artist, string title, string album, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        title = Clean(title);
        artist = (artist ?? "").Replace(" - Topic", "").Trim();
        var key = (artist + "|" + title).ToLowerInvariant();
        if (_cache.TryGetValue(key, out var hit)) return hit;

        // "v2": older copies could hold another song's lyrics (the loose search took the first hit)
        var file = Path.Combine(_dir, "v2-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16] + ".json");
        try
        {
            if (File.Exists(file))
            {
                var cached = Parse(await File.ReadAllTextAsync(file));
                _cache[key] = cached;
                return cached;
            }
        }
        catch { }

        string json = null;
        try
        {
            var q = $"artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
            if (!string.IsNullOrWhiteSpace(album)) q += "&album_name=" + Uri.EscapeDataString(album);
            if (duration > TimeSpan.Zero) q += "&duration=" + (int)Math.Round(duration.TotalSeconds);
            var r = await Http.GetAsync("https://lrclib.net/api/get?" + q);
            if (r.IsSuccessStatusCode) json = await r.Content.ReadAsStringAsync();
            // an exact hit in another alphabet than the title is almost always a different song with the same name
            if (json != null && !SameScript(LyricsText(json), title + " " + artist)) json = null;
            if (json == null)
            {
                // looser search — but only accept a result that is really this song:
                // same artist, same title, about the same length; otherwise show nothing rather than the wrong words
                var s = await Http.GetStringAsync($"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}");
                using var doc = JsonDocument.Parse(s);
                JsonElement? best = null;
                int bestScore = int.MinValue;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    string Str(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
                    if (!SameName(Str("artistName"), artist) || !SameName(Str("trackName"), title)) continue;
                    double dur = el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                    if (duration > TimeSpan.Zero && dur > 0 && Math.Abs(dur - duration.TotalSeconds) > 4) continue;
                    bool synced = el.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String;
                    var text = synced ? sl.GetString() : Str("plainLyrics");
                    int score = (synced ? 10 : 0) + (SameScript(text, title + " " + artist) ? 5 : 0) - (int)Math.Abs(dur - duration.TotalSeconds);
                    if (score > bestScore) { bestScore = score; best = el; }
                }
                if (best != null) json = best.Value.GetRawText();
            }
        }
        catch { return null; }   // offline: try again next time

        var lines = json == null ? null : Parse(json);
        _cache[key] = lines;
        try { Directory.CreateDirectory(_dir); await File.WriteAllTextAsync(file, json ?? "{}"); } catch { }
        return lines;
    }

    private static List<LyricLine> Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("instrumental", out var ins) && ins.ValueKind == JsonValueKind.True) return null;
            if (root.TryGetProperty("syncedLyrics", out var synced) && synced.ValueKind == JsonValueKind.String)
            {
                var list = new List<LyricLine>();
                foreach (var raw in synced.GetString().Split('\n'))
                {
                    var m = Regex.Match(raw, @"^\[(\d+):(\d+(?:\.\d+)?)\]\s*(.*)$");
                    if (!m.Success) continue;
                    var at = TimeSpan.FromMinutes(int.Parse(m.Groups[1].Value)) +
                             TimeSpan.FromSeconds(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                    list.Add(new LyricLine(at, m.Groups[3].Value.Trim()));
                }
                if (list.Count > 0) return list;
            }
            if (root.TryGetProperty("plainLyrics", out var plain) && plain.ValueKind == JsonValueKind.String)
                return plain.GetString().Split('\n').Select(l => new LyricLine(TimeSpan.FromSeconds(-1), l.Trim())).ToList();
        }
        catch { }
        return null;
    }

    private static string LyricsText(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            foreach (var n in new[] { "syncedLyrics", "plainLyrics" })
                if (d.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        }
        catch { }
        return "";
    }

    private static string Norm(string s) => new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>"The Weeknd" ≈ "the weeknd", "Artist feat. X" ≈ "Artist".</summary>
    private static bool SameName(string a, string b)
    {
        string x = Norm(a), y = Norm(b);
        if (x.Length == 0 || y.Length == 0) return x == y;
        return x == y || (Math.Min(x.Length, y.Length) >= 3 && (x.Contains(y) || y.Contains(x)));
    }

    /// <summary>Lyrics written in the same alphabet as the title (Latin, Cyrillic, …).</summary>
    private static bool SameScript(string lyrics, string title)
    {
        static int Kind(char c) => c < 0x250 ? 0 : c is >= '\u0400' and <= '\u04FF' ? 1 : 2;
        var t = title.Where(char.IsLetter).Select(Kind).GroupBy(k => k).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
        var letters = (lyrics ?? "").Where(char.IsLetter).Take(400).ToList();
        if (letters.Count == 0) return true;
        return letters.Count(c => Kind(c) == t) > letters.Count / 2;
    }

    /// <summary>"Song (Official Video) [4K]" → "Song"; "Artist - Song" (YouTube) → "Song".</summary>
    private static string Clean(string t)
    {
        t = Regex.Replace(t, @"\s*[\(\[][^\)\]]*(official|video|audio|lyric|visuali[sz]er|remaster|4k|hd|mv)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        return t.Trim();
    }

    /// <summary>Index of the line being sung at <paramref name="pos"/> (-1 before the first one).</summary>
    public static int IndexAt(List<LyricLine> lines, TimeSpan pos)
    {
        if (lines == null || lines.Count == 0 || lines[0].At < TimeSpan.Zero) return -1;
        int i = -1;
        for (int k = 0; k < lines.Count && lines[k].At <= pos + TimeSpan.FromMilliseconds(250); k++) i = k;
        return i;
    }
}
