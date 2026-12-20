using System.Globalization;
using System.Text.Json;

namespace Pomoshnik;

/// <summary>
/// The in-app weather tool (mcp__pomoshnik__weather): Open-Meteo, free and without a key.
///   1. geocoding-api.open-meteo.com/v1/search?name=&lt;place&gt;&amp;language=mk (a result in North Macedonia is
///      preferred when the name exists in several countries)
///   2. api.open-meteo.com/v1/forecast (current + 7 daily values, timezone of the place)
/// The answer is short Macedonian text with the WMO weather codes already turned into words, the asked-for day
/// first. Each HTTP call has a 5 s timeout. The default place is "city" from profile.json, else Skopje.
/// </summary>
static class Weather
{
    const string DefaultCity = "Скопје";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    static readonly string[] WeekdayNames = { "недела", "понеделник", "вторник", "среда", "четврток", "петок", "сабота" };

    /// <summary>WMO weather interpretation codes (Open-Meteo "weather_code") → a few Macedonian words.</summary>
    public static string Describe(int code) => code switch
    {
        0 => "ведро",
        1 => "претежно ведро",
        2 => "делумно облачно",
        3 => "облачно",
        45 => "магла",
        48 => "магла со мраз",
        51 or 53 => "ситен дожд",
        55 => "густ ситен дожд",
        56 or 57 => "леден ситен дожд",
        61 => "слаб дожд",
        63 => "дожд",
        65 => "силен дожд",
        66 or 67 => "леден дожд",
        71 => "слаб снег",
        73 => "снег",
        75 => "силен снег",
        77 => "снежни зрна",
        80 => "краткотрајни слаби дождови",
        81 => "краткотрајни дождови",
        82 => "силни порои",
        85 => "краткотрајни снежни врнежи",
        86 => "силни снежни врнежи",
        95 => "грмежи",
        96 or 99 => "грмежи со град",
        _ => "непознато време",
    };

    sealed record Place(string Name, string Country, string Region, double Latitude, double Longitude);

    /// <summary>The tool: place (empty = his city, else Skopje) and day (empty, денес, утре, задутре, a weekday,
    /// викенд, or yyyy-MM-dd).</summary>
    public static async Task<McpHttpServer.ToolResult> GetAsync(string place, string day, CancellationToken cancel)
    {
        if (place.Length == 0) place = UserFiles.ProfileField("city") is { Length: > 0 } city ? city : DefaultCity;
        try
        {
            var found = await GeocodeAsync(place, cancel);
            if (found == null)
                return McpHttpServer.ToolResult.Text($"Не го најдов местото „{place}“. Прашај го повторно за името на местото, или пробај со латинично име.", true);
            var forecast = await GetJsonAsync(ForecastUrl(found), cancel);
            return McpHttpServer.ToolResult.Text(Format(found, forecast.RootElement, day));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (cancel.IsCancellationRequested) throw;
            Logger.Warn($"weather failed for '{place}': {ex.GetType().Name}: {ex.Message}");
            return McpHttpServer.ToolResult.Text(
                "Временската прогноза сега не е достапна (Open-Meteo не одговори за 5 секунди или врати грешка). " +
                "Кажи му кратко дека прогнозата сега не може да се провери; можеш еднаш да пробаш со WebSearch.", true);
        }
    }

    /// <summary>
    /// The short spoken answer of a fast weather command (FastCommands), or null when it cannot be given (place not
    /// found, day not in the forecast, Open-Meteo failed): then the question goes to Claude.
    ///   today:    «Во Битола сега е 5 степени, облачно. Денес од 1 до 9 степени.»
    ///   another:  «Утре во Битола: слаб дожд, од 2 до 8 степени. Можност за врнежи 70 проценти.»
    /// The chance of rain is said when it is at least 30 %, and always for «дали ќе врне».
    /// </summary>
    public static async Task<string?> ShortSpokenAsync(string place, string day, bool rainQuestion, CancellationToken cancel)
    {
        if (place.Length == 0) place = UserFiles.ProfileField("city") is { Length: > 0 } city ? city : DefaultCity;
        try
        {
            var found = await GeocodeAsync(place, cancel);
            if (found == null) { Logger.Info($"fast weather: place «{place}» not found"); return null; }
            using var forecast = await GetJsonAsync(ForecastUrl(found), cancel);
            return Short(found, forecast.RootElement, day, rainQuestion);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Logger.Warn($"fast weather failed for '{place}': {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    static string? Short(Place place, JsonElement root, string day, bool rainQuestion)
    {
        var daily = root.GetProperty("daily");
        var dates = daily.GetProperty("time").EnumerateArray().Select(d => DateTime.ParseExact(d.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
        if (dates.Count == 0) return null;
        int index = 0;
        if (day.Length > 0)
        {
            var wanted = WantedDays(day, dates);
            if (wanted.Count != 1) return null;
            index = wanted[0];
        }
        var min = Num(daily, "temperature_2m_min", index);
        var max = Num(daily, "temperature_2m_max", index);
        var range = min is { } lo && max is { } hi ? $"од {Degrees(lo)} до {Degrees(hi)} {DegreeWord(hi)}" : "";
        string line;
        if (index == 0)
        {
            line = root.TryGetProperty("current", out var current) && Num(current, "temperature_2m") is { } now
                ? $"Во {place.Name} сега е {Degrees(now)} {DegreeWord(now)}, {Describe(Int(current, "weather_code"))}."
                : $"Денес во {place.Name}: {Describe(Int(daily, "weather_code", 0))}.";
            if (range.Length > 0) line += $" Денес {range}.";
        }
        else
        {
            var label = index == 1 ? "Утре" : index == 2 && day is "задутре" or "прекутре" ? "Задутре" : "Во " + dates[index].ToString("dddd", Macedonian);
            line = $"{label} во {place.Name}: {Describe(Int(daily, "weather_code", index))}{(range.Length > 0 ? ", " + range : "")}.";
        }
        if (Num(daily, "precipitation_probability_max", index) is { } rain)
        {
            if (rain >= 30) line += $" Можност за врнежи {rain:0} проценти.";
            else if (rainQuestion) line += " Не се очекуваат врнежи.";
        }
        return line;
    }

    /// <summary>A rounded temperature as it is read aloud: «5», «минус 3».</summary>
    static string Degrees(double value)
    {
        var n = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return n < 0 ? $"минус {-n}" : n.ToString(CultureInfo.InvariantCulture);
    }

    static string DegreeWord(double value) => Math.Abs((int)Math.Round(value, MidpointRounding.AwayFromZero)) == 1 ? "степен" : "степени";

    static async Task<Place?> GeocodeAsync(string name, CancellationToken cancel)
    {
        var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(name)}&language=mk&count=5&format=json";
        using var doc = await GetJsonAsync(url, cancel);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return null;
        var list = results.EnumerateArray().ToList();
        var best = list.FirstOrDefault(r => Str(r, "country_code") == "MK");
        if (best.ValueKind == JsonValueKind.Undefined) best = list[0];
        return new Place(Str(best, "name"), Str(best, "country"), Str(best, "admin1"),
                         best.GetProperty("latitude").GetDouble(), best.GetProperty("longitude").GetDouble());
    }

    static string ForecastUrl(Place p) =>
        "https://api.open-meteo.com/v1/forecast" +
        $"?latitude={p.Latitude.ToString("0.####", CultureInfo.InvariantCulture)}&longitude={p.Longitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
        "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max,wind_speed_10m_max" +
        "&current=temperature_2m,weather_code&timezone=auto&forecast_days=7";

    static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancel)
    {
        using var response = await Http.GetAsync(url, cancel);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
    }

    static string Format(Place place, JsonElement root, string day)
    {
        var daily = root.GetProperty("daily");
        var dates = daily.GetProperty("time").EnumerateArray().Select(d => DateTime.ParseExact(d.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
        string Line(int i)
        {
            var label = i switch { 0 => "денес", 1 => "утре", 2 => "задутре", _ => "" };
            var date = dates[i].ToString("dddd, d MMMM", Macedonian);
            var parts = new List<string> { Describe(Int(daily, "weather_code", i)) };
            if (Num(daily, "temperature_2m_min", i) is { } min && Num(daily, "temperature_2m_max", i) is { } max)
                parts.Add($"од {Whole(min)} до {Whole(max)} °C");
            if (Num(daily, "precipitation_probability_max", i) is { } rain) parts.Add($"можност за врнежи {rain:0} %");
            if (Num(daily, "wind_speed_10m_max", i) is { } wind) parts.Add($"ветер до {Whole(wind)} km/h");
            return $"{(label.Length > 0 ? label + ", " : "")}{date}: {string.Join(", ", parts)}.";
        }

        var wanted = WantedDays(day, dates);
        var where = place.Name + (place.Country.Length > 0 && place.Country != "Северна Македонија" ? $", {place.Country}" : "");
        var lines = new List<string> { $"Временска прогноза за {where} (Open-Meteo)." };
        if (root.TryGetProperty("current", out var current) && Num(current, "temperature_2m") is { } now)
            lines.Add($"Сега: {Whole(now)} °C, {Describe(Int(current, "weather_code"))}.");
        if (day.Length > 0 && wanted.Count == 0)
            lines.Add($"Денот „{day}“ не е во прогнозата (таа е за следните 7 дена).");
        if (wanted.Count > 0)
        {
            lines.Add("Бараниот ден: " + string.Join(" ", wanted.Select(Line)));
            lines.Add("Други денови: " + string.Join(" ", Enumerable.Range(0, dates.Count).Where(i => !wanted.Contains(i)).Take(3).Select(Line)));
        }
        else
        {
            lines.AddRange(Enumerable.Range(0, dates.Count).Select(Line));
        }
        lines.Add("Кажи му само она што го праша, со зборови и броеви што се читаат природно.");
        return string.Join("\n", lines);
    }

    /// <summary>Indexes into the forecast days for the day he asked about (empty list = not given or not found).</summary>
    static List<int> WantedDays(string day, List<DateTime> dates)
    {
        var d = day.Trim().ToLowerInvariant();
        if (d.Length == 0 || dates.Count == 0) return new List<int>();
        int? offset = d switch
        {
            "денес" or "сега" or "today" => 0,
            "утре" or "tomorrow" => 1,
            "задутре" or "прекутре" => 2,
            _ => null,
        };
        if (offset is { } o) return o < dates.Count ? new List<int> { o } : new List<int>();
        if (d is "викенд" or "викендот" or "weekend")
            return Enumerable.Range(0, dates.Count).Where(i => dates[i].DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday).Take(2).ToList();
        if (DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return dates.FindIndex(x => x == exact.Date) is var i and >= 0 ? new List<int> { i } : new List<int>();
        var weekday = Array.FindIndex(WeekdayNames, n => d.StartsWith(n, StringComparison.Ordinal) || d.EndsWith(n, StringComparison.Ordinal));
        if (weekday < 0 && Enum.TryParse<DayOfWeek>(d, true, out var english)) weekday = (int)english;
        if (weekday >= 0)
            return dates.FindIndex(x => (int)x.DayOfWeek == weekday) is var w and >= 0 ? new List<int> { w } : new List<int>();
        return new List<int>();
    }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static double? Num(JsonElement e, string name, int? index = null)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (index is { } i) { if (v.ValueKind != JsonValueKind.Array || i >= v.GetArrayLength()) return null; v = v[i]; }
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }

    /// <summary>Rounded to a whole number without "-0".</summary>
    static string Whole(double value) => ((int)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    static int Int(JsonElement e, string name, int? index = null) => (int)(Num(e, name, index) ?? -1);
}
