using System.Globalization;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>When a scheduled task runs by itself, as settings that can be changed by name.</summary>
public sealed class TaskSettings
{
    /// <summary>One line per trigger, as written by <see cref="TaskSchedule"/>. Empty means it never runs by itself.</summary>
    public string[] Schedule { get; set; } = Array.Empty<string>();
}

/// <summary>Turns Jellyfin's task triggers into short lines such as "daily 03:00", and back, without losing anything.</summary>
public static partial class TaskSchedule
{
    public const string Forms = "\"daily 03:00\", \"weekly sunday 03:00\", \"every 6 hours\", \"every 30 minutes\" or \"at startup\", with \", at most 4 hours\" after it to limit how long it runs. Times are the server's local time. [] = never by itself.";

    private static readonly (string Name, long Ticks)[] Units =
    {
        ("day", TimeSpan.TicksPerDay), ("hour", TimeSpan.TicksPerHour), ("minute", TimeSpan.TicksPerMinute), ("second", TimeSpan.TicksPerSecond), ("tick", 1),
    };

    public static string Write(TaskTriggerInfo t)
    {
        var text = t.Type switch
        {
            TaskTriggerInfoType.DailyTrigger => "daily " + Time(t.TimeOfDayTicks ?? 0),
            TaskTriggerInfoType.WeeklyTrigger => $"weekly {(t.DayOfWeek ?? DayOfWeek.Sunday).ToString().ToLowerInvariant()} {Time(t.TimeOfDayTicks ?? 0)}",
            TaskTriggerInfoType.IntervalTrigger => "every " + Length(t.IntervalTicks ?? 0),
            _ => "at startup",
        };
        return t.MaxRuntimeTicks is > 0 ? text + ", at most " + Length(t.MaxRuntimeTicks.Value) : text;
    }

    /// <summary>Null when it isn't one of the known forms.</summary>
    public static TaskTriggerInfo? Read(string text)
    {
        var m = Line().Match(text.Trim());
        if (!m.Success)
        {
            return null;
        }

        var t = new TaskTriggerInfo();
        if (m.Groups["limit"].Success)
        {
            t.MaxRuntimeTicks = Ticks(m.Groups["limit"].Value, m.Groups["limitunit"].Value);
            if (t.MaxRuntimeTicks is not > 0)
            {
                return null;
            }
        }

        if (m.Groups["time"].Success)
        {
            if (!TimeSpan.TryParse(m.Groups["time"].Value, CultureInfo.InvariantCulture, out var time) || time >= TimeSpan.FromDays(1))
            {
                return null;
            }

            t.TimeOfDayTicks = time.Ticks;
            t.Type = m.Groups["day"].Success ? TaskTriggerInfoType.WeeklyTrigger : TaskTriggerInfoType.DailyTrigger;
            t.DayOfWeek = m.Groups["day"].Success ? Enum.Parse<DayOfWeek>(m.Groups["day"].Value, true) : null;
        }
        else if (m.Groups["every"].Success)
        {
            t.Type = TaskTriggerInfoType.IntervalTrigger;
            t.IntervalTicks = Ticks(m.Groups["every"].Value, m.Groups["unit"].Value);
            if (t.IntervalTicks is not > 0)
            {
                return null;
            }
        }
        else
        {
            t.Type = TaskTriggerInfoType.StartupTrigger;
        }

        return t;
    }

    private static string Time(long ticks)
    {
        var t = TimeSpan.FromTicks(ticks);
        return t.ToString(t.Ticks % TimeSpan.TicksPerMinute == 0 ? @"hh\:mm" : t.Ticks % TimeSpan.TicksPerSecond == 0 ? @"hh\:mm\:ss" : @"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture);
    }

    private static string Length(long ticks)
    {
        var (name, size) = Units.First(u => ticks % u.Ticks == 0 && (ticks >= u.Ticks || u.Ticks == 1));
        var n = ticks / size;
        return string.Create(CultureInfo.InvariantCulture, $"{n} {name}{(n == 1 ? string.Empty : "s")}");
    }

    private static long? Ticks(string number, string unit)
    {
        var size = Units.First(u => unit.StartsWith(u.Name, StringComparison.OrdinalIgnoreCase)).Ticks;
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= long.MaxValue / size ? n * size : null;
    }

    [GeneratedRegex(@"^(?:daily (?<time>\d{1,2}:\d\d(?::\d\d(?:\.\d{1,7})?)?)|weekly (?<day>sunday|monday|tuesday|wednesday|thursday|friday|saturday) (?<time>\d{1,2}:\d\d(?::\d\d(?:\.\d{1,7})?)?)|every (?<every>\d{1,18}) (?<unit>day|hour|minute|second|tick)s?|at startup)(?:, at most (?<limit>\d{1,18}) (?<limitunit>day|hour|minute|second|tick)s?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Line();
}
