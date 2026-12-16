using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using WindowsDynamicIsland.Models;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Class timetable + deadlines. Sources: items the user adds on the island, plus an optional
/// iCal (.ics) URL (e.g. Google Calendar "Secret address in iCal format" or a school timetable export).
/// </summary>
public sealed class ScheduleService : IDisposable
{
    public sealed record Occurrence(string Key, string Title, string Location, string Kind, DateTime Start, DateTime End, bool FromIcs);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private List<Occurrence> _icsCache = new();
    private DateTime _lastIcsFetchUtc = DateTime.MinValue;
    private string _lastIcsUrl = "";
    private bool _fetching;

    public string LastIcsStatus { get; private set; } = "";

    public event Action? IcsUpdated;

    /// <summary>All occurrences between <paramref name="from"/> and +days, sorted by start.</summary>
    public List<Occurrence> GetUpcoming(IEnumerable<ScheduleItem> items, DateTime from, int days)
    {
        var until = from.Date.AddDays(days + 1);
        var list = new List<Occurrence>();

        foreach (var it in items)
        {
            if (!TryParseTime(it.Start, out var tod)) continue;
            int dur = Math.Max(5, it.DurationMinutes);

            if (it.WeeklyDay is int wd)
            {
                for (var d = from.Date; d < until; d = d.AddDays(1))
                {
                    if ((int)d.DayOfWeek != wd) continue;
                    var s = d + tod;
                    var e = s.AddMinutes(dur);
                    if (e > from) list.Add(new Occurrence($"{it.Id}|{s:yyyyMMddHHmm}", it.Title, it.Location, it.Kind, s, e, false));
                }
            }
            else if (DateTime.TryParseExact(it.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                var s = date + tod;
                var e = s.AddMinutes(it.Kind == "Deadline" ? 1 : dur);
                if (e > from && s < until) list.Add(new Occurrence($"{it.Id}|{s:yyyyMMddHHmm}", it.Title, it.Location, it.Kind, s, e, false));
            }
        }

        foreach (var o in _icsCache)
            if (o.End > from && o.Start < until) list.Add(o);

        list.Sort((a, b) => a.Start.CompareTo(b.Start));
        return list;
    }

    public Occurrence? GetNext(IEnumerable<ScheduleItem> items, DateTime now) =>
        GetUpcoming(items, now, 7).FirstOrDefault(o => o.End > now);

    public static bool TryParseTime(string s, out TimeSpan tod)
    {
        tod = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().Replace('h', ':').Replace('H', ':').Replace('.', ':');
        if (s.EndsWith(':')) s += "00";
        if (!s.Contains(':') && int.TryParse(s, out int hOnly) && hOnly is >= 0 and < 24)
        {
            tod = TimeSpan.FromHours(hOnly);
            return true;
        }
        var parts = s.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m)
            && h is >= 0 and < 24 && m is >= 0 and < 60)
        {
            tod = new TimeSpan(h, m, 0);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Parses the "Ngày" field: T2..T7 / CN (weekly), "hôm nay", "mai", or dd/MM[/yyyy] (one-off).
    /// </summary>
    public static bool TryParseDay(string input, out int? weeklyDay, out DateTime? date)
    {
        weeklyDay = null;
        date = null;
        string s = (input ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0 || s is "hôm nay" or "hom nay" or "nay") { date = DateTime.Today; return true; }
        if (s is "mai" or "ngày mai" or "ngay mai") { date = DateTime.Today.AddDays(1); return true; }
        if (s is "cn" or "chủ nhật" or "chu nhat") { weeklyDay = 0; return true; }
        var t = Regex.Match(s, @"^(?:t|thứ\s*|thu\s*)([2-7])$");
        if (t.Success) { weeklyDay = int.Parse(t.Groups[1].Value) - 1; return true; }

        string[] fmts = { "d/M", "dd/MM", "d/M/yyyy", "dd/MM/yyyy", "d-M", "d-M-yyyy" };
        if (DateTime.TryParseExact(s, fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            if (!s.Contains(DateTime.Today.Year.ToString()) && d.Year == DateTime.Today.Year && d.Date < DateTime.Today.AddDays(-1))
                d = d.AddYears(1);
            date = d.Date;
            return true;
        }
        return false;
    }

    // ==================== iCal (.ics) import ====================

    public void RefreshIcsIfNeeded(string url, bool force = false)
    {
        url = (url ?? "").Trim();
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
        if (url.Length == 0)
        {
            if (_icsCache.Count > 0) { _icsCache = new(); IcsUpdated?.Invoke(); }
            LastIcsStatus = "";
            _lastIcsUrl = "";
            return;
        }
        if (_fetching) return;
        if (!force && url == _lastIcsUrl && (DateTime.UtcNow - _lastIcsFetchUtc).TotalMinutes < 30) return;

        _fetching = true;
        _lastIcsUrl = url;
        _lastIcsFetchUtc = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                string text = await _http.GetStringAsync(url);
                var parsed = ParseIcs(text, DateTime.Now.AddDays(-1), DateTime.Now.AddDays(14));
                _icsCache = parsed;
                LastIcsStatus = $"Đã đồng bộ {parsed.Count} sự kiện ({DateTime.Now:HH:mm})";
            }
            catch (Exception ex)
            {
                LastIcsStatus = "Không tải được lịch iCal: " + ex.Message;
            }
            finally
            {
                _fetching = false;
                IcsUpdated?.Invoke();
            }
        });
    }

    public static List<Occurrence> ParseIcs(string ics, DateTime windowStart, DateTime windowEnd)
    {
        var result = new List<Occurrence>();
        // Unfold folded lines (RFC 5545: CRLF followed by space/tab continues previous line)
        string unfolded = Regex.Replace(ics.Replace("\r\n", "\n"), @"\n[ \t]", "");
        var lines = unfolded.Split('\n');

        Dictionary<string, string>? ev = null;
        var exdates = new List<DateTime>();
        foreach (var raw in lines)
        {
            string line = raw.TrimEnd('\r');
            if (line == "BEGIN:VEVENT") { ev = new(StringComparer.OrdinalIgnoreCase); exdates.Clear(); continue; }
            if (line == "END:VEVENT")
            {
                if (ev != null) ExpandEvent(ev, exdates, windowStart, windowEnd, result);
                ev = null;
                continue;
            }
            if (ev == null) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string left = line[..colon];
            string value = line[(colon + 1)..];
            string name = left.Split(';')[0].ToUpperInvariant();
            if (name == "EXDATE")
            {
                foreach (var v in value.Split(','))
                    if (TryParseIcsDate(left, v, out var exd, out _)) exdates.Add(exd);
                continue;
            }
            if (!ev.ContainsKey(name)) ev[name] = left + "\u0001" + value;
        }

        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return result;
    }

    private static void ExpandEvent(Dictionary<string, string> ev, List<DateTime> exdates, DateTime ws, DateTime we, List<Occurrence> output)
    {
        if (!ev.TryGetValue("DTSTART", out var dtsRaw)) return;
        var dtsParts = dtsRaw.Split('\u0001');
        if (!TryParseIcsDate(dtsParts[0], dtsParts[1], out var start, out bool allDay)) return;

        DateTime end = allDay ? start.AddDays(1) : start.AddHours(1);
        if (ev.TryGetValue("DTEND", out var dteRaw))
        {
            var p = dteRaw.Split('\u0001');
            if (TryParseIcsDate(p[0], p[1], out var e2, out _)) end = e2;
        }
        var duration = end - start;
        string title = Unescape(Val(ev, "SUMMARY"));
        string loc = Unescape(Val(ev, "LOCATION"));
        string uid = Val(ev, "UID");
        if (title.Length == 0) title = "(Không tiêu đề)";
        string kind = allDay ? "Deadline" : "Class";

        string rrule = Val(ev, "RRULE");
        if (rrule.Length == 0)
        {
            if (end > ws && start < we)
                output.Add(new Occurrence($"ics|{uid}|{start:yyyyMMddHHmm}", title, loc, kind, start, end, true));
            return;
        }

        var rr = rrule.Split(';').Select(x => x.Split('=')).Where(x => x.Length == 2)
            .ToDictionary(x => x[0].ToUpperInvariant(), x => x[1], StringComparer.OrdinalIgnoreCase);
        string freq = rr.GetValueOrDefault("FREQ", "");
        int interval = int.TryParse(rr.GetValueOrDefault("INTERVAL", "1"), out int iv) ? Math.Max(1, iv) : 1;
        DateTime until = DateTime.MaxValue;
        if (rr.TryGetValue("UNTIL", out var u) && TryParseIcsDate("UNTIL", u, out var ud, out _)) until = ud;
        int count = int.TryParse(rr.GetValueOrDefault("COUNT", "0"), out int c) ? c : 0;

        var byDays = new HashSet<DayOfWeek>();
        if (rr.TryGetValue("BYDAY", out var bd))
        {
            foreach (var tok in bd.Split(','))
            {
                string t = Regex.Replace(tok, @"^[+-]?\d+", "").ToUpperInvariant();
                DayOfWeek? dow = t switch
                {
                    "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday,
                    "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday,
                    "SA" => DayOfWeek.Saturday, _ => null
                };
                if (dow != null) byDays.Add(dow.Value);
            }
        }

        int produced = 0;
        DateTime limit = we < until ? we : until;
        for (var day = start.Date; day <= limit.Date && day <= start.Date.AddYears(3); day = day.AddDays(1))
        {
            bool hit = freq switch
            {
                "DAILY" => ((day - start.Date).Days % interval) == 0,
                "WEEKLY" => (byDays.Count == 0 ? day.DayOfWeek == start.DayOfWeek : byDays.Contains(day.DayOfWeek))
                            && (((day - start.Date).Days / 7) % interval) == 0,
                "MONTHLY" => day.Day == start.Day,
                "YEARLY" => day.Day == start.Day && day.Month == start.Month,
                _ => day == start.Date
            };
            if (!hit) continue;
            var s = day + start.TimeOfDay;
            if (s < start || s > until) continue;
            produced++;
            if (count > 0 && produced > count) break;
            if (exdates.Any(x => Math.Abs((x - s).TotalMinutes) < 1)) continue;
            var e = s + duration;
            if (e > ws && s < we)
                output.Add(new Occurrence($"ics|{uid}|{s:yyyyMMddHHmm}", title, loc, kind, s, e, true));
        }
    }

    private static string Val(Dictionary<string, string> ev, string key) =>
        ev.TryGetValue(key, out var v) ? v.Split('\u0001').Last().Trim() : "";

    private static string Unescape(string s) =>
        s.Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();

    private static bool TryParseIcsDate(string left, string value, out DateTime local, out bool allDay)
    {
        local = default;
        allDay = false;
        value = value.Trim();
        if (left.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) && !left.Contains("DATE-TIME", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(value, @"^\d{8}$"))
        {
            if (DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                local = d;
                allDay = true;
                return true;
            }
            return false;
        }

        bool utc = value.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
        string v = value.TrimEnd('Z', 'z');
        if (!DateTime.TryParseExact(v, new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return false;

        if (utc)
        {
            local = DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime();
            return true;
        }

        var tzMatch = Regex.Match(left, @"TZID=([^;:]+)", RegexOptions.IgnoreCase);
        if (tzMatch.Success)
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(tzMatch.Groups[1].Value.Trim('"'));
                local = TimeZoneInfo.ConvertTime(dt, tz, TimeZoneInfo.Local);
                return true;
            }
            catch { }
        }
        local = dt; // floating time = local
        return true;
    }

    public void Dispose() => _http.Dispose();
}
