using DcsVr.Core;

namespace DcsVr.Tests;

/// <summary>Frame generation on a monitor (ScreenEngine.cs): the pilot's engine folder, its settings, what is installed and
/// that Back to stock DCS leaves nothing.</summary>
static class ScreenEngineTests
{
    static readonly string[] EngineFiles = ["OptiScaler/streamline/sl.interposer.dll", "dxgi.dll", "OptiScaler.ini", "OptiScaler/streamline/sl.dlss_g.dll", "OptiScaler/streamline/nvngx_dlssg.dll",
        "OptiScaler/amd_fidelityfx_loader_dx12.dll", "OptiScaler/amd_fidelityfx_framegeneration_dx12.dll"];
    const string Template = "[Upscalers]\nDx11Upscaler=auto\n\n[DlssNr]\nEnabled=true\nPasses=1\n\n[FrameGen]\nEnabled=false\n\n[Menu]\nScale=auto\n";

    /// <summary>A stand-in for the unpacked download; returns its root (components\optiscaler-nr is below it).</summary>
    internal static string Engine(string name, bool hook = true, Func<string, bool>? leaveOut = null, string? extra = null)
    {
        var download = "screen-engine/" + name; var folder = download + "/components/optiscaler-nr/"; var listed = new List<object>();
        foreach (var file in EngineFiles.Concat(extra is null ? [] : new[] { extra }).Where(f => leaveOut?.Invoke(f) != true))
        {
            var path = Path.GetFullPath(Path.Combine(root, folder, file)); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file == ScreenEngine.IniName ? Template : "MZ engine fixture " + file);
            listed.Add(new { path = file, sha256 = Hashing.FileSha256(path) });
        }
        Make(folder + "manifest.json", JsonData.Serialize(new { sourceCommit = "fixture", files = listed }));
        if (hook)
            foreach (var file in ScreenEngine.HookFiles)
            {
                var path = Make(download + "/components/dcsrender/" + file, "hook fixture " + file);
                AtomicFile.WriteText(path + ".sha256", Hashing.FileSha256(path) + "\r\n");
            }
        return Path.GetFullPath(Path.Combine(root, download));
    }
    static VrProfile On(string engine) => ProfileValidation.ResolveFeatures(new VrProfile { Id = "screen", Name = "Monitor", Desktop = true, ScreenFrameGen = true, ScreenEngineDirectory = engine });
    static string Message(Action action) { try { action(); } catch (InvalidDataException e) { return e.Message; } throw new Exception("No refusal"); }
    static void WithCard(string name, Action action)
    {
        var before = GpuInfo.Adapters;
        try { GpuInfo.Adapters = () => [new(name, name.Contains("RTX") ? "NVIDIA" : "AMD", "32.0")]; action(); } finally { GpuInfo.Adapters = before; }
    }

    public static void Register()
    {
        Test("Screen frame generation: the engine is found in its folder or the download around it, and refused when it is incomplete, changed or lists anything else", () =>
        {
            var download = Engine("found"); var own = Path.Combine(download, "components", "optiscaler-nr");
            foreach (var selected in new[] { download, own, Path.Combine(download, "components") })
            {
                var found = ScreenEngine.Locate(selected, ScreenFrameGenOutput.Nvidia);
                Require(found.Directory == own && found.Files.Count == EngineFiles.Length && found.HookDirectory == Path.Combine(download, "components", "dcsrender"), "found from " + selected);
                Require(found.Files[0].Path == ScreenEngine.Loader, "the loader goes in first, so it leaves last");
            }
            string Refused(string? folder, ScreenFrameGenOutput output = ScreenFrameGenOutput.Nvidia) => Message(() => ScreenEngine.Locate(folder, output));
            Require(Refused(null).Contains("Select the engine's folder") && Refused(@"\\server\share\engine").Contains("on this PC") && Refused(@"engine").Contains("on this PC") && Refused(root).Contains("is not in"), "no folder, a network share, a relative path, another folder");
            Require(ScreenEngine.Locate(Engine("nohook", hook: false), ScreenFrameGenOutput.Nvidia).HookDirectory is null, "the hook is optional");
            var changedHook = Engine("changedhook"); File.AppendAllText(Path.Combine(changedHook, "components/dcsrender/DcsRender.dll"), "x");
            Require(ScreenEngine.Locate(changedHook, ScreenFrameGenOutput.Nvidia).HookDirectory is null, "a changed hook is left out");
            var changed = Engine("changed"); File.AppendAllText(Path.Combine(changed, "components/optiscaler-nr/dxgi.dll"), "x");
            Require(Refused(changed).Contains("changed or damaged: dxgi.dll"), "a changed file");
            var gone = Engine("gone"); File.Delete(Path.Combine(gone, "components/optiscaler-nr/OptiScaler/streamline/sl.dlss_g.dll"));
            Require(Refused(gone).Contains("incomplete"), "a listed file that is not there");
            var noAmd = Engine("noamd", leaveOut: f => f.Contains("amd_"));
            Require(ScreenEngine.Locate(noAmd, ScreenFrameGenOutput.Nvidia).Files.Count == 5 && Refused(noAmd, ScreenFrameGenOutput.FidelityFx).Contains("amd_fidelityfx"), "each output needs its own files only");
            foreach (var foreign in new[] { "DCS.exe", "edterrain4.dll", "plugins/x.dll", "OptiScaler/../DCS.exe" })
                Require(Refused(Engine("foreign-" + foreign.Length, extra: foreign)).Length > 0, "a list never reaches another file of DCS: " + foreign);
            // NVIDIA's DLSS 5 file in a package is ignored: the pilot's own, checked one is used.
            Require(!ScreenEngine.Locate(Engine("withnr", extra: ScreenEngine.NeuralRuntimePath), ScreenFrameGenOutput.Nvidia).Files.Any(f => f.Path == ScreenEngine.NeuralRuntimePath), "no DLSS 5 file from a package");
        });
        Test("Screen frame generation: every option reaches the engine's file, and what is not ours stays", () =>
        {
            var p = new VrProfile { Desktop = true, ScreenFrameGen = true };
            string V(VrProfile x, string key) => ScreenEngine.Values(x)[key];
            Require(V(p, "FrameGen.Enabled") == "true" && V(p, "FrameGen.FGInput") == "upscaler" && V(p, "FrameGen.FGOutput") == "dlssg" && V(p, "DLSSG.InterpolationCount") == "1" && V(p, "OptiFG.HUDFix") == "false" && V(p, "Upscalers.Dx11Upscaler") == "dlss_12", "the defaults");
            foreach (var factor in VrProfile.ScreenFrameGenFactors) Require(V(p with { ScreenFrameGenFactor = factor }, "DLSSG.InterpolationCount") == (factor - 1).ToString(), factor + "×");
            var amd = p with { ScreenFrameGenOutput = ScreenFrameGenOutput.FidelityFx, ScreenFrameGenFactor = 4 };
            Require(V(amd, "FrameGen.FGOutput") == "fsrfg" && amd.ScreenFramesPerRendered == 2 && V(amd, "DLSSG.InterpolationCount") == "1", "FidelityFX adds one frame");
            Require(V(p with { ScreenFrameGenSharpHud = true }, "OptiFG.HUDFix") == "true", "Sharp HUD");
            Require(V(p, "DlssNr.Enabled") == "false" && !ScreenEngine.Values(p).ContainsKey("DlssNr.Intensity"), "DLSS 5 off");
            var nr = p with { NeuralRendering = true, NeuralIntensity = .6, NeuralStyle = NeuralStyle.Cinematic, NeuralWorkingScale = .5, NeuralModel = NeuralModel.Original, NeuralBeforeUpscaling = false, NeuralDepth = NeuralDepthMode.Reversed };
            Require(V(nr, "DlssNr.Enabled") == "true" && V(nr, "DlssNr.Intensity") == "0.6" && V(nr, "DlssNr.Style") == "2" && V(nr, "DlssNr.WorkingScale") == "0.5" && V(nr, "DlssNr.Preset") == "1" && V(nr, "DlssNr.RunBeforeSR") == "false" && V(nr, "InitFlags.DepthInverted") == "true", "DLSS 5's settings go to the engine");
            Require(V(nr, "DlssNr.SpatialCompression") == "false" && !ScreenEngine.Values(nr).ContainsKey("DlssNr.SpatialCenterX"), "DLSS 5 on the whole picture");
            Require(V(nr, "DlssNr.ToggleKey") == "-1" && V(nr with { NeuralToggleKey = "119:0" }, "DlssNr.ToggleKey") == "119" && V(nr with { NeuralToggleKey = "Off" }, "DlssNr.ToggleKey") == "-1", "its key: only one without Ctrl, Alt or Shift");
            var centre = nr with { NeuralMonitorArea = 70 };
            Require(V(centre, "DlssNr.SpatialCompression") == "true" && V(centre, "DlssNr.SpatialCenterX") == "70" && V(centre, "DlssNr.SpatialCenterY") == "70" && V(centre, "DlssNr.SpatialWorkX") == "85" && V(centre, "DlssNr.SpatialWorkY") == "85" && V(centre, "DlssNr.SpatialShiftX") == "0", "lighter edges around the centre");
            var written = IniFile.Parse(IniFile.SetValues(Template, ScreenEngine.Values(nr)));
            Require(written["DlssNr.Passes"] == "1" && written["Menu.Scale"] == "auto" && ScreenEngine.Values(nr).All(v => written[v.Key] == v.Value), "the rest of the file stays");
        });
        Test("Screen frame generation: only on a monitor, one program for DLSS 5, and nothing in a profile that never had it", () =>
        {
            var vr = new VrProfile { ScreenFrameGen = true, NeuralRendering = true, ScreenFrameGenFactor = 3 };
            Require(!vr.UsesScreenEngine && vr.UsesCheeky && vr.ScreenFramesPerRendered == 1, "VR keeps its own frame generation and Cheeky");
            var screen = vr with { Desktop = true };
            Require(screen.UsesScreenEngine && !screen.UsesCheeky && screen.UsesDxgiLoader && screen.ScreenFramesPerRendered == 3, "the engine alone on a monitor");
            Require(ProfileValidation.ResolveFeatures(screen with { QuadViews = QuadProvider.QuadViewsFoveated }).QuadFocusAdapter, "the VR settings are kept for the next VR flight");
            Require(!JsonData.Serialize(new VrProfile()).Contains("\"screen", StringComparison.Ordinal), "0.8.3 still opens a profile without it");
            var set = On(@"C:\engine") with { ScreenFrameGenFactor = 4, ScreenFrameGenOutput = ScreenFrameGenOutput.FidelityFx, ScreenFrameGenSharpHud = true };
            Require(JsonData.Deserialize<VrProfile>(JsonData.Serialize(set)) == set, "round trip");
            var left = new List<string>();
            Require(set.WithoutForeignPaths(null, left).ScreenEngineDirectory is null && left.SequenceEqual(["screen frame generation engine"]) && set.WithoutForeignPaths(set).ScreenEngineDirectory == set.ScreenEngineDirectory, "an imported profile never brings an engine folder");
        });
        Test("Screen frame generation: the checks name the card, the engine and the choice that works", () =>
        {
            var on = On(Engine("checks"));
            string[] Codes(VrProfile p) => [.. ProfileValidation.Validate(p, null).Where(i => i.Code.StartsWith("screen-", StringComparison.Ordinal)).Select(i => i.Code)];
            WithCard("NVIDIA GeForce RTX 5080", () => Require(Codes(on).Length == 0 && Codes(on with { ScreenFrameGenFactor = 4 }).Length == 0, "RTX 50"));
            WithCard("NVIDIA GeForce RTX 4070", () => Require(Codes(on).Length == 0 && Codes(on with { ScreenFrameGenFactor = 3 }).SequenceEqual(["screen-fg-factor"]) && Codes(on with { ScreenFrameGenFactor = 3, ScreenFrameGenOutput = ScreenFrameGenOutput.FidelityFx }).Length == 0, "RTX 40: 2×"));
            WithCard("NVIDIA GeForce RTX 3080", () => Require(Codes(on).SequenceEqual(["screen-fg-gpu"]) && Codes(on with { ScreenFrameGenOutput = ScreenFrameGenOutput.FidelityFx }).Length == 0, "RTX 30: FidelityFX"));
            WithCard("AMD Radeon RX 7900 XTX", () => Require(Codes(on with { ScreenFrameGenOutput = ScreenFrameGenOutput.FidelityFx }).SequenceEqual(["screen-fg-gpu"]), "no RTX"));
            Require(Codes(on with { ScreenEngineDirectory = null }).SequenceEqual(["screen-engine"]) && Codes(on with { ScreenEngineDirectory = null, Desktop = false }).Length == 0 && Codes(on with { ScreenFrameGenFactor = 5 }).SequenceEqual(["screen-fg-factor"]), "no engine; VR is not asked; a factor that does not exist");
        });
        Test("Screen frame generation: Launch installs the engine and its hook, Off and Back to stock DCS leave no trace", () =>
        {
            var engine = Engine("install"); var f = E2e("screen-engine");
            File.WriteAllText(f.Options, new LuaOptions(E2eLua).SetLiteral(["VR", "enable"], "true"));
            var lua = File.ReadAllBytes(f.Options); var baseTree = E2eTree(f, "game", "sg"); var bin = Path.GetDirectoryName(f.Exe)!; var hooks = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(f.Options)!)!, "Scripts", "Hooks");
            var on = On(engine);
            Require(LaunchSafety.ProfileFolders(on, E2eInventory(f)).Contains(bin), "DCS's bin folder is checked for write access");
            var sync = f.Service.SyncApplied(on, E2eInventory(f));
            Require(sync.Kind == LaunchSyncKind.Applied, sync.Message);
            foreach (var file in EngineFiles.Where(x => x != ScreenEngine.IniName)) Require(File.ReadAllText(Path.Combine(bin, file)) == "MZ engine fixture " + file, file);
            Require(ScreenEngine.HookFiles.All(h => File.Exists(Path.Combine(hooks, h))) && !Directory.Exists(Path.Combine(bin, "CheekyFoveatedDLSS")), "the hook, and nothing of Cheeky");
            var ini = Path.Combine(bin, ScreenEngine.IniName); Require(IniFile.Matches(File.ReadAllText(ini), ScreenEngine.Values(on)), "its settings");
            var options = new LuaOptions(File.ReadAllText(f.Options));
            Require(options.Get("VR", "enable") == "false" && options.Get("graphics", "Upscaling") == "\"DLSS\"", "DCS draws for the monitor, with DLSS");
            Require(!f.Service.Preview(on, E2eInventory(f)).LaunchEnvironment.ContainsKey("XR_ENABLE_API_LAYERS"), "no OpenXR layer");
            Require(f.Service.ForeignDxgi(on, E2eInventory(f)) is null && f.Service.SyncApplied(on, E2eInventory(f)).Kind == LaunchSyncKind.Unchanged, "a second launch rewrites nothing");
            // The engine saves its own menu and writes logs; both go with it.
            File.WriteAllText(ini, File.ReadAllText(ini).Replace("Scale=auto", "Scale=1.5")); File.WriteAllText(Path.Combine(bin, "OptiScaler.log"), "log"); File.WriteAllText(Path.Combine(bin, "OptiScaler_123.log"), "log");
            Require(f.Service.SyncApplied(on with { ScreenFrameGen = false }, E2eInventory(f)).Kind == LaunchSyncKind.Applied, "off");
            Require(!File.Exists(ini) && !File.Exists(Path.Combine(bin, "dxgi.dll")) && !Directory.Exists(Path.Combine(bin, "OptiScaler")) && !File.Exists(Path.Combine(hooks, "DcsRender.lua")) && new LuaOptions(File.ReadAllText(f.Options)).Get("VR", "enable") == "true", "off takes all of it out");
            f.Service.SyncApplied(on, E2eInventory(f)); File.WriteAllText(Path.Combine(bin, "OptiScaler.log"), "log");
            Require(f.Service.RestoreOriginals().Complete && File.ReadAllBytes(f.Options).AsSpan().SequenceEqual(lua), "options.lua is the original");
            var after = E2eTree(f, "game", "sg"); Require(after.SequenceEqual(baseTree), "DCS's folders differ: " + E2eDiff(baseTree, after));
        });
        Test("Screen frame generation: another program's dxgi.dll is chained and comes back; an OptiScaler is set aside; a lost record is no other program", () =>
        {
            var engine = Engine("chain"); var f = E2e("screen-chain"); var bin = Path.GetDirectoryName(f.Exe)!; var dxgi = Path.Combine(bin, "dxgi.dll"); var chained = Path.Combine(bin, ScreenEngine.ChainedName);
            File.WriteAllText(dxgi, "MZ ReShade (fixture)"); var on = On(engine);
            Require(f.Service.ForeignDxgi(on, E2eInventory(f)) is not null && f.Service.ChainedDxgi(on with { KeepOtherDxgi = false }, E2eInventory(f)) is null, "found; not chained when the pilot says so");
            f.Service.SyncApplied(on with { KeepOtherDxgi = true }, E2eInventory(f));
            Require(File.ReadAllText(chained) == "MZ ReShade (fixture)" && File.ReadAllText(dxgi) == "MZ engine fixture dxgi.dll" && !File.Exists(Path.Combine(bin, "dxgi2.dll")), "loaded after the engine, under the name it looks for");
            Require(f.Service.SyncApplied(on with { KeepOtherDxgi = true }, E2eInventory(f)).Kind == LaunchSyncKind.Unchanged && File.Exists(chained), "still there at the next launch");
            Require(f.Service.RestoreOriginals().Complete && File.ReadAllText(dxgi) == "MZ ReShade (fixture)" && !File.Exists(chained), "back where it was");
            File.WriteAllText(dxgi, "MZ engine fixture dxgi.dll");
            Require(f.Service.ForeignDxgi(on, E2eInventory(f)) is null && f.Service.ChainedDxgi(on with { KeepOtherDxgi = true }, E2eInventory(f)) is null, "the same engine without a record is never chained behind itself");
            Require(ScreenEngine.IsOptiScaler("OptiScaler") && ScreenEngine.IsOptiScaler("OptiShade 2") && !ScreenEngine.IsOptiScaler("ReShade") && !ScreenEngine.IsOptiScaler(null));
            string Note(string? product, bool keep) => Readiness.DxgiChecks(on with { KeepOtherDxgi = keep }, new(dxgi, product, "00"), null).Single().Detail;
            Require(Note("OptiScaler", true).Contains("sets it aside") && Note("ReShade", true).Contains("keeps working") && Note("ReShade", false).Contains("sets it aside") && !Note("ReShade", true).Contains("DLSS 5 needs that"), "what the check says");
        });
        Test("Screen frame generation: DLSS 5 goes to the engine's folder", () =>
        {
            var runtime = Make("screen-engine/nr/nvngx_dlssnr.dll", "MZ DLSS 5 runtime (fixture) DLSSNR.Color DLSSNR.MVec"); SettingsMatrixTests.SeedVerifiedRuntime(runtime); var f = E2e("screen-nr"); var bin = Path.GetDirectoryName(f.Exe)!;
            var on = On(Engine("nr")) with { NeuralOnMonitor = true, NeuralRuntimePath = Path.GetFullPath(runtime) };
            Require(on.ForLaunch() is { NeuralRendering: true, UsesCheeky: false }, "the engine runs it");
            var plan = new DeploymentPlanner(new(null, null, null, ScreenEngine: ScreenEngine.Locate(on.ScreenEngineDirectory, on.ScreenFrameGenOutput))).Build(on, E2eInventory(f), Path.Combine(f.Base, "managed"));
            Require(plan.Files.Any(x => Path.GetFullPath(x.Path) == Path.GetFullPath(Path.Combine(bin, ScreenEngine.NeuralRuntimePath))) && !plan.Files.Any(x => x.Path.Contains("Cheeky")), "one DLSS 5 file, one program");
        });
    }
}
