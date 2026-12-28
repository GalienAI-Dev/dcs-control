using System.Text.Json;
using DcsVr.Core;

namespace DcsVr.Tests;

/// <summary>DCS on a monitor: the Screen page's frame limit and VSync (ScreenPacing), and what the page shows on each route.</summary>
static class ScreenTests
{
    static readonly VrProfile Screen = ProfileValidation.ResolveFeatures(new VrProfile { Desktop = true });

    /// <summary>Runs with a monitor at <paramref name="hz"/>, then puts the PC's own back.</summary>
    static void WithMonitor(double? hz, Action<Action<double?>> run)
    {
        var before = ScreenPacing.Monitor; var now = hz;
        ScreenPacing.Monitor = () => now;
        try { run(next => now = next); } finally { ScreenPacing.Monitor = before; }
    }

    public static void Register(Action<string, Action> test, Action<bool, string> require, Action<string> skip, string workspace, string root)
    {
        (ControlService Service, InventorySnapshot Inventory, Func<string, string?> Get) Pc(string name)
        {
            var f = LaunchTests.SyncFixture("screen-" + name);
            File.WriteAllText(f.Options, "options = { VR = {enable=false}, graphics = { " + LaunchTests.MonitorGraphics + " }, miscellaneous = { launcher=false, }, }");
            return (f.Service, f.Inventory, key => new LuaOptions(File.ReadAllText(f.Options)).Get(key.Split('.')));
        }

        test("Screen: the frame limit follows the monitor, stays in DCS's range and leaves DCS's own limit when the rate is unknown", () =>
        {
            double? Cap(double? hz, ScreenFpsLimitMode mode) { double? cap = null; WithMonitor(hz, _ => cap = ScreenPacing.RequestedCap(Screen with { ScreenFpsLimit = mode, ScreenFpsCap = 75 })); return cap; }
            foreach (var (hz, mode, expected) in new (double?, ScreenFpsLimitMode, double?)[]
            {
                (144, ScreenFpsLimitMode.Preserve, null), (144, ScreenFpsLimitMode.MatchMonitor, 144), (144, ScreenFpsLimitMode.BelowMonitor, 141), (144, ScreenFpsLimitMode.Custom, 75),
                (480, ScreenFpsLimitMode.MatchMonitor, 300), (30, ScreenFpsLimitMode.BelowMonitor, 30), (null, ScreenFpsLimitMode.MatchMonitor, null), (null, ScreenFpsLimitMode.BelowMonitor, null), (null, ScreenFpsLimitMode.Custom, 75),
            }) require(Cap(hz, mode) == expected, $"{hz} Hz, {mode}: {Cap(hz, mode)}");
            double? Shared(double hz, int factor, ScreenFrameGenOutput output = ScreenFrameGenOutput.Nvidia) { double? cap = null; WithMonitor(hz, _ => cap = ScreenPacing.RequestedCap(Screen with { ScreenFpsLimit = ScreenFpsLimitMode.BelowMonitor, ScreenFrameGen = true, ScreenFrameGenFactor = factor, ScreenFrameGenOutput = output })); return cap; }
            require(Shared(144, 2) == 70.5 && Shared(165, 3) == 54 && Shared(144, 4, ScreenFrameGenOutput.FidelityFx) == 70.5 && Shared(60, 2) == 30, "with generated frames DCS renders its share of the limit");
            WithMonitor(144, _ => require(ScreenPacing.RequestedCap(new VrProfile { ScreenFpsLimit = ScreenFpsLimitMode.MatchMonitor }) is null, "never in VR"));
        });
        test("Screen: limit and VSync are written at launch, follow a new refresh rate and go back to the pilot's own with Back to stock DCS", () => WithMonitor(144, monitor =>
        {
            var (service, inventory, get) = Pc("launch"); var p = Screen with { ScreenFpsLimit = ScreenFpsLimitMode.BelowMonitor, ScreenDisableVSync = true };
            service.Apply(service.Preview(p, inventory));
            require(get("graphics.maxFPS") == "141" && get("graphics.sync") == "false" && get("VR.enable") == "false" && get("graphics.width") == "2560", "limit and VSync alone");
            require(service.SyncApplied(p, inventory).Kind == LaunchSyncKind.Unchanged, "nothing to do at the same rate");
            // Launch in 2D brings a VR profile's window and limit back to the pilot's; these were chosen for the monitor.
            require(service.PrepareMonitorStart().Count == 0 && get("graphics.maxFPS") == "141", "Launch in 2D keeps the screen's limit");
            monitor(null); service.SyncApplied(p, inventory); require(get("graphics.maxFPS") == "141", "an unread rate keeps the limit: " + get("graphics.maxFPS"));
            monitor(60); service.SyncApplied(p, inventory); require(get("graphics.maxFPS") == "57", "a new rate: " + get("graphics.maxFPS"));
            require(service.RestoreOriginals().Complete && get("graphics.maxFPS") == "144" && get("graphics.sync") == "true", "Back to stock DCS");
        }));
        test("Screen: with Keep, DCS's own limit and VSync stay, and a VR profile writes the same with or without screen settings", () => WithMonitor(144, _ =>
        {
            var (service, inventory, get) = Pc("keep");
            string[] Written(VrProfile p) => [.. service.Preview(p, inventory).Files.SelectMany(f => f.LuaChanges ?? []).Select(c => c.Path + "=" + c.InstalledRaw).Order(StringComparer.Ordinal)];
            require(!Written(Screen with { FpsLimit = FpsLimitMode.Custom, DisableDcsVSync = true }).Any(c => c.StartsWith("graphics.", StringComparison.Ordinal)), "the headset's limit is not the monitor's");
            foreach (var vr in new[] { new VrProfile { QuadViews = QuadProvider.None }, new VrProfile { QuadViews = QuadProvider.None, FpsLimit = FpsLimitMode.Custom, RenderedFpsCap = 45, DisableDcsVSync = true } })
                require(Written(vr).SequenceEqual(Written(vr with { ScreenFpsLimit = ScreenFpsLimitMode.Custom, ScreenFpsCap = 60, ScreenDisableVSync = true })), "VR unchanged");
        }));
        test("Screen: a profile without the new settings reads as Keep, is saved without them, and a value out of range is refused on a monitor only", () =>
        {
            var node = JsonData.ProfileNode(new VrProfile { Desktop = true }).ToJsonString();
            var old = JsonSerializer.Deserialize<VrProfile>(node.Replace("\"screenFpsLimit\":\"Preserve\",", "").Replace("\"screenFpsCap\":60,", "").Replace("\"screenDisableVSync\":false,", ""), JsonData.Options)!;
            require(old is { ScreenFpsLimit: ScreenFpsLimitMode.Preserve, ScreenFpsCap: 60, ScreenDisableVSync: false }, "defaults");
            bool Refused(VrProfile p) => ProfileValidation.Validate(p, new()).Any(i => i.Code == "screen-fps-cap");
            require(Refused(Screen with { ScreenFpsCap = 20 }) && Refused(Screen with { ScreenFpsCap = 301 }) && !Refused(Screen) && !Refused(new VrProfile { ScreenFpsCap = 20 }), "30 to 300");
        });
        test("Screen: Checks names the limit, the monitor's missing rate and a second limit in autoexec.cfg", () => WithMonitor(144, monitor =>
        {
            var p = Screen with { ScreenFpsLimit = ScreenFpsLimitMode.MatchMonitor };
            require(ScreenPacing.Checks(Screen, new()).Count == 0 && ScreenPacing.Checks(new VrProfile(), new()).Count == 0, "Keep and VR: no line");
            require(ScreenPacing.Checks(p, new()).Single() is { Id: "screen-fps-cap", State: CheckState.Pass } set && set.Detail.Contains("144 FPS"), "the limit");
            monitor(null); require(ScreenPacing.Checks(p, new()).Single().State == CheckState.Warning, "unknown rate");
        }));
        test("Screen: the page is there with Optimizations only, with the features and keys a monitor has; VR keeps its pages, keys and Ctrl numbers", () =>
        {
            var cases = "[" + string.Join(",", new[] { Screen with { ScreenFpsLimit = ScreenFpsLimitMode.BelowMonitor }, new VrProfile() }.Select(p => JsonData.ProfileNode(p).ToJsonString())) + "]";
            var answer = SettingsMatrixTests.Ask(workspace, Path.Combine(root, "screen-page"), cases, """
                return cases.map(p => { profile = p; return {screen:!tabHidden('screen', p), cap:screenCap(p, 144), unknown:screenCap(p, null),
                  features:Object.values(UI.groups).filter(g => g.feature && !groupHidden(g.id, p)).map(g => g.id),
                  keys:fields.filter(f => f.type === 'hotkey' && !(f.hide && f.hide(p))).map(f => f.path),
                  wrong:fields.filter(f => f.type === 'hotkey' && p.desktop && !(f.hide && f.hide(p)) !== Object.values(UI.groups).some(g => g.key === f.path && !g.vr)).map(f => f.path),
                  numbers:numberedSections().slice(0, 3).map(s => s.id)}; });
                """);
            if (answer is null) { skip("node is not on PATH"); return; }
            using var json = JsonDocument.Parse(answer); var (screen, vr) = (json.RootElement[0], json.RootElement[1]);
            string List(JsonElement on, string name) => string.Join(",", on.GetProperty(name).EnumerateArray().Select(e => e.GetString()));
            require(screen.GetProperty("screen").GetBoolean() && !vr.GetProperty("screen").GetBoolean(), "Screen only with Optimizations only");
            require(screen.GetProperty("cap").GetDouble() == 141 && screen.GetProperty("unknown").ValueKind == JsonValueKind.Null && vr.GetProperty("cap").ValueKind == JsonValueKind.Null, "the page says what C# writes: " + answer);
            require(List(screen, "features").Split(',').Contains("engine") && List(screen, "wrong") == "" && List(screen, "keys") != "", "features and keys: " + answer);
            require(vr.GetProperty("keys").GetArrayLength() > screen.GetProperty("keys").GetArrayLength(), "VR keeps every key: " + answer);
            foreach (var route in new[] { screen, vr }) require(List(route, "numbers") == "home,performance,picture", "Ctrl+1 to Ctrl+3: " + answer);
        });
    }
}
