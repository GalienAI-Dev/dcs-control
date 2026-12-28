using System.Text;
using DcsVr.Core;
using static DcsVr.Tests.Suite;

namespace DcsVr.Tests;

/// <summary>DLSS 5 with Optimizations only: DCS on a monitor, without a headset and without any OpenXR layer.</summary>
internal static class MonitorDlss5Tests
{
    private const string Lua = "options = {\n\t[\"VR\"] = {\n\t\t[\"enable\"] = false,\n\t\t[\"openxr_quadView\"] = true,\n\t},\n\t[\"graphics\"] = {\n\t\t[\"Upscaling\"] = \"OFF\",\n\t\t[\"maxFPS\"] = 144,\n\t},\n}\n";

    /// <summary>A PC with DCS, Cheeky's files and no OpenXR runtime. The runtime file is no NVIDIA file: the plans here are
    /// made as Live makes them (its recorded hash, no signature check).</summary>
    private sealed record Pc(string Base, string Bin, string Options, string Runtime, InventorySnapshot Inventory)
    {
        public ApplyPlan Plan(VrProfile p, bool layer = false) =>
            new DeploymentPlanner(new(null, Path.Combine(Base, "cheeky"), layer ? Path.Combine(Base, "CheekyOpenXRLayer.dll") : null))
                .Build(p, Inventory, Path.Combine(Base, "managed"), neuralSha256: Hashing.FileSha256(Runtime), live: true);
    }

    private static Pc NewPc(string name)
    {
        var folder = "monitor-dlss5/" + name + "/";
        foreach (var file in new[] { "dxgi.dll", "CheekyFoveatedDLSS/CheekyFoveatedDLSSHost.dll", "CheekyFoveatedDLSS/CheekyFoveatedDLSSRuntime.dll" }) Make(folder + "cheeky/" + file, "MZ fixture " + file);
        Make(folder + "CheekyOpenXRLayer.dll", "MZ layer (fixture)");
        var exe = Path.GetFullPath(Make(folder + "game/bin/DCS.exe", "fixture")); var options = Path.GetFullPath(Make(folder + "sg/DCS/Config/options.lua", Lua));
        var pimax = Make(folder + "pimax/runtime.json", "{\"runtime\":{\"library_path\":\"runtime.dll\"}}"); Make(folder + "pimax/runtime.dll", "fixture");
        return new(Path.GetFullPath(Path.Combine(root, folder)), Path.GetDirectoryName(exe)!, options, Path.GetFullPath(Make(folder + "own/nvngx_dlssnr.dll", "MZ stand-in with the names it is known by: DLSSNR.Color DLSSNR.MVec")),
            new InventorySnapshot { DcsExecutable = exe, OptionsPath = options, PimaxRuntime = pimax });
    }

    private static string Text(ApplyPlan plan, string end) => Encoding.UTF8.GetString(plan.Files.Single(f => f.Path.Replace('\\', '/').EndsWith(end, StringComparison.OrdinalIgnoreCase)).Content);

    /// <summary>Everything a plan writes and sets but the profile's own copy, to compare two.</summary>
    private static string Whole(ApplyPlan plan) => string.Join("\n", plan.Files.Where(f => Path.GetFileName(f.Path) != "profile.json").OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Path + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f.Content))))
        + "\n" + string.Join("\n", plan.LaunchEnvironment.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value));

    public static void Register()
    {
        Test("DLSS 5 on a monitor: Optimizations only with its own switch on installs DLSS 5 for the whole picture and nothing of the headset", () =>
        {
            var pc = NewPc("on");
            // The VR settings the profile keeps for later are all on: none of them may come along.
            var profile = new VrProfile { Desktop = true, NeuralOnMonitor = true, NeuralRuntimePath = pc.Runtime, QuadViews = QuadProvider.QuadViewsFoveated, QuadFocusAdapter = true, Gaze = GazeMode.EyeTracked,
                FrameGen = FrameGeneration.Nvidia, FoveaWidth = .4, FoveaHeight = .4, Runtime = RuntimeKind.SboysSteamVr };
            Require(profile.ForLaunch() is { NeuralRendering: true, UsesCheeky: true, UsesQuadFocus: false, QuadViews: QuadProvider.None, FrameGen: FrameGeneration.Off } && profile.ForLaunch().ForLaunch() == profile.ForLaunch(), "what runs");
            // No Cheeky layer among the components: the plan does not even ask for it.
            var plan = pc.Plan(profile);
            foreach (var file in new[] { "dxgi.dll", "CheekyFoveatedDLSS/CheekyFoveatedDLSSHost.dll", "CheekyFoveatedDLSS/CheekyFoveatedDLSSRuntime.dll", "CheekyFoveatedDLSS/CheekyFoveatedDLSS.ini", "CheekyFoveatedDLSS/nvngx_dlssnr.dll" })
                Require(plan.Files.Any(f => Path.GetFullPath(f.Path) == Path.GetFullPath(Path.Combine(pc.Bin, file))), file + " goes to DCS's bin folder");
            Require(plan.Files.Where(f => Path.GetFileName(f.Path) is not ("profile.json" or "launch.json")).All(f => !Path.GetFileName(f.Path).Contains("layer", StringComparison.OrdinalIgnoreCase) && !f.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !f.Path.Contains("quadviews", StringComparison.OrdinalIgnoreCase) && !f.Path.Contains("ofxr", StringComparison.OrdinalIgnoreCase)), "no OpenXR layer: " + string.Join(", ", plan.Files.Select(f => f.Path)));
            Require(plan.LaunchEnvironment.Keys.All(k => !k.StartsWith("XR", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("DISABLE_", StringComparison.OrdinalIgnoreCase) && k != "CHEEKY_OPENXR_LAYER_DISABLE"), string.Join(", ", plan.LaunchEnvironment.Keys));
            Require(plan.LaunchEnvironment["DCSVR_QUAD_FOCUS"] == "0" && plan.LaunchEnvironment["DCSVR_NR_HOTKEY"] == NeuralHotkeys.Environment(profile.NeuralToggleKey), "the key works, the Quad Views part is off");
            Require(!DeploymentPlanner.LoadsOwnLayers(profile.ForLaunch(), pc.Inventory, false) && !GazeBridge.Uses(profile.ForLaunch()), "no layer, no gaze bridge");
            // options.lua: DLSS on, which DLSS 5 works on; VR, its quad views and the frame limit stay the pilot's.
            var lua = new LuaOptions(Text(plan, "options.lua"));
            Require(lua.Get("graphics", "Upscaling")?.Trim('"') == "DLSS" && lua.Get("VR", "enable") == "false" && lua.Get("VR", "openxr_quadView") == "true" && lua.Get("graphics", "maxFPS") == "144", "only Upscaling changes");
            var ini = IniFile.Parse(Text(plan, "CheekyFoveatedDLSS.ini")); string Key(string k) => ini["CheekyFoveatedDLSS." + k];
            Require(Key("NrEnabled") == "1" && Key("NrFoveated") == "0" && Key("NrUseSrFoveation") == "0" && Key("NrWidth") == "1" && Key("NrHeight") == "1", "the whole picture, not a focus area");
            var centre = IniFile.Parse(Text(pc.Plan(profile with { NeuralMonitorArea = 70 }), "CheekyFoveatedDLSS.ini")); string Centre(string k) => centre["CheekyFoveatedDLSS." + k];
            Require(Centre("NrFoveated") == "1" && Centre("NrUseSrFoveation") == "0" && Centre("NrWidth") == "0.7" && Centre("NrHeight") == "0.7" && Centre("CenterMode") == "0" && Centre("AutoStereoAlignment") == "0" && Centre("NrTransitionWidth") == "0.12", "a fixed centre with a soft edge");
            Require(ProfileValidation.Validate(profile with { NeuralMonitorArea = 60 }, pc.Inventory, checkRuntimeIdentity: false).Any(i => i.Code == "neural-monitor-area") && !JsonData.Serialize(profile).Contains("neuralMonitorArea"), "only the sizes on the list; the whole picture is not written");
            Require(Key("CenterMode") == "0" && Key("AutoStereoAlignment") == "0" && Key("Enabled") == IniFile.Parse(ConfigurationWriters.Cheeky(profile.ForLaunch() with { Desktop = false }))["CheekyFoveatedDLSS.Enabled"], "no gaze and no second eye");
            Require(LaunchSafety.ProfileFolders(profile, pc.Inventory).Contains(pc.Bin, StringComparer.OrdinalIgnoreCase), "Launch DCS checks that it can write there");
            Require(!ProfileValidation.Validate(profile, pc.Inventory, checkRuntimeIdentity: false).Any(i => i.Code is "runtime" or "neural-runtime" or "gaze-bridge-missing"), "no headset is asked for");
        });
        Test("DLSS 5 on a monitor is a choice of its own: the VR profile's DLSS 5 does not start it, an older profile stays as it was, and VR is unchanged by it", () =>
        {
            var pc = NewPc("apart");
            var kept = new VrProfile { Desktop = true, NeuralRendering = true, NeuralRuntimePath = pc.Runtime };
            Require(!kept.NeuralRuns && !kept.ForLaunch().UsesCheeky && pc.Plan(kept).Files.All(f => !f.Path.StartsWith(pc.Bin, StringComparison.OrdinalIgnoreCase)), "kept for the next VR flight only");
            Require(!JsonData.Serialize(kept).Contains("neuralOnMonitor") && !JsonData.Deserialize<VrProfile>(JsonData.Serialize(kept))!.NeuralOnMonitor, "not written while off");
            var on = kept with { NeuralOnMonitor = true };
            Require(JsonData.Deserialize<VrProfile>(JsonData.Serialize(on))!.NeuralOnMonitor && ControlService.ChangedSettings(kept, on).SequenceEqual(["neuralOnMonitor"]), "written, read back and named as a change");
            foreach (var vr in new[] { new VrProfile { QuadViews = QuadProvider.None, NeuralRendering = true, FrameGen = FrameGeneration.Off, NeuralRuntimePath = pc.Runtime },
                         new VrProfile { QuadViews = QuadProvider.None, FoveatedDlss = true, FrameGen = FrameGeneration.Off } })
            {
                var plain = pc.Plan(vr, layer: true);
                Require(Whole(plain) == Whole(pc.Plan(vr with { NeuralOnMonitor = true }, layer: true)), "a VR flight does not look at the monitor's switch");
                Require(plain.Files.Any(f => f.Path.EndsWith("CheekyOpenXRLayer.dll", StringComparison.OrdinalIgnoreCase)) && plain.LaunchEnvironment.ContainsKey("CHEEKY_OPENXR_LAYER_DISABLE"), "and still has its layer");
            }
            Require(!new VrProfile { NeuralOnMonitor = true }.NeuralRuns, "on for the monitor is off in VR");
        });
        Test("DLSS 5 on a monitor: the saved runtime copy is used, a missing file and a card that cannot run it are named, and the video memory warning comes", () =>
        {
            var monitor = new VrProfile { Desktop = true, NeuralOnMonitor = true };
            Require(ControlService.UsesSavedRuntime(monitor) && !ControlService.UsesSavedRuntime(monitor with { NeuralOnMonitor = false, NeuralRendering = true }), "the saved copy is for what runs");
            Require(ProfileValidation.Validate(monitor).Any(i => i.Code == "neural-runtime" && i.Severity == IssueSeverity.Error), "no file yet");
            Require(!ProfileValidation.Validate(monitor with { NeuralOnMonitor = false, NeuralRendering = true }).Any(i => i.Code == "neural-runtime"), "not asked for while off");
            var adapters = GpuInfo.Adapters;
            try
            {
                GpuInfo.Adapters = () => [new("AMD Radeon RX 7900 XTX", "AMD", "32.0.1.0")];
                Require(ProfileValidation.Validate(monitor).Single(i => i.Code == "dlss-gpu") is { Severity: IssueSeverity.Error } card && !card.Message.Contains("Foveated"), "a Radeon");
                Require(!ProfileValidation.Validate(monitor with { NeuralOnMonitor = false, NeuralRendering = true, FrameGen = FrameGeneration.Nvidia }).Any(i => i.Code is "dlss-gpu" or "framegen-gpu"), "VR settings kept for later do not count");
            }
            finally { GpuInfo.Adapters = adapters; }
            var small = new GpuAdapter("RTX 5080", "NVIDIA", null, 16L * 1024 * 1024 * 1024);
            Require(VramAdvice.Check(monitor.ForLaunch(), small) is { } vram && vram.Detail.Contains("DLSS 5 was tuned") && VramAdvice.Check((monitor with { NeuralOnMonitor = false, NeuralRendering = true, FrameGen = FrameGeneration.Nvidia }).ForLaunch(), small) is null, "16 GB");
        });
    }
}
