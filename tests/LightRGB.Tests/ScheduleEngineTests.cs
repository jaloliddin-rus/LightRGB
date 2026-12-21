using LightRGB.Core;
using LightRGB.Effects;
using LightRGB.Extraction;
using LightRGB.Hardware;
using Xunit;

namespace LightRGB.Tests;

public sealed class ScheduleEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lightrgb_sched_{Guid.NewGuid():N}");

    [Fact]
    public void TryNormalizeRule_ValidatesTimeDaysColorsAndBrightness()
    {
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "25:00" }, out _, out _));
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "12:60" }, out _, out _));
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "9:5" }, out _, out _));
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "" }, out _, out _));

        Assert.True(ScheduleEngine.TryNormalizeRule(new ScheduleRule
        {
            Name = "  Morning Blue  ",
            Time = "8:05",
            Days = ["friday", "Mon", "1", "mon"],
            Action = ScheduleActionType.SetColor,
            PrimaryColor = "#009bde",
            SecondaryColor = "#ff2a85",
            Brightness = 140,
            TargetDeviceIds = ["dev1", "DEV1", " dev2 "]
        }, out var normalized, out string err), err);

        Assert.False(string.IsNullOrWhiteSpace(normalized.Id));
        Assert.Equal("Morning Blue", normalized.Name);
        Assert.Equal("08:05", normalized.Time);
        Assert.Equal(["Mon", "Fri"], normalized.Days);
        Assert.Equal("#009BDE", normalized.PrimaryColor);
        Assert.Equal("#FF2A85", normalized.SecondaryColor);
        Assert.Equal(100, normalized.Brightness);
        Assert.Equal(["dev1", "dev2"], normalized.TargetDeviceIds);

        Assert.True(ScheduleEngine.TryNormalizeRule(new ScheduleRule
        {
            Time = "22:00",
            Days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"],
            Brightness = -15
        }, out var allDays, out _));
        Assert.Empty(allDays.Days);
        Assert.Equal(0, allDays.Brightness);
    }

    [Fact]
    public void ComputeStartupCatchUp_HandlesMidnightWrapDaysAndMixedTargets()
    {
        var rules = new List<ScheduleRule>
        {
            new() { Id = "off", Name = "Night Off", Time = "23:00", AllDevices = true, Action = ScheduleActionType.TurnOff, Enabled = true },
            new() { Id = "on", Name = "Morning Color", Time = "08:00", AllDevices = true, Action = ScheduleActionType.SetColor, PrimaryColor = "#00FF00", Enabled = true },
            new() { Id = "kb", Name = "KB Override", Time = "09:00", AllDevices = false, TargetDeviceIds = ["KB:1"], Action = ScheduleActionType.SetColor, PrimaryColor = "#FF0000", Enabled = true },
            new() { Id = "sun", Name = "Sunday Only", Time = "09:30", Days = ["Sun"], AllDevices = true, Action = ScheduleActionType.TurnOff, Enabled = true }
        };

        // Tuesday 02:00 -> latest AllDevices rule is Monday 23:00 Off
        var at2Am = ScheduleEngine.ComputeStartupCatchUp(rules, true, new DateTime(2026, 12, 22, 2, 0, 0));
        Assert.Single(at2Am);
        Assert.Equal("off", at2Am[0].Id);

        // Tuesday 10:00 -> latest AllDevices rule is Tuesday 08:00, followed by Tuesday 09:00 KB override (Sunday 09:30 excluded)
        var at10Am = ScheduleEngine.ComputeStartupCatchUp(rules, true, new DateTime(2026, 12, 22, 10, 0, 0));
        Assert.Equal(["on", "kb"], at10Am.Select(r => r.Id));

        // Disabled globally -> empty
        Assert.Empty(ScheduleEngine.ComputeStartupCatchUp(rules, false, new DateTime(2026, 12, 22, 10, 0, 0)));
    }

    [Fact]
    public void EvaluateTick_FiresOncePerCrossingHandlesWakeGapAndBackwardClock()
    {
        DateTime now = new(2026, 12, 22, 21, 59, 50);
        var engine = new ScheduleEngine(() => now);
        var cfg = new AppConfig
        {
            SchedulesEnabled = true,
            Schedules =
            [
                new ScheduleRule { Id = "s1", Time = "22:00", AllDevices = true, Action = ScheduleActionType.TurnOff, Enabled = true },
                new ScheduleRule { Id = "s2", Time = "23:30", AllDevices = false, TargetDeviceIds = ["KB:1"], Action = ScheduleActionType.SetColor, Enabled = true }
            ]
        };

        // Startup at 21:59:50 initializes state
        _ = engine.EvaluateStartupCatchUp(cfg);

        // Cross 22:00 -> fires s1 once
        now = new DateTime(2026, 12, 22, 22, 0, 2);
        var tick1 = engine.EvaluateTick(cfg);
        Assert.Equal(["s1"], tick1.Select(r => r.Id));

        // Re-tick inside same minute -> no duplicate
        now = new DateTime(2026, 12, 22, 22, 0, 30);
        Assert.Empty(engine.EvaluateTick(cfg));

        // Simulate sleep/wake gap jumping past 23:30
        now = new DateTime(2026, 12, 23, 0, 15, 0);
        var wakeTick = engine.EvaluateTick(cfg);
        Assert.Equal(["s2"], wakeTick.Select(r => r.Id));

        // Backward clock jump -> resets cleanly without firing
        now = new DateTime(2026, 12, 22, 21, 0, 0);
        Assert.Empty(engine.EvaluateTick(cfg));
    }

    [Fact]
    public void ComputeNextTrigger_HandlesTodayTomorrowFutureWeekdayAndDisabled()
    {
        var rules = new List<ScheduleRule>
        {
            new() { Id = "night", Name = "Night Off", Time = "23:00", Enabled = true },
            new() { Id = "fri", Name = "Friday Glow", Time = "18:00", Days = ["Fri"], Enabled = true }
        };

        // Tuesday 2026-12-22 22:30 -> Today 23:00 (30 min)
        var n1 = ScheduleEngine.ComputeNextTrigger(rules, true, new DateTime(2026, 12, 22, 22, 30, 0));
        Assert.NotNull(n1);
        Assert.Equal("night", n1.RuleId);
        Assert.Equal("Today", n1.DayLabel);
        Assert.Equal(30, n1.InMinutes);

        // Tuesday 2026-12-22 23:10 -> Tomorrow 23:00
        var n2 = ScheduleEngine.ComputeNextTrigger(rules, true, new DateTime(2026, 12, 22, 23, 10, 0));
        Assert.NotNull(n2);
        Assert.Equal("Tomorrow", n2.DayLabel);

        // Only Friday rule, checked on Tuesday -> "Fri"
        var n3 = ScheduleEngine.ComputeNextTrigger([rules[1]], true, new DateTime(2026, 12, 22, 10, 0, 0));
        Assert.NotNull(n3);
        Assert.Equal("Fri", n3.DayLabel);

        Assert.Null(ScheduleEngine.ComputeNextTrigger(rules, false, new DateTime(2026, 12, 22, 10, 0, 0)));
    }

    [Fact]
    public void DeviceManager_AppliesScheduleRulesWithoutAffectingUntargetedSyncedDevices()
    {
        Directory.CreateDirectory(_tempDir);
        using var config = new ConfigStore(_tempDir);
        config.UpdateEffect(new EffectSettings { EffectName = "Solid Color", Brightness = 80, PrimaryColor = "#112233" });
        config.UpdateDevice("MOBO:1", d => { d.DisplayName = "Motherboard"; d.Mode = DeviceRunMode.Off; d.SyncBrightness = true; d.Brightness = 80; });
        config.UpdateDevice("KB:1", d => { d.DisplayName = "Keyboard"; d.Mode = DeviceRunMode.Static; d.StaticColor = "#001122"; d.SyncBrightness = true; d.Brightness = 80; });
        config.UpdateDevice("RAM:1", d => { d.DisplayName = "RAM"; d.Mode = DeviceRunMode.Static; d.StaticColor = "#003344"; d.SyncBrightness = true; d.Brightness = 80; });

        var canvas = new CanvasEngine();
        var sysInfo = new SystemInfoProvider();
        var index = new PluginIndexDocument();

        DateTime fakeNow = new(2026, 12, 22, 10, 0, 0);
        using var manager = new DeviceManager(_tempDir, config, canvas, sysInfo, index, clock: () => fakeNow);

        // Specific SetColor with explicit brightness updates KB only and unsyncs it so MOBO/RAM stay at global 80%
        manager.ApplyScheduleRule(new ScheduleRule
        {
            Id = "kb-red",
            Name = "KB Red",
            Time = "09:00",
            AllDevices = false,
            TargetDeviceIds = ["KB:1"],
            Action = ScheduleActionType.SetColor,
            PrimaryColor = "#FF0000",
            Brightness = 35
        });

        var snap1 = config.GetSnapshot();
        Assert.Equal(80, snap1.Effect.Brightness);
        Assert.Equal(DeviceRunMode.Off, snap1.Devices["MOBO:1"].Mode);
        Assert.True(snap1.Devices["MOBO:1"].SyncBrightness);
        Assert.Equal(DeviceRunMode.Static, snap1.Devices["KB:1"].Mode);
        Assert.Equal("#FF0000", snap1.Devices["KB:1"].StaticColor);
        Assert.Equal(35, snap1.Devices["KB:1"].Brightness);
        Assert.False(snap1.Devices["KB:1"].SyncBrightness);
        Assert.Equal(DeviceRunMode.Static, snap1.Devices["RAM:1"].Mode);
        Assert.True(snap1.Devices["RAM:1"].SyncBrightness);

        // Specific SetColor with null brightness preserves device brightness
        manager.ApplyScheduleRule(new ScheduleRule
        {
            Id = "kb-green",
            Time = "09:15",
            AllDevices = false,
            TargetDeviceIds = ["KB:1"],
            Action = ScheduleActionType.SetColor,
            PrimaryColor = "#00FF00",
            Brightness = null
        });
        Assert.Equal(35, config.GetSnapshot().Devices["KB:1"].Brightness);
        Assert.Equal("#00FF00", config.GetSnapshot().Devices["KB:1"].StaticColor);

        // Specific TurnOff turns off RAM only
        manager.ApplyScheduleRule(new ScheduleRule
        {
            Id = "ram-off",
            Time = "09:30",
            AllDevices = false,
            TargetDeviceIds = ["RAM:1"],
            Action = ScheduleActionType.TurnOff
        });
        Assert.Equal(DeviceRunMode.Off, config.GetSnapshot().Devices["RAM:1"].Mode);
        Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["KB:1"].Mode);

        // Specific SetEffect switches KB to Animated and updates canvas effect
        manager.ApplyScheduleRule(new ScheduleRule
        {
            Id = "kb-fx",
            Time = "09:45",
            AllDevices = false,
            TargetDeviceIds = ["KB:1"],
            Action = ScheduleActionType.SetEffect,
            EffectName = "Neon Shift",
            PrimaryColor = "#123456",
            SecondaryColor = "#654321",
            Brightness = 50
        });

        var snapFx = config.GetSnapshot();
        Assert.Equal("Neon Shift", manager.Canvas.GetSettingsSnapshot().EffectName);
        Assert.Equal("#123456", manager.Canvas.GetSettingsSnapshot().PrimaryColor);
        Assert.Equal("#654321", manager.Canvas.GetSettingsSnapshot().SecondaryColor);
        Assert.Equal(80, snapFx.Effect.Brightness); // global brightness untouched for targeted rule
        Assert.Equal(DeviceRunMode.Animated, snapFx.Devices["KB:1"].Mode);
        Assert.Equal(50, snapFx.Devices["KB:1"].Brightness);
        Assert.False(snapFx.Devices["KB:1"].SyncBrightness);
        Assert.Equal(DeviceRunMode.Off, snapFx.Devices["MOBO:1"].Mode);
    }

    [Fact]
    public void EndTime_ValidatesAndMatchesSameDayOvernightAndWeekdayWindows()
    {
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "23:00", EndTime = "23:00" }, out _, out _));
        Assert.False(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "23:00", EndTime = "25:00" }, out _, out _));
        Assert.True(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "23:00", EndTime = "" }, out var oneWay, out _));
        Assert.Null(oneWay.EndTime);

        Assert.True(ScheduleEngine.TryNormalizeRule(new ScheduleRule { Time = "23:00", EndTime = "8:05" }, out var night, out string err), err);
        Assert.Equal("08:05", night.EndTime);

        // Overnight every day: 23:00 -> 08:05
        Assert.True(ScheduleEngine.TryGetActiveWindow(night, new DateTime(2026, 12, 22, 23, 0, 0), out var s1, out var e1));
        Assert.Equal(new DateTime(2026, 12, 22, 23, 0, 0), s1);
        Assert.Equal(new DateTime(2026, 12, 23, 8, 5, 0), e1);
        Assert.True(ScheduleEngine.TryGetActiveWindow(night, new DateTime(2026, 12, 23, 2, 15, 0), out _, out _));
        Assert.False(ScheduleEngine.TryGetActiveWindow(night, new DateTime(2026, 12, 23, 8, 5, 0), out _, out _));
        Assert.False(ScheduleEngine.TryGetActiveWindow(night, new DateTime(2026, 12, 22, 14, 0, 0), out _, out _));

        // Same-day window: 09:00 -> 17:00
        var work = new ScheduleRule { Time = "09:00", EndTime = "17:00", Enabled = true };
        Assert.True(ScheduleEngine.TryGetActiveWindow(work, new DateTime(2026, 12, 22, 12, 0, 0), out _, out _));
        Assert.False(ScheduleEngine.TryGetActiveWindow(work, new DateTime(2026, 12, 22, 17, 0, 0), out _, out _));

        // Weekday-only overnight: Friday 2026-12-25 23:00 ends Saturday 2026-12-26 08:00
        var friNight = new ScheduleRule { Time = "23:00", EndTime = "08:00", Days = ["Fri"], Enabled = true };
        Assert.True(ScheduleEngine.TryGetActiveWindow(friNight, new DateTime(2026, 12, 26, 3, 0, 0), out var fs, out var fe));
        Assert.Equal(new DateTime(2026, 12, 25, 23, 0, 0), fs);
        Assert.Equal(new DateTime(2026, 12, 26, 8, 0, 0), fe);
        Assert.False(ScheduleEngine.TryGetActiveWindow(friNight, new DateTime(2026, 12, 27, 3, 0, 0), out _, out _));
    }

    [Fact]
    public void WindowLifecycle_SavesRestoresSurvivesRebootAndRespectsManualOverrides()
    {
        Directory.CreateDirectory(_tempDir);
        DateTime now = new(2026, 12, 22, 22, 55, 0);

        using (var config = new ConfigStore(_tempDir))
        {
            config.UpdateDevice("MOBO:1", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#00ffff"; d.Brightness = 15; d.SyncBrightness = false; });
            config.UpdateDevice("GPU:1", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#009bff"; d.Brightness = 100; d.SyncBrightness = false; });
            config.UpdateDevice("RAM:1", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#00beff"; d.Brightness = 100; d.SyncBrightness = false; });
            config.UpdateDevice("KB:1", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#0073ff"; d.Brightness = 100; d.SyncBrightness = false; });

            var manager = new DeviceManager(_tempDir, config, new CanvasEngine(), new SystemInfoProvider(), new PluginIndexDocument(), clock: () => now);
            manager.UpsertSchedule(new ScheduleRule
            {
                Id = "night",
                Name = "Night Time",
                Time = "23:00",
                EndTime = "08:00",
                AllDevices = false,
                TargetDeviceIds = ["MOBO:1", "GPU:1", "RAM:1"],
                Action = ScheduleActionType.TurnOff,
                Enabled = true
            });

            manager.RunScheduleStartup();
            Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["MOBO:1"].Mode);

            // Cross 23:00 -> snapshot saved, targeted devices turn Off, keyboard stays on
            now = new DateTime(2026, 12, 22, 23, 0, 5);
            manager.RunScheduleTick();
            var afterStart = config.GetSnapshot();
            Assert.Equal(DeviceRunMode.Off, afterStart.Devices["MOBO:1"].Mode);
            Assert.Equal(DeviceRunMode.Off, afterStart.Devices["GPU:1"].Mode);
            Assert.Equal(DeviceRunMode.Off, afterStart.Devices["RAM:1"].Mode);
            Assert.Equal(DeviceRunMode.Static, afterStart.Devices["KB:1"].Mode);
            Assert.True(afterStart.ActiveScheduleWindows.ContainsKey("night"));
            Assert.Equal(15, afterStart.ActiveScheduleWindows["night"].SavedDevices["MOBO:1"].Brightness);
            config.Flush();
            manager.Dispose();
        }

        // Reboot inside window at 01:30 -> must preserve original pre-window snapshot
        now = new DateTime(2026, 12, 23, 1, 30, 0);
        using (var config = new ConfigStore(_tempDir))
        {
            using var manager = new DeviceManager(_tempDir, config, new CanvasEngine(), new SystemInfoProvider(), new PluginIndexDocument(), clock: () => now);
            manager.RunScheduleStartup();
            var mid = config.GetSnapshot();
            Assert.Equal(DeviceRunMode.Off, mid.Devices["MOBO:1"].Mode);
            Assert.Equal(15, mid.ActiveScheduleWindows["night"].SavedDevices["MOBO:1"].Brightness);
            Assert.Equal("#009bff", mid.ActiveScheduleWindows["night"].SavedDevices["GPU:1"].StaticColor);
            config.Flush();
        }

        // Reboot at 09:00 (after 08:00) -> restores exact per-device settings and clears active window
        now = new DateTime(2026, 12, 23, 9, 0, 0);
        using (var config = new ConfigStore(_tempDir))
        {
            using var manager = new DeviceManager(_tempDir, config, new CanvasEngine(), new SystemInfoProvider(), new PluginIndexDocument(), clock: () => now);
            manager.RunScheduleStartup();
            var morning = config.GetSnapshot();
            Assert.Empty(morning.ActiveScheduleWindows);
            Assert.Equal(DeviceRunMode.Static, morning.Devices["MOBO:1"].Mode);
            Assert.Equal("#00ffff", morning.Devices["MOBO:1"].StaticColor);
            Assert.Equal(15, morning.Devices["MOBO:1"].Brightness);
            Assert.Equal(DeviceRunMode.Static, morning.Devices["GPU:1"].Mode);
            Assert.Equal("#009bff", morning.Devices["GPU:1"].StaticColor);
            Assert.Equal(DeviceRunMode.Static, morning.Devices["RAM:1"].Mode);
            Assert.Equal("#00beff", morning.Devices["RAM:1"].StaticColor);
            config.Flush();
        }

        // Reboot at 10:00 with no active window -> does NOT re-apply last night's 23:00 rule
        now = new DateTime(2026, 12, 23, 10, 0, 0);
        using (var config = new ConfigStore(_tempDir))
        {
            using var manager = new DeviceManager(_tempDir, config, new CanvasEngine(), new SystemInfoProvider(), new PluginIndexDocument(), clock: () => now);
            manager.RunScheduleStartup();
            Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["MOBO:1"].Mode);
            Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["GPU:1"].Mode);

            // Next night at 23:00 triggers again; manual GPU edit at 23:30 skips GPU restore at 08:00
            now = new DateTime(2026, 12, 23, 23, 0, 2);
            manager.RunScheduleTick();
            Assert.Equal(DeviceRunMode.Off, config.GetSnapshot().Devices["GPU:1"].Mode);

            now = new DateTime(2026, 12, 23, 23, 30, 0);
            manager.UpdateDevice("GPU:1", mode: DeviceRunMode.Static, staticColor: "#FF0000");

            now = new DateTime(2026, 12, 24, 8, 0, 1);
            manager.RunScheduleTick();
            var afterOverride = config.GetSnapshot();
            Assert.Equal(DeviceRunMode.Static, afterOverride.Devices["MOBO:1"].Mode);
            Assert.Equal("#00ffff", afterOverride.Devices["MOBO:1"].StaticColor);
            Assert.Equal(DeviceRunMode.Static, afterOverride.Devices["RAM:1"].Mode);
            Assert.Equal("#FF0000", afterOverride.Devices["GPU:1"].StaticColor); // manual edit preserved
            Assert.Empty(afterOverride.ActiveScheduleWindows);

            // Early Restore inside active window stays restored for remainder of window
            now = new DateTime(2026, 12, 24, 23, 0, 2);
            manager.RunScheduleTick();
            Assert.Equal(DeviceRunMode.Off, config.GetSnapshot().Devices["MOBO:1"].Mode);
            Assert.True(manager.RestoreScheduleWindow("night"));
            Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["MOBO:1"].Mode);

            now = new DateTime(2026, 12, 24, 23, 5, 0);
            manager.RunScheduleTick();
            Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["MOBO:1"].Mode);
        }
    }

    [Fact]
    public void WindowLifecycle_DisableDeleteAndSetEffectRestoreOriginalState()
    {
        Directory.CreateDirectory(_tempDir);
        DateTime now = new(2026, 12, 22, 10, 0, 0);

        using var config = new ConfigStore(_tempDir);
        config.UpdateEffect(new EffectSettings { EffectName = "Solid Color", Brightness = 60, PrimaryColor = "#112233", SecondaryColor = "#445566" });
        config.UpdateDevice("KB:1", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#0073ff"; d.Brightness = 85; d.SyncBrightness = false; });

        using var manager = new DeviceManager(_tempDir, config, new CanvasEngine(), new SystemInfoProvider(), new PluginIndexDocument(), clock: () => now);
        var rule = manager.UpsertSchedule(new ScheduleRule
        {
            Id = "fx",
            Name = "Demo FX",
            Time = "09:00",
            EndTime = "17:00",
            AllDevices = false,
            TargetDeviceIds = ["KB:1"],
            Action = ScheduleActionType.SetEffect,
            EffectName = "Neon Shift",
            PrimaryColor = "#AA00FF",
            SecondaryColor = "#00FFAA",
            Brightness = 40
        });

        Assert.True(manager.RunScheduleNow(rule.Id));
        Assert.Equal("Neon Shift", manager.Canvas.GetSettingsSnapshot().EffectName);
        Assert.Equal(DeviceRunMode.Animated, config.GetSnapshot().Devices["KB:1"].Mode);

        // Disabling rule restores global effect + KB
        rule.Enabled = false;
        manager.UpsertSchedule(rule);
        Assert.Equal("Solid Color", manager.Canvas.GetSettingsSnapshot().EffectName);
        Assert.Equal("#112233", manager.Canvas.GetSettingsSnapshot().PrimaryColor);
        Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["KB:1"].Mode);
        Assert.Equal("#0073ff", config.GetSnapshot().Devices["KB:1"].StaticColor);
        Assert.Equal(85, config.GetSnapshot().Devices["KB:1"].Brightness);

        // Re-enable, run, then disable SchedulesEnabled globally -> restores
        rule.Enabled = true;
        manager.UpsertSchedule(rule);
        manager.RunScheduleNow(rule.Id);
        Assert.Equal(DeviceRunMode.Animated, config.GetSnapshot().Devices["KB:1"].Mode);
        manager.UpdateGlobalSettings(schedulesEnabled: false);
        Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["KB:1"].Mode);

        // Re-enable, run, then delete rule -> restores
        manager.UpdateGlobalSettings(schedulesEnabled: true);
        manager.RunScheduleNow(rule.Id);
        Assert.Equal(DeviceRunMode.Animated, config.GetSnapshot().Devices["KB:1"].Mode);
        Assert.True(manager.DeleteSchedule(rule.Id));
        Assert.Equal(DeviceRunMode.Static, config.GetSnapshot().Devices["KB:1"].Mode);
        Assert.Empty(config.GetSnapshot().ActiveScheduleWindows);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
