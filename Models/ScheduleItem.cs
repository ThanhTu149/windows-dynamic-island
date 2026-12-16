namespace WindowsDynamicIsland.Models;

/// <summary>
/// A class session (weekly recurring) or a one-off deadline/event.
/// </summary>
public sealed class ScheduleItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Location { get; set; } = "";

    /// <summary>"Class" or "Deadline".</summary>
    public string Kind { get; set; } = "Class";

    /// <summary>0=Sunday..6=Saturday for weekly items; null for one-off items.</summary>
    public int? WeeklyDay { get; set; }

    /// <summary>Date for one-off items (yyyy-MM-dd); ignored when WeeklyDay is set.</summary>
    public string? Date { get; set; }

    /// <summary>Start time "HH:mm".</summary>
    public string Start { get; set; } = "07:00";

    /// <summary>Optional duration in minutes (classes default 90).</summary>
    public int DurationMinutes { get; set; } = 90;
}
