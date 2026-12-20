using System.Text.Json.Serialization;
using LightRGB.Effects;

namespace LightRGB.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScheduleActionType
{
    SetEffect,
    SetColor,
    TurnOff
}

public sealed class ScheduleRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Time { get; set; } = "22:00";
    public List<string> Days { get; set; } = [];
    public ScheduleActionType Action { get; set; } = ScheduleActionType.TurnOff;
    public bool AllDevices { get; set; } = true;
    public List<string> TargetDeviceIds { get; set; } = [];
    public string EffectName { get; set; } = "Rainbow Wave";
    public string PrimaryColor { get; set; } = "#009BDE";
    public string SecondaryColor { get; set; } = "#FF2A85";
    public int? Brightness { get; set; }
}

public sealed record ScheduleNextTrigger(string RuleId, string Name, string Time, string DayLabel, int InMinutes, DateTime FireAt);

public sealed record ScheduleStatusSnapshot(string? LastTriggeredRuleId, string? LastTriggeredRuleName, string? LastTriggeredAt, ScheduleNextTrigger? NextTrigger);

public sealed class ScheduleEngine
{
    public static readonly string[] CanonicalDays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    private static readonly Dictionary<string, int> DayLookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sun"] = 0, ["sunday"] = 0, ["0"] = 0,
        ["mon"] = 1, ["monday"] = 1, ["1"] = 1,
        ["tue"] = 2, ["tuesday"] = 2, ["2"] = 2,
        ["wed"] = 3, ["wednesday"] = 3, ["3"] = 3,
        ["thu"] = 4, ["thursday"] = 4, ["4"] = 4,
        ["fri"] = 5, ["friday"] = 5, ["5"] = 5,
        ["sat"] = 6, ["saturday"] = 6, ["6"] = 6
    };

    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private bool _initialized;
    private DateTime _lastEvaluatedAt;
    private string? _lastTriggeredRuleId;
    private string? _lastTriggeredRuleName;
    private string? _lastTriggeredAt;

    public ScheduleEngine(Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.Now);
    }

    public static bool TryParseTime(string? raw, out TimeSpan tod)
    {
        tod = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string[] parts = raw.Trim().Split(':');
        if (parts.Length != 2)
            return false;

        if (!int.TryParse(parts[0], out int hour) || !int.TryParse(parts[1], out int minute))
            return false;

        if (parts[1].Length != 2 || hour < 0 || hour > 23 || minute < 0 || minute > 59)
            return false;

        tod = new TimeSpan(hour, minute, 0);
        return true;
    }

    public static bool TryNormalizeRule(ScheduleRule input, out ScheduleRule normalized, out string error)
    {
        normalized = new ScheduleRule();
        error = "";

        if (input is null)
        {
            error = "Schedule rule is required.";
            return false;
        }

        if (!TryParseTime(input.Time, out var tod))
        {
            error = "Time must be in 24-hour HH:mm format (00:00–23:59).";
            return false;
        }

        string id = string.IsNullOrWhiteSpace(input.Id)
            ? Guid.NewGuid().ToString("N")[..8]
            : input.Id.Trim();

        string name = (input.Name ?? "").Trim();
        if (name.Length > 80)
            name = name[..80];

        var daySet = new HashSet<int>();
        if (input.Days is not null)
        {
            foreach (var rawDay in input.Days)
            {
                if (!string.IsNullOrWhiteSpace(rawDay) && DayLookup.TryGetValue(rawDay.Trim(), out int idx))
                    daySet.Add(idx);
            }
        }

        List<string> days = daySet.Count == 7
            ? []
            : CanonicalDays.Where((_, i) => daySet.Contains(i)).ToList();

        var targets = new List<string>();
        var targetSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (input.TargetDeviceIds is not null)
        {
            foreach (var rawTarget in input.TargetDeviceIds)
            {
                string trimmed = (rawTarget ?? "").Trim();
                if (!string.IsNullOrEmpty(trimmed) && targetSeen.Add(trimmed))
                    targets.Add(trimmed);
            }
        }

        string effectName = CanvasEngine.AvailableEffects.FirstOrDefault(
            e => e.Equals((input.EffectName ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            ?? "Rainbow Wave";

        var (pr, pg, pb) = CanvasEngine.ParseHexColor(input.PrimaryColor);
        var (sr, sg, sb) = CanvasEngine.ParseHexColor(string.IsNullOrWhiteSpace(input.SecondaryColor) ? "#FF2A85" : input.SecondaryColor);

        normalized = new ScheduleRule
        {
            Id = id,
            Name = name,
            Enabled = input.Enabled,
            Time = $"{tod.Hours:D2}:{tod.Minutes:D2}",
            Days = days,
            Action = input.Action,
            AllDevices = input.AllDevices,
            TargetDeviceIds = targets,
            EffectName = effectName,
            PrimaryColor = $"#{pr:X2}{pg:X2}{pb:X2}",
            SecondaryColor = $"#{sr:X2}{sg:X2}{sb:X2}",
            Brightness = input.Brightness.HasValue ? Math.Clamp(input.Brightness.Value, 0, 100) : null
        };
        return true;
    }

    public static bool MatchesDay(ScheduleRule rule, DayOfWeek day)
    {
        if (rule.Days is null || rule.Days.Count == 0)
            return true;

        string dayName = CanonicalDays[(int)day];
        return rule.Days.Any(d => string.Equals(d, dayName, StringComparison.OrdinalIgnoreCase));
    }

    public static string GetDisplayLabel(ScheduleRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Name))
            return rule.Name;

        return rule.Action switch
        {
            ScheduleActionType.TurnOff => "Turn Off",
            ScheduleActionType.SetColor => $"Color {rule.PrimaryColor}",
            ScheduleActionType.SetEffect => rule.EffectName,
            _ => "Schedule"
        };
    }

    public static DateTime? GetMostRecentOccurrence(ScheduleRule rule, DateTime now)
    {
        if (!rule.Enabled || !TryParseTime(rule.Time, out var tod))
            return null;

        DateTime today = now.Date;
        for (int d = 0; d <= 7; d++)
        {
            DateTime candidate = today.AddDays(-d) + tod;
            if (candidate <= now && MatchesDay(rule, candidate.DayOfWeek))
                return candidate;
        }
        return null;
    }

    public static DateTime? GetNextOccurrence(ScheduleRule rule, DateTime now)
    {
        if (!rule.Enabled || !TryParseTime(rule.Time, out var tod))
            return null;

        DateTime today = now.Date;
        for (int d = 0; d <= 7; d++)
        {
            DateTime candidate = today.AddDays(d) + tod;
            if (candidate > now && MatchesDay(rule, candidate.DayOfWeek))
                return candidate;
        }
        return null;
    }

    public static IReadOnlyList<ScheduleRule> ComputeStartupCatchUp(
        IReadOnlyList<ScheduleRule> rules,
        bool schedulesEnabled,
        DateTime now)
    {
        if (!schedulesEnabled || rules.Count == 0)
            return [];

        var occurrences = new List<(ScheduleRule Rule, DateTime OccurredAt, int OriginalIndex)>();
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            var occurred = GetMostRecentOccurrence(r, now);
            if (occurred.HasValue)
                occurrences.Add((r, occurred.Value, i));
        }

        return OrderAndSliceFromLastAllDevices(occurrences);
    }

    public static IReadOnlyList<ScheduleRule> ComputeDueSince(
        IReadOnlyList<ScheduleRule> rules,
        bool schedulesEnabled,
        DateTime previousCheck,
        DateTime now)
    {
        if (!schedulesEnabled || rules.Count == 0 || now <= previousCheck)
            return [];

        var occurrences = new List<(ScheduleRule Rule, DateTime OccurredAt, int OriginalIndex)>();
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            var occurred = GetMostRecentOccurrence(r, now);
            if (occurred.HasValue && occurred.Value > previousCheck && occurred.Value <= now)
                occurrences.Add((r, occurred.Value, i));
        }

        return OrderAndSliceFromLastAllDevices(occurrences);
    }

    public static ScheduleNextTrigger? ComputeNextTrigger(
        IReadOnlyList<ScheduleRule> rules,
        bool schedulesEnabled,
        DateTime now)
    {
        if (!schedulesEnabled || rules.Count == 0)
            return null;

        ScheduleRule? bestRule = null;
        DateTime bestFireAt = default;

        foreach (var r in rules)
        {
            var next = GetNextOccurrence(r, now);
            if (!next.HasValue) continue;

            if (bestRule is null || next.Value < bestFireAt)
            {
                bestRule = r;
                bestFireAt = next.Value;
            }
        }

        if (bestRule is null)
            return null;

        int dayDiff = (bestFireAt.Date - now.Date).Days;
        string dayLabel = dayDiff switch
        {
            0 => "Today",
            1 => "Tomorrow",
            _ => CanonicalDays[(int)bestFireAt.DayOfWeek]
        };

        int inMinutes = Math.Max(1, (int)Math.Ceiling((bestFireAt - now).TotalMinutes));
        return new ScheduleNextTrigger(
            bestRule.Id,
            GetDisplayLabel(bestRule),
            bestRule.Time,
            dayLabel,
            inMinutes,
            bestFireAt);
    }

    private static IReadOnlyList<ScheduleRule> OrderAndSliceFromLastAllDevices(
        List<(ScheduleRule Rule, DateTime OccurredAt, int OriginalIndex)> occurrences)
    {
        if (occurrences.Count == 0)
            return [];

        occurrences.Sort((a, b) =>
        {
            int cmp = a.OccurredAt.CompareTo(b.OccurredAt);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        int startIdx = 0;
        for (int i = occurrences.Count - 1; i >= 0; i--)
        {
            if (occurrences[i].Rule.AllDevices)
            {
                startIdx = i;
                break;
            }
        }

        return occurrences.Skip(startIdx).Select(x => x.Rule).ToList();
    }

    public IReadOnlyList<ScheduleRule> EvaluateStartupCatchUp(AppConfig cfg)
    {
        lock (_lock)
        {
            DateTime now = _clock();
            _initialized = true;
            _lastEvaluatedAt = now;
            return ComputeStartupCatchUp(cfg.Schedules, cfg.SchedulesEnabled, now);
        }
    }

    public IReadOnlyList<ScheduleRule> EvaluateTick(AppConfig cfg)
    {
        lock (_lock)
        {
            DateTime now = _clock();
            if (!_initialized || now < _lastEvaluatedAt)
            {
                _initialized = true;
                _lastEvaluatedAt = now;
                return [];
            }

            var due = ComputeDueSince(cfg.Schedules, cfg.SchedulesEnabled, _lastEvaluatedAt, now);
            _lastEvaluatedAt = now;
            return due;
        }
    }

    public void RecordTriggered(ScheduleRule rule)
    {
        lock (_lock)
        {
            _lastTriggeredRuleId = rule.Id;
            _lastTriggeredRuleName = GetDisplayLabel(rule);
            _lastTriggeredAt = _clock().ToString("HH:mm");
        }
    }

    public ScheduleStatusSnapshot GetStatus(AppConfig cfg)
    {
        lock (_lock)
        {
            var next = ComputeNextTrigger(cfg.Schedules, cfg.SchedulesEnabled, _clock());
            return new ScheduleStatusSnapshot(_lastTriggeredRuleId, _lastTriggeredRuleName, _lastTriggeredAt, next);
        }
    }
}
