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
    public string? EndTime { get; set; }
    public List<string> Days { get; set; } = [];
    public ScheduleActionType Action { get; set; } = ScheduleActionType.TurnOff;
    public bool AllDevices { get; set; } = true;
    public List<string> TargetDeviceIds { get; set; } = [];
    public string EffectName { get; set; } = "Rainbow Wave";
    public string PrimaryColor { get; set; } = "#009BDE";
    public string SecondaryColor { get; set; } = "#FF2A85";
    public int? Brightness { get; set; }
}

public sealed class DeviceSavedState
{
    public DeviceRunMode Mode { get; set; } = DeviceRunMode.Animated;
    public string StaticColor { get; set; } = "#009BDE";
    public int Brightness { get; set; } = 100;
    public bool SyncBrightness { get; set; } = true;
}

public sealed class ActiveScheduleWindow
{
    public string RuleId { get; set; } = "";
    public DateTime ActivatedAt { get; set; }
    public DateTime? ScheduledEndAt { get; set; }
    public bool SaveEffect { get; set; }
    public EffectSettings? SavedEffect { get; set; }
    public Dictionary<string, DeviceSavedState> SavedDevices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ScheduleActivation(ScheduleRule Rule, DateTime? ScheduledEndAt);

public sealed record ScheduleEvaluation(
    IReadOnlyList<ScheduleActivation> ToActivate,
    IReadOnlyList<string> ToRestoreRuleIds,
    IReadOnlyList<(string RuleId, DateTime ScheduledEndAt)> EndTimeUpdates);

public sealed record ScheduleNextTrigger(string RuleId, string Name, string Time, string DayLabel, int InMinutes, DateTime FireAt);

public sealed record ScheduleStatusSnapshot(
    string? LastTriggeredRuleId,
    string? LastTriggeredRuleName,
    string? LastTriggeredAt,
    ScheduleNextTrigger? NextTrigger,
    IReadOnlyList<string> ActiveRuleIds);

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

        string? endTime = null;
        if (!string.IsNullOrWhiteSpace(input.EndTime))
        {
            if (!TryParseTime(input.EndTime, out var endTod))
            {
                error = "End time must be in 24-hour HH:mm format (00:00–23:59).";
                return false;
            }
            if (endTod == tod)
            {
                error = "End time must be different from start time.";
                return false;
            }
            endTime = $"{endTod.Hours:D2}:{endTod.Minutes:D2}";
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
            EndTime = endTime,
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

    public static bool HasWindow(ScheduleRule rule) => !string.IsNullOrWhiteSpace(rule.EndTime);

    public static bool TryGetActiveWindow(ScheduleRule rule, DateTime now, out DateTime windowStart, out DateTime windowEnd)
    {
        windowStart = default;
        windowEnd = default;

        if (!rule.Enabled || !HasWindow(rule) || !TryParseTime(rule.Time, out var startTod) || !TryParseTime(rule.EndTime, out var endTod))
            return false;

        if (endTod == startTod)
            return false;

        bool overnight = endTod < startTod;
        for (int d = 0; d <= 1; d++)
        {
            DateTime startDate = now.Date.AddDays(-d);
            if (!MatchesDay(rule, startDate.DayOfWeek))
                continue;

            DateTime start = startDate + startTod;
            DateTime end = (overnight ? startDate.AddDays(1) : startDate) + endTod;
            if (now >= start && now < end)
            {
                windowStart = start;
                windowEnd = end;
                return true;
            }
        }
        return false;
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
        DateTime now,
        IReadOnlyDictionary<string, ActiveScheduleWindow>? activeWindows = null)
    {
        if (!schedulesEnabled || rules.Count == 0)
            return null;

        ScheduleRule? bestRule = null;
        DateTime bestFireAt = default;
        string bestName = "";
        string bestTime = "";

        foreach (var r in rules)
        {
            var next = GetNextOccurrence(r, now);
            if (next.HasValue && (bestRule is null || next.Value < bestFireAt))
            {
                bestRule = r;
                bestFireAt = next.Value;
                bestName = GetDisplayLabel(r);
                bestTime = r.Time;
            }

            if (activeWindows is not null &&
                TryFindActiveWindow(activeWindows, r.Id, out var activeWin) &&
                activeWin.ScheduledEndAt.HasValue &&
                activeWin.ScheduledEndAt.Value > now &&
                HasWindow(r) &&
                (bestRule is null || activeWin.ScheduledEndAt.Value < bestFireAt))
            {
                bestRule = r;
                bestFireAt = activeWin.ScheduledEndAt.Value;
                bestName = $"Restore {GetDisplayLabel(r)}";
                bestTime = r.EndTime!;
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
            bestName,
            bestTime,
            dayLabel,
            inMinutes,
            bestFireAt);
    }

    private static bool TryFindActiveWindow(
        IReadOnlyDictionary<string, ActiveScheduleWindow> activeWindows,
        string ruleId,
        out ActiveScheduleWindow window)
    {
        if (activeWindows.TryGetValue(ruleId, out window!))
            return true;

        foreach (var kv in activeWindows)
        {
            if (string.Equals(kv.Key, ruleId, StringComparison.OrdinalIgnoreCase))
            {
                window = kv.Value;
                return true;
            }
        }

        window = null!;
        return false;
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

    public DateTime Now => _clock();

    public ScheduleEvaluation EvaluateStartup(AppConfig cfg)
    {
        lock (_lock)
        {
            DateTime now = _clock();
            _initialized = true;
            _lastEvaluatedAt = now;

            var toRestore = new List<string>();
            var endUpdates = new List<(string RuleId, DateTime ScheduledEndAt)>();
            var toActivate = new List<ScheduleActivation>();
            var activatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (ruleId, activeWin) in cfg.ActiveScheduleWindows)
            {
                var rule = cfg.Schedules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                if (!cfg.SchedulesEnabled || rule is null || !rule.Enabled || !HasWindow(rule))
                {
                    toRestore.Add(ruleId);
                }
                else if (TryGetActiveWindow(rule, now, out _, out var curEnd))
                {
                    endUpdates.Add((rule.Id, curEnd));
                    toActivate.Add(new ScheduleActivation(rule, curEnd));
                    activatedIds.Add(rule.Id);
                }
                else if (activeWin.ScheduledEndAt.HasValue && now >= activeWin.ScheduledEndAt.Value)
                {
                    toRestore.Add(ruleId);
                }
            }

            if (cfg.SchedulesEnabled)
            {
                var oneWayRules = cfg.Schedules.Where(r => !HasWindow(r)).ToList();
                foreach (var rule in ComputeStartupCatchUp(oneWayRules, true, now))
                {
                    toActivate.Add(new ScheduleActivation(rule, null));
                }

                foreach (var rule in cfg.Schedules)
                {
                    if (!rule.Enabled || !HasWindow(rule) || activatedIds.Contains(rule.Id))
                        continue;

                    if (TryGetActiveWindow(rule, now, out _, out var endAt))
                    {
                        toActivate.Add(new ScheduleActivation(rule, endAt));
                        activatedIds.Add(rule.Id);
                    }
                }
            }

            return new ScheduleEvaluation(toActivate, toRestore, endUpdates);
        }
    }

    public ScheduleEvaluation EvaluateTickActions(AppConfig cfg)
    {
        lock (_lock)
        {
            DateTime now = _clock();
            if (!_initialized || now < _lastEvaluatedAt)
            {
                _initialized = true;
                _lastEvaluatedAt = now;
                return new ScheduleEvaluation([], [], []);
            }

            var toRestore = new List<string>();
            var endUpdates = new List<(string RuleId, DateTime ScheduledEndAt)>();
            var toActivate = new List<ScheduleActivation>();

            foreach (var (ruleId, activeWin) in cfg.ActiveScheduleWindows)
            {
                var rule = cfg.Schedules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                if (!cfg.SchedulesEnabled || rule is null || !rule.Enabled || !HasWindow(rule))
                {
                    toRestore.Add(ruleId);
                }
                else if (activeWin.ScheduledEndAt.HasValue &&
                         now >= activeWin.ScheduledEndAt.Value &&
                         !TryGetActiveWindow(rule, now, out _, out _))
                {
                    toRestore.Add(ruleId);
                }
            }

            if (cfg.SchedulesEnabled)
            {
                var oneWayRules = cfg.Schedules.Where(r => !HasWindow(r)).ToList();
                foreach (var rule in ComputeDueSince(oneWayRules, true, _lastEvaluatedAt, now))
                {
                    toActivate.Add(new ScheduleActivation(rule, null));
                }

                foreach (var rule in cfg.Schedules)
                {
                    if (!rule.Enabled || !HasWindow(rule))
                        continue;

                    if (TryGetActiveWindow(rule, now, out var winStart, out var winEnd) &&
                        winStart > _lastEvaluatedAt && winStart <= now)
                    {
                        if (TryFindActiveWindow(cfg.ActiveScheduleWindows, rule.Id, out var existingWin) &&
                            !existingWin.ScheduledEndAt.HasValue)
                        {
                            endUpdates.Add((rule.Id, winEnd));
                        }
                        else
                        {
                            toActivate.Add(new ScheduleActivation(rule, winEnd));
                        }
                    }
                }
            }

            _lastEvaluatedAt = now;
            return new ScheduleEvaluation(toActivate, toRestore, endUpdates);
        }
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

    public void RecordRestored(ScheduleRule rule)
    {
        lock (_lock)
        {
            _lastTriggeredRuleId = rule.Id;
            _lastTriggeredRuleName = $"Restored {GetDisplayLabel(rule)}";
            _lastTriggeredAt = _clock().ToString("HH:mm");
        }
    }

    public ScheduleStatusSnapshot GetStatus(AppConfig cfg)
    {
        lock (_lock)
        {
            var next = ComputeNextTrigger(cfg.Schedules, cfg.SchedulesEnabled, _clock(), cfg.ActiveScheduleWindows);
            return new ScheduleStatusSnapshot(
                _lastTriggeredRuleId,
                _lastTriggeredRuleName,
                _lastTriggeredAt,
                next,
                cfg.ActiveScheduleWindows.Keys.ToList());
        }
    }
}
