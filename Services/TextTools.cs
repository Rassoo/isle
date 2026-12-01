using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Isle.Services;

/// <summary>The "Text" tab's tools. Each takes text and returns the transformed text (or throws with a message).</summary>
public static class TextTools
{
    public static readonly (string Key, string Title)[] All =
    {
        ("layout", "Layout"), ("upper", "UPPER"),
        ("lower", "lower"), ("title", "Each Word"),
        ("sentence", "Sentence"), ("translit", "Translit"),
        ("joinlines", "No line breaks"), ("spaces", "Extra spaces"),
        ("jsonpretty", "JSON pretty"), ("jsonline", "JSON one line"),
        ("tobase64", "→ Base64"), ("frombase64", "Base64 →"),
        ("urlenc", "→ URL"), ("urldec", "URL →"),
        ("sort", "Sort lines"), ("unique", "Unique lines"),
        ("noempty", "No empty lines"), ("reverse", "Reverse"),
    };

    public static string Apply(string key, string t)
    {
        t ??= "";
        switch (key)
        {
            case "layout": return FixLayout(t);
            case "upper": return t.ToUpper(CultureInfo.CurrentCulture);
            case "lower": return t.ToLower(CultureInfo.CurrentCulture);
            case "title": return Regex.Replace(t.ToLower(CultureInfo.CurrentCulture), @"(^|[\s\-""«(\[])(\p{L})",
                                m => m.Groups[1].Value + m.Groups[2].Value.ToUpper(CultureInfo.CurrentCulture));
            case "sentence":
                var low = t.ToLower(CultureInfo.CurrentCulture);
                return Regex.Replace(low, @"(^\s*|[.!?…]\s+|\n\s*)(\p{L})",
                    m => m.Groups[1].Value + m.Groups[2].Value.ToUpper(CultureInfo.CurrentCulture));
            case "translit": return Translit(t);
            case "joinlines": return Regex.Replace(t, @"\s*\r?\n\s*", " ").Trim();
            case "spaces":
                var lines = t.Replace("\r", "").Split('\n').Select(l => Regex.Replace(l, @"[ \t ]{2,}", " ").Trim());
                return string.Join("\n", lines);
            case "jsonpretty":
                using (var d = JsonDocument.Parse(t))
                    return JsonSerializer.Serialize(d.RootElement, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            case "jsonline":
                using (var d = JsonDocument.Parse(t))
                    return JsonSerializer.Serialize(d.RootElement, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            case "tobase64": return Convert.ToBase64String(Encoding.UTF8.GetBytes(t));
            case "frombase64": return Encoding.UTF8.GetString(Convert.FromBase64String(t.Trim()));
            case "urlenc": return Uri.EscapeDataString(t);
            case "urldec": return Uri.UnescapeDataString(t.Replace("+", " "));
            case "sort": return string.Join("\n", Lines(t).OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase));
            case "unique": return string.Join("\n", Lines(t).Distinct());
            case "noempty": return string.Join("\n", Lines(t).Where(l => l.Trim().Length > 0));
            case "reverse": return new string(t.Reverse().ToArray());
        }
        return t;
    }

    private static IEnumerable<string> Lines(string t) => t.Replace("\r", "").Split('\n');

    // ---------- keyboard layout fix: "ghbdtn" ⇄ "привет" (Ukrainian layout + Russian letters) ----------
    private const string En = "qwertyuiop[]asdfghjkl;'zxcvbnm,./`QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>?~";
    private const string Uk = "йцукенгшщзхїфівапролджєячсмитьбю.'ЙЦУКЕНГШЩЗХЇФІВАПРОЛДЖЄЯЧСМИТЬБЮ,₴";
    private const string Ru = "йцукенгшщзхъфывапролджэячсмитьбю.ёЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮ,Ё";

    public static string FixLayout(string t)
    {
        int latin = t.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
        int cyr = t.Count(c => c is >= 'А' and <= 'я' or 'і' or 'ї' or 'є' or 'ґ' or 'І' or 'Ї' or 'Є' or 'Ґ' or 'ё' or 'Ё');
        var sb = new StringBuilder(t.Length);
        if (latin >= cyr)
        {
            // typed in EN by mistake → Ukrainian (Russian if the text looks Russian is impossible to know; use UK)
            foreach (var c in t) { int i = En.IndexOf(c); sb.Append(i >= 0 ? Uk[i] : c); }
        }
        else
        {
            foreach (var c in t)
            {
                int i = Uk.IndexOf(c);
                if (i < 0) i = Ru.IndexOf(c);
                sb.Append(i >= 0 ? En[i] : c);
            }
        }
        return sb.ToString();
    }

    // ---------- transliteration (Ukrainian KMU-2010 + Russian letters) ----------
    private static readonly Dictionary<char, string> Tr = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "h", ['ґ'] = "g", ['д'] = "d", ['е'] = "e", ['є'] = "ie", ['ж'] = "zh",
        ['з'] = "z", ['и'] = "y", ['і'] = "i", ['ї'] = "i", ['й'] = "i", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n",
        ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
        ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ь'] = "", ['ю'] = "iu", ['я'] = "ia", ['\''] = "", ['’'] = "",
        ['ы'] = "y", ['э'] = "e", ['ё'] = "e", ['ъ'] = ""
    };
    private static readonly Dictionary<char, string> TrStart = new() { ['є'] = "ye", ['ї'] = "yi", ['й'] = "y", ['ю'] = "yu", ['я'] = "ya" };

    public static string Translit(string t)
    {
        var sb = new StringBuilder(t.Length * 2);
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            char lc = char.ToLowerInvariant(c);
            bool wordStart = i == 0 || !char.IsLetter(t[i - 1]);
            string r;
            if (wordStart && TrStart.TryGetValue(lc, out var s0)) r = s0;
            else if (lc == 'г' && i > 0 && char.ToLowerInvariant(t[i - 1]) == 'з') r = "gh";
            else if (!Tr.TryGetValue(lc, out r)) { sb.Append(c); continue; }
            if (char.IsUpper(c) && r.Length > 0)
            {
                bool nextUpper = i + 1 < t.Length && char.IsUpper(t[i + 1]);
                r = nextUpper ? r.ToUpperInvariant() : char.ToUpperInvariant(r[0]) + r[1..];
            }
            sb.Append(r);
        }
        return sb.ToString();
    }

    public static string Stats(string t)
    {
        t ??= "";
        int chars = t.Replace("\r", "").Length;
        int noSpace = t.Count(c => !char.IsWhiteSpace(c));
        int words = Regex.Matches(t, @"[\p{L}\p{N}][\p{L}\p{N}'’\-]*").Count;
        int lines = t.Length == 0 ? 0 : t.Replace("\r", "").Split('\n').Length;
        return string.Format(Isle.Core.Loc.T("{0} chars · {1} without spaces · {2} words · {3} lines"), chars, noSpace, words, lines);
    }
}

public class Reminder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public DateTime Due { get; set; }
    public bool Daily { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string When
    {
        get
        {
            var d = Due.Date == DateTime.Today ? "today" : Due.Date == DateTime.Today.AddDays(1) ? "tomorrow" : Due.ToString("ddd d MMM");
            return (Daily ? "every day · " : d + " · ") + Due.ToString("HH:mm");
        }
    }
}

/// <summary>Understands "call mom tomorrow at 9", "pills every day at 23:00", "in 20 minutes turn off the stove"
/// in English, Ukrainian and Russian.</summary>
public static class ReminderParser
{
    private static readonly RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static Reminder Parse(string input, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = " " + input.Trim() + " ";
        DateTime? due = null;
        bool daily = false, dayGiven = false;
        DateTime day = now.Date;
        int? hour = null, minute = null;

        string Cut(Match m) { s = s.Remove(m.Index, m.Length).Insert(m.Index, " "); return m.Value; }

        // relative: in 20 minutes / через 20 хвилин / через 2 часа
        var rel = Regex.Match(s, @"\s(?:in|через)\s+(\d+(?:[.,]\d+)?)\s*(минут\w*|мин\.?|хвилин\w*|хв\.?|minutes?|mins?|m\b|час\w*|годин\w*|год\.?|hours?|hrs?|h\b|секунд\w*|seconds?|secs?|s\b)", O);
        if (!rel.Success) rel = Regex.Match(s, @"\s(?:in|через)\s+(пол|пів)\s*(час\w*|годин\w*)", O);
        if (rel.Success)
        {
            double n = rel.Groups[1].Value is "пол" or "пів" ? 0.5 : double.Parse(rel.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            var unit = rel.Groups[2].Value.ToLowerInvariant();
            TimeSpan span = unit.StartsWith("ч") || unit.StartsWith("г") || unit.StartsWith("h") ? TimeSpan.FromHours(n)
                          : unit.StartsWith("с") || unit.StartsWith("s") ? TimeSpan.FromSeconds(n)
                          : TimeSpan.FromMinutes(n);
            due = now + span;
            Cut(rel);
        }

        // every day
        var ev = Regex.Match(s, @"\s(every\s*day|daily|каждый\s+день|ежедневно|щодня|кожного\s+дня|кожен\s+день)\s", O);
        if (ev.Success) { daily = true; Cut(ev); }

        // day words
        var dw = Regex.Match(s, @"\s(day\s+after\s+tomorrow|послезавтра|післязавтра|tomorrow|завтра|today|сегодня|сьогодні)\s", O);
        if (dw.Success)
        {
            var w = dw.Groups[1].Value.ToLowerInvariant();
            day = w.Contains("after") || w.StartsWith("после") || w.StartsWith("після") ? now.Date.AddDays(2)
                : w is "tomorrow" or "завтра" ? now.Date.AddDays(1) : now.Date;
            dayGiven = true;
            Cut(dw);
        }

        // time: at 9, at 9:30, at 9pm, в 23:00, о 9, в 9 вечера
        var tm = Regex.Match(s, @"\s(?:at|в|во|о|об|на)\s+(\d{1,2})(?:[:.](\d{2}))?\s*(am|pm|утра|ранку|дня|вечера|вечора|ночи|ночі)?(?=\s|$)", O);
        if (!tm.Success) tm = Regex.Match(s, @"\s(\d{1,2})[:.](\d{2})()(?=\s|$)", O);
        if (tm.Success)
        {
            int h = int.Parse(tm.Groups[1].Value);
            int mi = tm.Groups[2].Success && tm.Groups[2].Value.Length > 0 ? int.Parse(tm.Groups[2].Value) : 0;
            var mer = tm.Groups[3].Value.ToLowerInvariant();
            if ((mer is "pm" or "дня" or "вечера" or "вечора") && h < 12) h += 12;
            if ((mer is "am" or "ночи" or "ночі" or "утра" or "ранку") && h == 12) h = 0;
            if (h < 24 && mi < 60) { hour = h; minute = mi; Cut(tm); }
        }

        if (due == null)
        {
            if (hour == null && !dayGiven && !daily) return null;      // no time information at all
            var t = day.AddHours(hour ?? 9).AddMinutes(minute ?? 0);
            if (!dayGiven && t <= now) t = t.AddDays(1);
            due = t;
        }

        var text = Regex.Replace(s, @"\s{2,}", " ").Trim().Trim(',', '.', '-', '—');
        if (text.Length == 0) text = input.Trim();
        text = char.ToUpper(text[0]) + text[1..];
        return new Reminder { Text = text, Due = due.Value, Daily = daily };
    }
}
