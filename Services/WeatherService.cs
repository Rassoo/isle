using System.Text.RegularExpressions;
using Isle.Core;
using System.Globalization;
using System.Text.Json;

namespace Isle.Services;

public class HourForecast
{
    public DateTime Time { get; set; }
    public double Temp { get; set; }
    public string Icon { get; set; }
    public string Symbol { get; set; }
    public double Precip { get; set; }
}

public class DayForecast
{
    public DateTime Date { get; set; }
    public string Icon { get; set; }
    public string Symbol { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Precip { get; set; }
}

/// <summary>Free weather: city lookup via Open-Meteo geocoding, forecast via MET Norway (no API keys).</summary>
public class WeatherService
{
    private static readonly HttpClient Http = CreateClient();
    private string _cityCached;
    private double _lat, _lon;

    public string City { get; private set; }
    public double Lat => _lat;
    public double Lon => _lon;

    // now
    public double? Temp { get; private set; }
    public double? FeelsLike { get; private set; }
    public string Icon { get; private set; }
    public string Symbol { get; private set; }
    public string Summary { get; private set; }
    public double? WindMs { get; private set; }
    public double? WindFrom { get; private set; }          // degrees the wind comes from
    public double? Humidity { get; private set; }
    public double? DewPoint { get; private set; }
    public double? Pressure { get; private set; }
    public int PressureTrend { get; private set; }         // -1 falling, 0 steady, 1 rising
    public double? Uv { get; private set; }
    public double? UvTomorrowMax { get; private set; }

    // today
    public double? Min24 { get; private set; }
    public double? Max24 { get; private set; }
    public double? TodayMin { get; private set; }
    public double? TodayMax { get; private set; }
    public double PrecipToday { get; private set; }
    public List<double> PrecipHoursToday { get; private set; } = new();   // rest of today, hour by hour
    public string Outlook { get; private set; }            // "Snow ends by 0:00, down to −5° at night"
    public DateTime? Sunrise { get; private set; }
    public DateTime? Sunset { get; private set; }

    // lists
    public List<HourForecast> Hours { get; private set; } = new();       // next 12 h, every 2 h (home card)
    public List<HourForecast> Hours24 { get; private set; } = new();     // next 24 h, every 3 h
    public List<DayForecast> Days { get; private set; } = new();

    public string Error { get; private set; }
    public DateTime Updated { get; private set; }
    /// <summary>"Rain"/"Snow" when precipitation starts within ~2 hours and it is dry now; otherwise null.</summary>
    public string PrecipSoon { get; private set; }
    public DateTime PrecipAt { get; private set; }

    public event Action Changed;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Isle/0.2 (personal desktop widget)");
        return c;
    }

    private static double? D(JsonElement details, string name) =>
        details.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public async Task RefreshAsync(string city)
    {
        try
        {
            Error = null;
            if (string.IsNullOrWhiteSpace(city)) city = "Geneva";

            if (!string.Equals(city, _cityCached, StringComparison.OrdinalIgnoreCase))
            {
                var geoUrl = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" +
                             Uri.EscapeDataString(city.Trim());
                using var geo = JsonDocument.Parse(await Http.GetStringAsync(geoUrl));
                if (!geo.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                    throw new Exception($"City \"{city}\" not found");
                var r = results[0];
                _lat = r.GetProperty("latitude").GetDouble();
                _lon = r.GetProperty("longitude").GetDouble();
                City = r.GetProperty("name").GetString();
                _cityCached = city;
            }

            var inv = CultureInfo.InvariantCulture;
            var url = $"https://api.met.no/weatherapi/locationforecast/2.0/complete?lat={Math.Round(_lat, 4).ToString(inv)}&lon={Math.Round(_lon, 4).ToString(inv)}";
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            var series = doc.RootElement.GetProperty("properties").GetProperty("timeseries");

            var now = DateTime.Now;
            var all = new List<(DateTime Time, JsonElement Det, string Sym, double Precip, double? Pmin, double? Pmax, string Sym6, double P6)>();
            foreach (var ts in series.EnumerateArray())
            {
                var time = ts.GetProperty("time").GetDateTime().ToLocalTime();
                var data = ts.GetProperty("data");
                var det = data.GetProperty("instant").GetProperty("details");
                string sym = "", sym6 = "";
                double precip = 0, p6 = 0;
                if (data.TryGetProperty("next_1_hours", out var n1))
                {
                    sym = n1.GetProperty("summary").GetProperty("symbol_code").GetString() ?? "";
                    if (n1.TryGetProperty("details", out var d1)) precip = D(d1, "precipitation_amount") ?? 0;
                }
                if (data.TryGetProperty("next_6_hours", out var n6))
                {
                    sym6 = n6.GetProperty("summary").GetProperty("symbol_code").GetString() ?? "";
                    if (n6.TryGetProperty("details", out var d6)) p6 = D(d6, "precipitation_amount") ?? 0;
                    if (sym.Length == 0) sym = sym6;
                }
                all.Add((time, det.Clone(), sym, precip, null, null, sym6, p6));
            }
            if (all.Count == 0) throw new Exception("Empty forecast");

            // ---- now ----
            var cur = all[0];
            Temp = D(cur.Det, "air_temperature");
            WindMs = D(cur.Det, "wind_speed");
            WindFrom = D(cur.Det, "wind_from_direction");
            Humidity = D(cur.Det, "relative_humidity");
            DewPoint = D(cur.Det, "dew_point_temperature");
            Pressure = D(cur.Det, "air_pressure_at_sea_level");
            Uv = D(cur.Det, "ultraviolet_index_clear_sky");
            Symbol = cur.Sym;
            Icon = ToEmoji(cur.Sym);
            Summary = ToText(cur.Sym);
            FeelsLike = Temp == null ? null : Apparent(Temp.Value, WindMs ?? 0);

            var later = all.FirstOrDefault(a => a.Time >= cur.Time.AddHours(3));
            var p3 = later.Time == default ? null : D(later.Det, "air_pressure_at_sea_level");
            PressureTrend = Pressure == null || p3 == null ? 0 : p3 - Pressure > 0.7 ? 1 : p3 - Pressure < -0.7 ? -1 : 0;

            // ---- 24 h / today ----
            double? mn = null, mx = null, tmn = null, tmx = null;
            double pToday = 0;
            var pHours = new List<double>();
            foreach (var a in all)
            {
                var t = D(a.Det, "air_temperature") ?? 0;
                if (a.Time <= now.AddHours(24)) { mn = mn == null ? t : Math.Min(mn.Value, t); mx = mx == null ? t : Math.Max(mx.Value, t); }
                if (a.Time.Date == now.Date)
                {
                    tmn = tmn == null ? t : Math.Min(tmn.Value, t); tmx = tmx == null ? t : Math.Max(tmx.Value, t);
                    pToday += a.Precip;
                    pHours.Add(a.Precip);
                }
            }
            Min24 = mn; Max24 = mx; TodayMin = tmn ?? Temp; TodayMax = tmx ?? Temp;
            PrecipToday = Math.Round(pToday, 1);
            PrecipHoursToday = pHours;

            // UV tomorrow
            UvTomorrowMax = all.Where(a => a.Time.Date == now.Date.AddDays(1))
                               .Select(a => D(a.Det, "ultraviolet_index_clear_sky") ?? 0).DefaultIfEmpty(0).Max();

            // ---- hourly lists ----
            Hours = all.Skip(1).Take(12).Where((_, i) => i % 2 == 1)
                       .Select(a => new HourForecast { Time = a.Time, Temp = D(a.Det, "air_temperature") ?? 0, Icon = ToEmoji(a.Sym), Symbol = a.Sym, Precip = a.Precip }).ToList();
            Hours24 = all.Where(a => a.Time > now && a.Time <= now.AddHours(25)).Where((_, i) => i % 3 == 0).Take(8)
                       .Select(a => new HourForecast { Time = a.Time, Temp = D(a.Det, "air_temperature") ?? 0, Icon = ToEmoji(a.Sym), Symbol = a.Sym, Precip = a.Precip > 0 ? a.Precip : a.P6 / 6 }).ToList();

            // ---- days ----
            Days = all.GroupBy(a => a.Time.Date).Take(7).Select(g =>
            {
                var temps = g.Select(a => D(a.Det, "air_temperature") ?? 0).ToList();
                var noon = g.OrderBy(a => Math.Abs((a.Time - a.Time.Date.AddHours(13)).TotalHours)).First();
                double precip = g.Any(a => a.Precip > 0) ? g.Sum(a => a.Precip) : 0;
                if (precip == 0)
                {
                    // far days only have 6-hour blocks
                    precip = g.Where(a => a.Time.Hour % 6 == 0 || a.Time.Hour % 6 == 1).Sum(a => a.P6);
                }
                var sym = noon.Sym6.Length > 0 ? noon.Sym6 : noon.Sym;
                return new DayForecast { Date = g.Key, Min = temps.Min(), Max = temps.Max(), Icon = ToEmoji(sym.Replace("_night", "_day")), Symbol = sym.Replace("_night", "_day"), Precip = Math.Round(precip, 1) };
            }).ToList();

            // ---- outlook sentence + rain warning ----
            Outlook = BuildOutlook(all.Select(a => (a.Time, D(a.Det, "air_temperature") ?? 0, a.Sym, a.Precip)).ToList(), now);
            PrecipSoon = null;
            if (cur.Precip <= 0.05)
            {
                var next = all.Skip(1).Take(2).FirstOrDefault(a => a.Precip > 0.05);
                if (next.Time != default)
                {
                    PrecipSoon = next.Sym.Contains("snow") || next.Sym.Contains("sleet") ? "Snow" : "Rain";
                    PrecipAt = next.Time;
                }
            }

            // ---- sun ----
            (Sunrise, Sunset) = SunTimes(now.Date, _lat, _lon);

            Updated = DateTime.Now;
        }
        catch (Exception ex)
        {
            Error = ex.Message.Length > 80 ? "Weather unavailable" : ex.Message;
        }
        Changed?.Invoke();
    }

    private static string BuildOutlook(List<(DateTime Time, double Temp, string Sym, double Precip)> s, DateTime now)
    {
        if (s.Count < 3) return "";
        string Kind(string sym) => sym.Contains("snow") ? "Snow" : sym.Contains("sleet") ? "Sleet" : sym.Contains("thunder") ? "Thunderstorm" : "Rain";
        string first;
        if (s[0].Precip > 0.05)
        {
            var end = s.Skip(1).Take(24).FirstOrDefault(x => x.Precip <= 0.05);
            first = end.Time == default ? $"{Kind(s[0].Sym)} all day" : $"{Kind(s[0].Sym)} ends by {end.Time:H:mm}";
        }
        else
        {
            var start = s.Skip(1).Take(12).FirstOrDefault(x => x.Precip > 0.05);
            first = start.Time == default ? "No precipitation in the next hours" : $"{Kind(start.Sym)} from {start.Time:H:mm}";
        }
        string second;
        if (now.Hour >= 14)
        {
            var night = s.Where(x => x.Time > now && x.Time <= now.Date.AddDays(1).AddHours(7)).Select(x => x.Temp).DefaultIfEmpty(s[0].Temp).Min();
            second = $"down to {FormatTemp(night, false)} at night";
        }
        else
        {
            var day = s.Where(x => x.Time.Date == now.Date).Select(x => x.Temp).DefaultIfEmpty(s[0].Temp).Max();
            second = $"up to {FormatTemp(day, false)} today";
        }
        return first + ", " + second;
    }

    /// <summary>Wind chill below 10 °C, otherwise the air temperature.</summary>
    public static double Apparent(double t, double windMs)
    {
        double v = windMs * 3.6;
        if (t <= 10 && v > 4.8)
            return 13.12 + 0.6215 * t - 11.37 * Math.Pow(v, 0.16) + 0.3965 * t * Math.Pow(v, 0.16);
        return t;
    }

    /// <summary>NOAA sunrise/sunset approximation (local time).</summary>
    public static (DateTime?, DateTime?) SunTimes(DateTime date, double lat, double lon)
    {
        try
        {
            int n = date.DayOfYear;
            double gamma = 2 * Math.PI / 365 * (n - 1);
            double eqTime = 229.18 * (0.000075 + 0.001868 * Math.Cos(gamma) - 0.032077 * Math.Sin(gamma)
                            - 0.014615 * Math.Cos(2 * gamma) - 0.040849 * Math.Sin(2 * gamma));
            double decl = 0.006918 - 0.399912 * Math.Cos(gamma) + 0.070257 * Math.Sin(gamma) - 0.006758 * Math.Cos(2 * gamma)
                          + 0.000907 * Math.Sin(2 * gamma) - 0.002697 * Math.Cos(3 * gamma) + 0.00148 * Math.Sin(3 * gamma);
            double latR = lat * Math.PI / 180;
            double cosH = (Math.Cos(90.833 * Math.PI / 180) / (Math.Cos(latR) * Math.Cos(decl))) - Math.Tan(latR) * Math.Tan(decl);
            if (cosH < -1 || cosH > 1) return (null, null);   // polar day/night
            double ha = Math.Acos(cosH) * 180 / Math.PI;
            double rise = 720 - 4 * (lon + ha) - eqTime;    // minutes from UTC midnight
            double set = 720 - 4 * (lon - ha) - eqTime;
            var utc = new DateTime(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Utc);
            return (utc.AddMinutes(rise).ToLocalTime(), utc.AddMinutes(set).ToLocalTime());
        }
        catch { return (null, null); }
    }

    public static string ToEmoji(string sym)
    {
        sym ??= "";
        bool night = sym.EndsWith("_night");
        if (sym.Contains("thunder")) return "⛈";
        if (sym.Contains("snow")) return "❄";
        if (sym.Contains("sleet")) return "🌨";
        if (sym.Contains("rain") || sym.Contains("drizzle")) return "🌧";
        if (sym.Contains("fog")) return "🌫";
        if (sym.StartsWith("clearsky")) return night ? "🌙" : "☀";
        if (sym.StartsWith("fair")) return night ? "🌙" : "🌤";
        if (sym.StartsWith("partlycloudy")) return "⛅";
        if (sym.StartsWith("cloudy")) return "☁";
        return "🌡";
    }

    public static string ToText(string sym)
    {
        sym = (sym ?? "").Split('_')[0];
        return sym switch
        {
            "clearsky" => "Clear",
            "fair" => "Fair",
            "partlycloudy" => "Partly cloudy",
            "cloudy" => "Cloudy",
            "fog" => "Fog",
            "" => "",
            _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
                    sym.Replace("heavy", "heavy ").Replace("light", "light ").Replace("showers", " showers")
                       .Replace("andthunder", " & thunder").Trim())
        };
    }

    public static string FormatTemp(double t, bool fahrenheit)
    {
        var v = Math.Round(fahrenheit ? t * 9 / 5 + 32 : t);
        if (v == 0) v = 0; // no "-0"
        return (v < 0 ? "−" + (-v) : v.ToString(CultureInfo.InvariantCulture)) + "°";
    }

    /// <summary>"Rain from 15:00, down to 2° at night" → in the island's language.</summary>
    public static string LocalizeOutlook(string s)
    {
        if (string.IsNullOrEmpty(s) || Loc.Lang == "en") return s ?? "";
        string Kind(string k) => Loc.T(k);
        var parts = s.Split(", ");
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            Match m;
            if ((m = Regex.Match(p, @"^(Rain|Snow|Sleet|Thunderstorm) all day$")).Success) p = string.Format(Loc.T("{0} all day"), Kind(m.Groups[1].Value));
            else if ((m = Regex.Match(p, @"^(Rain|Snow|Sleet|Thunderstorm) ends by (.+)$")).Success) p = string.Format(Loc.T("{0} ends by {1}"), Kind(m.Groups[1].Value), m.Groups[2].Value);
            else if ((m = Regex.Match(p, @"^(Rain|Snow|Sleet|Thunderstorm) from (.+)$")).Success) p = string.Format(Loc.T("{0} from {1}"), Kind(m.Groups[1].Value), m.Groups[2].Value);
            else if ((m = Regex.Match(p, @"^down to (.+) at night$")).Success) p = string.Format(Loc.T("down to {0} at night"), m.Groups[1].Value);
            else if ((m = Regex.Match(p, @"^up to (.+) today$")).Success) p = string.Format(Loc.T("up to {0} today"), m.Groups[1].Value);
            else p = Loc.T(p);
            parts[i] = p;
        }
        return string.Join(", ", parts);
    }

    public static string Compass(double deg)
    {
        string[] d = { "North", "North-east", "East", "South-east", "South", "South-west", "West", "North-west" };
        return d[(int)Math.Round(((deg % 360) + 360) % 360 / 45) % 8];
    }
}
