using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using LightRGB.Core;
using LightRGB.Effects;
using LightRGB.Extraction;
using LightRGB.Hardware;
using LightRGB.Tray;
using LightRGB.Web;
using Xunit;

namespace LightRGB.Tests;

public sealed class WebUiServerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lightrgb_web_{Guid.NewGuid():N}");

    [Fact]
    public async Task WebUiServer_ServesHtmlApiScanAndFastResponses()
    {
        Directory.CreateDirectory(_tempDir);
        using var config = new ConfigStore(_tempDir);
        var canvas = new CanvasEngine();
        var sysInfo = new SystemInfoProvider();
        var index = new PluginIndexDocument();

        using var manager = new DeviceManager(_tempDir, config, canvas, sysInfo, index);
        string wwwroot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        using var server = new WebUiServer(manager, 0, wwwroot);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        var htmlResp = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
        string html = await htmlResp.Content.ReadAsStringAsync();
        Assert.Contains("LightRGB", html);
        Assert.Contains("scanBanner", html);
        Assert.Contains("syncAllBright", html);
        Assert.Contains("startupApplyExit", html);
        Assert.Contains("schedList", html);
        Assert.Contains("btnAddSched", html);
        Assert.Contains("schedApplyExitWarn", html);
        Assert.Contains("schedEndTime", html);
        Assert.Contains("btnClearEndTime", html);

        var statusJson = await http.GetStringAsync("/api/status");
        using (var doc = JsonDocument.Parse(statusJson))
        {
            Assert.True(doc.RootElement.TryGetProperty("ramMb", out _));
            Assert.True(doc.RootElement.TryGetProperty("availableEffects", out _));
            Assert.True(doc.RootElement.TryGetProperty("allBrightnessSynced", out var sabEl));
            Assert.True(sabEl.GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("startupMode", out _));
            Assert.True(doc.RootElement.TryGetProperty("startupApplyAndExit", out var saeEl));
            Assert.False(saeEl.GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("schedulesEnabled", out var seEl));
            Assert.True(seEl.GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("schedules", out _));
            Assert.True(doc.RootElement.TryGetProperty("scheduleStatus", out _));
            Assert.True(doc.RootElement.TryGetProperty("knownDevices", out _));
            Assert.True(doc.RootElement.TryGetProperty("scan", out var scanEl));
            Assert.True(scanEl.TryGetProperty("percent", out _));
            Assert.True(scanEl.TryGetProperty("stage", out _));
        }

        // Verify 10 consecutive /api/status calls finish quickly (no Nagle / PCI polling stall)
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
            await http.GetStringAsync("/api/status");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"10 /api/status calls took {sw.ElapsedMilliseconds}ms");

        var canvasJson = await http.GetStringAsync("/api/canvas");
        using (var doc = JsonDocument.Parse(canvasJson))
        {
            Assert.Equal(16, doc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(10, doc.RootElement.GetProperty("height").GetInt32());
        }

        var postContent = new StringContent(
            JsonSerializer.Serialize(new EffectSettings { EffectName = "Neon Shift", Brightness = 75, Speed = 2.0f }),
            Encoding.UTF8,
            "application/json");
        var postResp = await http.PostAsync("/api/effect", postContent);
        Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
        Assert.Equal("Neon Shift", manager.Canvas.GetSettingsSnapshot().EffectName);
        Assert.Equal(75, manager.Canvas.GetSettingsSnapshot().Brightness);

        config.Flush();
        Assert.True(File.Exists(config.ConfigPath));
        Assert.Contains("Neon Shift", File.ReadAllText(config.ConfigPath));

        // Verify per-device brightness + syncAllBrightness API persistence
        var devPost = new StringContent("{\"brightness\":65,\"syncBrightness\":false}", Encoding.UTF8, "application/json");
        var devResp = await http.PostAsync("/api/devices/TEST:0001", devPost);
        Assert.Equal(HttpStatusCode.OK, devResp.StatusCode);

        var devSnap = config.GetSnapshot().Devices["TEST:0001"];
        Assert.Equal(65, devSnap.Brightness);
        Assert.False(devSnap.SyncBrightness);

        // syncAllBrightness = true flips device back to synced
        var syncTrueResp = await http.PostAsync("/api/settings", new StringContent("{\"syncAllBrightness\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, syncTrueResp.StatusCode);
        Assert.True(config.GetSnapshot().Devices["TEST:0001"].SyncBrightness);

        // syncAllBrightness = false seeds device brightness from current global Brightness (75)
        var syncFalseResp = await http.PostAsync("/api/settings", new StringContent("{\"syncAllBrightness\":false}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, syncFalseResp.StatusCode);
        devSnap = config.GetSnapshot().Devices["TEST:0001"];
        Assert.False(devSnap.SyncBrightness);
        Assert.Equal(75, devSnap.Brightness);

        // Verify startupApplyAndExit persistence via /api/settings
        var saeResp = await http.PostAsync("/api/settings", new StringContent("{\"startupApplyAndExit\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, saeResp.StatusCode);
        Assert.True(config.GetSnapshot().StartupApplyAndExit);

        // Verify schedules CRUD, validation, run, and master toggle
        var badSched = await http.PostAsync("/api/schedules", new StringContent("{\"time\":\"99:00\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badSched.StatusCode);

        var createPayload = new ScheduleRule
        {
            Name = "Night Off",
            Time = "23:00",
            Action = ScheduleActionType.SetColor,
            AllDevices = false,
            TargetDeviceIds = ["TEST:0001"],
            PrimaryColor = "#FF00AA",
            Brightness = 40
        };
        var createResp = await http.PostAsync("/api/schedules", new StringContent(JsonSerializer.Serialize(createPayload), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        string createdId;
        using (var cdoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()))
        {
            createdId = cdoc.RootElement.GetProperty("schedule").GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(createdId));
        }

        // Update existing rule
        createPayload.Id = createdId;
        createPayload.PrimaryColor = "#00FFAA";
        var updateResp = await http.PostAsync("/api/schedules", new StringContent(JsonSerializer.Serialize(createPayload), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
        Assert.Single(config.GetSnapshot().Schedules);
        Assert.Equal("#00FFAA", config.GetSnapshot().Schedules[0].PrimaryColor);

        // Run schedule immediately
        var runResp = await http.PostAsync($"/api/schedules/{Uri.EscapeDataString(createdId)}/run", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, runResp.StatusCode);
        Assert.Equal("#00FFAA", config.GetSnapshot().Devices["TEST:0001"].StaticColor);
        Assert.Equal(40, config.GetSnapshot().Devices["TEST:0001"].Brightness);

        // Toggle schedulesEnabled = false
        var seOffResp = await http.PostAsync("/api/settings", new StringContent("{\"schedulesEnabled\":false}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, seOffResp.StatusCode);
        Assert.False(config.GetSnapshot().SchedulesEnabled);

        // Delete via POST /delete
        var delResp = await http.PostAsync($"/api/schedules/{Uri.EscapeDataString(createdId)}/delete", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        Assert.Empty(config.GetSnapshot().Schedules);

        // Create and delete via HTTP DELETE
        var create2Resp = await http.PostAsync("/api/schedules", new StringContent("{\"time\":\"08:00\",\"action\":\"TurnOff\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, create2Resp.StatusCode);
        string createdId2;
        using (var cdoc2 = JsonDocument.Parse(await create2Resp.Content.ReadAsStringAsync()))
            createdId2 = cdoc2.RootElement.GetProperty("schedule").GetProperty("id").GetString()!;

        var httpDelResp = await http.DeleteAsync($"/api/schedules/{Uri.EscapeDataString(createdId2)}");
        Assert.Equal(HttpStatusCode.OK, httpDelResp.StatusCode);
        Assert.Empty(config.GetSnapshot().Schedules);

        // Window schedule (EndTime): reject same start/end, create, run, verify activeRuleIds, and restore
        var sameTimeResp = await http.PostAsync("/api/schedules", new StringContent("{\"time\":\"23:00\",\"endTime\":\"23:00\",\"action\":\"TurnOff\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, sameTimeResp.StatusCode);

        config.UpdateDevice("TEST:0001", d => { d.Mode = DeviceRunMode.Static; d.StaticColor = "#123456"; d.Brightness = 55; d.SyncBrightness = false; });
        var winPayload = new ScheduleRule
        {
            Name = "Night Off",
            Time = "23:00",
            EndTime = "08:00",
            Action = ScheduleActionType.TurnOff,
            AllDevices = false,
            TargetDeviceIds = ["TEST:0001"]
        };
        var winResp = await http.PostAsync("/api/schedules", new StringContent(JsonSerializer.Serialize(winPayload), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, winResp.StatusCode);
        string winId;
        using (var wdoc = JsonDocument.Parse(await winResp.Content.ReadAsStringAsync()))
            winId = wdoc.RootElement.GetProperty("schedule").GetProperty("id").GetString()!;

        var winRunResp = await http.PostAsync($"/api/schedules/{Uri.EscapeDataString(winId)}/run", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, winRunResp.StatusCode);
        Assert.Equal(DeviceRunMode.Off, config.GetSnapshot().Devices["TEST:0001"].Mode);

        using (var stDoc = JsonDocument.Parse(await http.GetStringAsync("/api/status")))
        {
            var activeIds = stDoc.RootElement.GetProperty("scheduleStatus").GetProperty("activeRuleIds")
                .EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(winId, activeIds);
        }

        var restoreResp = await http.PostAsync($"/api/schedules/{Uri.EscapeDataString(winId)}/restore", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, restoreResp.StatusCode);
        var restoredDev = config.GetSnapshot().Devices["TEST:0001"];
        Assert.Equal(DeviceRunMode.Static, restoredDev.Mode);
        Assert.Equal("#123456", restoredDev.StaticColor);
        Assert.Equal(55, restoredDev.Brightness);
    }

    [Fact]
    public void StartupManager_BuildsArgsAndElevatedTaskXml()
    {
        string trayArgs = StartupManager.BuildStartupArguments(@"C:\Tools\LightRGB\data", applyAndExit: false);
        Assert.Equal("--minimized --data-dir \"C:\\Tools\\LightRGB\\data\"", trayArgs);
        Assert.DoesNotContain("--apply-and-exit", trayArgs);

        string exitArgs = StartupManager.BuildStartupArguments(@"C:\Tools\LightRGB\data", applyAndExit: true);
        Assert.Equal("--minimized --apply-and-exit 3500 --data-dir \"C:\\Tools\\LightRGB\\data\"", exitArgs);

        string xml = StartupManager.BuildScheduledTaskXml(
            @"C:\Tools\LightRGB\LightRGB.exe",
            exitArgs,
            @"PC\User&Test");

        var doc = XDocument.Parse(xml);
        Assert.Contains("HighestAvailable", doc.ToString());
        Assert.Contains("PT0S", doc.ToString());
        Assert.Contains("PT5S", doc.ToString());
        Assert.Equal(
            @"C:\Tools\LightRGB\LightRGB.exe",
            doc.Descendants().First(e => e.Name.LocalName == "Command").Value);
        Assert.Equal(
            exitArgs,
            doc.Descendants().First(e => e.Name.LocalName == "Arguments").Value);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
