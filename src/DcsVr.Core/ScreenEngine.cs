using System.Globalization;
using System.Text.Json.Serialization;

namespace DcsVr.Core;

/// <summary>What makes the generated frames on a monitor: NVIDIA's DLSS frame generation (RTX 40 and 50) or AMD's
/// FidelityFX (any RTX card here, since the engine takes DCS's DLSS as its input).</summary>
public enum ScreenFrameGenOutput { Nvidia, FidelityFx }

public sealed partial record VrProfile
{
    /// <summary>Frame generation on a monitor (<see cref="Desktop"/>). The OFXR layer of <see cref="FrameGen"/> works on
    /// OpenXR frames only, so this one uses an engine the pilot supplies (<see cref="ScreenEngine"/>). Off by default.</summary>
    [WrittenWhenChanged] public bool ScreenFrameGen { get; init; }
    [WrittenWhenChanged] public ScreenFrameGenOutput ScreenFrameGenOutput { get; init; }
    /// <summary>Frames shown for each one DCS renders: 2, or 3 and 4 with NVIDIA's on an RTX 50.</summary>
    [WrittenWhenChanged] public int ScreenFrameGenFactor { get; init; } = 2;
    public static IReadOnlyList<int> ScreenFrameGenFactors { get; } = [2, 3, 4];
    /// <summary>The engine looks for DCS's picture before the HUD is drawn and generates from that ([OptiFG] HUDFix), so
    /// symbols do not smear between two frames. Off by default: its search can miss, and costs a little time.</summary>
    [WrittenWhenChanged] public bool ScreenFrameGenSharpHud { get; init; }
    /// <summary>The folder with the engine's files, as the pilot unpacked it (<see cref="ScreenEngine.Locate"/>).</summary>
    [WrittenWhenChanged] public string? ScreenEngineDirectory { get; init; }

    /// <summary>The monitor engine is installed with this profile. It then runs DLSS 5 too (<see cref="UsesCheeky"/> is
    /// false): two programs that both take over DCS's DLSS do not work together.</summary>
    [JsonIgnore] public bool UsesScreenEngine => Desktop && ScreenFrameGen;
    /// <summary>A dxgi.dll of ours goes into DCS's bin folder: Cheeky's loader or the monitor engine.</summary>
    [JsonIgnore] public bool UsesDxgiLoader => UsesCheeky || UsesScreenEngine;
    /// <summary>What the engine is told to show for each rendered frame: FidelityFX adds one frame only.</summary>
    [JsonIgnore] public int ScreenFramesPerRendered => !UsesScreenEngine ? 1 : ScreenFrameGenOutput == ScreenFrameGenOutput.FidelityFx ? 2 : ScreenFrameGenFactor;
}

/// <summary>
/// Frame generation on a monitor: LDNKS094's OptiScaler build for DCS, which wraps DCS's D3D11 picture in a D3D12 swap chain
/// so NVIDIA's or AMD's frame generation can run on it. Its download holds NVIDIA and AMD files, so DCS Control does not
/// ship it: the pilot names the unpacked folder and every file is checked against the list that comes with it.
/// </summary>
/// <remarks>The settings written here follow OptiScalerBackend.cs of LDNKS094/dcs-control (GPL-3.0-or-later); see
/// docs/THIRD_PARTY.md.</remarks>
public static class ScreenEngine
{
    public const string Loader = "dxgi.dll", IniName = "OptiScaler.ini", FilesFolder = "OptiScaler", Manifest = "manifest.json";
    /// <summary>The name under which the engine loads another program's dxgi.dll after its own.</summary>
    public const string ChainedName = "dxgi-original.dll";
    public const string NeuralRuntimePath = FilesFolder + "/" + NeuralRuntimeStore.FileName;
    /// <summary>The hook that pauses generated frames while DCS loads a mission, beside the engine in the same download.</summary>
    public static readonly string[] HookFiles = ["DcsRender.dll", "DcsRender.lua"];

    private static readonly string[] NvidiaFiles = [FilesFolder + "/streamline/sl.interposer.dll", FilesFolder + "/streamline/sl.dlss_g.dll", FilesFolder + "/streamline/nvngx_dlssg.dll"];
    private static readonly string[] FidelityFxFiles = [FilesFolder + "/amd_fidelityfx_loader_dx12.dll", FilesFolder + "/amd_fidelityfx_framegeneration_dx12.dll"];

    public sealed record EngineFile(string Path, string Sha256);
    private sealed record EngineManifest(IReadOnlyList<EngineFile>? Files, string? SourceCommit = null, string? RuntimeSourceCommit = null);
    /// <param name="Files">Every file to install, relative to DCS's bin folder (the settings file among them).</param>
    /// <param name="HookDirectory">Where <see cref="HookFiles"/> are; null when the download has none, or not whole.</param>
    public sealed record Found(string Directory, IReadOnlyList<EngineFile> Files, string? HookDirectory);

    /// <summary>The engine in <paramref name="selected"/>: its own folder, or the unpacked download around it.</summary>
    /// <exception cref="InvalidDataException">Not there, incomplete or changed; the message is for the pilot.</exception>
    public static Found Locate(string? selected, ScreenFrameGenOutput output)
    {
        if (string.IsNullOrWhiteSpace(selected)) throw new InvalidDataException("Screen frame generation needs its engine. Select the engine's folder under Screen frame generation.");
        if (ProfileValidation.IsRemotePath(selected.Trim()) || !Path.IsPathFullyQualified(selected.Trim())) throw new InvalidDataException("Unpack the frame generation engine on this PC and select that folder.");
        var root = Path.GetFullPath(selected.Trim());
        var directory = new[] { "", "optiscaler-nr", "components/optiscaler-nr", "files/components/optiscaler-nr" }
            .Select(p => Path.GetFullPath(Path.Combine(root, p))).FirstOrDefault(d => File.Exists(Path.Combine(d, Manifest)))
            ?? throw new InvalidDataException("The frame generation engine is not in " + root + ". Select the folder you unpacked it to: it holds components\\optiscaler-nr.");
        try
        {
            var listed = JsonData.Deserialize<EngineManifest>(File.ReadAllText(Path.Combine(directory, Manifest))).Files ?? [];
            var files = new List<EngineFile>();
            foreach (var file in listed)
            {
                var name = file.Path.Replace('\\', '/');
                // NVIDIA's DLSS 5 file is always the pilot's own, checked where it is chosen.
                if (name.Equals(NeuralRuntimePath, StringComparison.OrdinalIgnoreCase)) continue;
                // A list from a download never decides what is overwritten in DCS's bin folder: these two names and the
                // engine's own folder, nothing else.
                if (name is not (Loader or IniName) && !name.StartsWith(FilesFolder + "/", StringComparison.Ordinal)) throw new InvalidDataException("The frame generation engine lists a file DCS Control does not install: " + file.Path);
                var path = PathPolicy.UnderRoot(directory, name);
                if (!File.Exists(path)) throw new InvalidDataException("The frame generation engine is incomplete: " + file.Path + " is missing. Unpack it again.");
                if (!Hashing.FileSha256Cached(path).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The frame generation engine is changed or damaged: " + file.Path + ". Unpack it again.");
                files.Add(new(name, file.Sha256.ToLowerInvariant()));
            }
            var required = new[] { Loader, IniName }.Concat(output == ScreenFrameGenOutput.FidelityFx ? FidelityFxFiles : NvidiaFiles);
            if (required.FirstOrDefault(r => !files.Any(f => f.Path.Equals(r, StringComparison.OrdinalIgnoreCase))) is { } missing)
                throw new InvalidDataException("This frame generation engine has no " + missing + ". Get the complete download.");
            // The loader first: files go in this order and leave in the reverse one, so DCS never keeps a loader without its engine.
            return new(directory, [.. files.OrderBy(f => f.Path == Loader ? 0 : 1)], Hook(Path.Combine(Path.GetDirectoryName(directory)!, "dcsrender")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new InvalidDataException("The frame generation engine could not be read: " + e.Message, e); }
    }

    /// <summary>The hook's folder when both files are there and match their .sha256; without it frames are generated during
    /// loading too, which is no reason to refuse the flight.</summary>
    private static string? Hook(string folder) => HookFiles.All(name =>
        Path.Combine(folder, name) is var path && File.Exists(path) && File.Exists(path + ".sha256")
        && Hashing.FileSha256Cached(path).Equals(File.ReadAllText(path + ".sha256").Trim(), StringComparison.OrdinalIgnoreCase)) ? folder : null;

    /// <summary>What stops or limits it with this profile and this PC's card.</summary>
    /// <param name="readFiles">False while a preset or an import loads: the engine's folder is not opened then.</param>
    internal static IEnumerable<ValidationIssue> Issues(VrProfile profile, bool readFiles)
    {
        static ValidationIssue Error(string code, string message) => new(code, IssueSeverity.Error, message);
        if (!Enum.IsDefined(profile.ScreenFrameGenOutput)) yield return Error("screen-fg-output", "Select NVIDIA or FidelityFX for frame generation on a monitor.");
        if (!VrProfile.ScreenFrameGenFactors.Contains(profile.ScreenFrameGenFactor)) yield return Error("screen-fg-factor", "Generated frames on a monitor must be 2×, 3× or 4×.");
        if (!profile.UsesScreenEngine) yield break;
        if (!GpuInfo.Unknown && !GpuInfo.HasNvidiaRtx)
            yield return Error("screen-fg-gpu", $"Frame generation on a monitor works from DCS's DLSS, which needs an NVIDIA RTX graphics card; this PC has {GpuInfo.Names}.");
        else if (profile.ScreenFrameGenOutput == ScreenFrameGenOutput.Nvidia)
        {
            if (GpuInfo.OnlyRtx20Or30) yield return Error("screen-fg-gpu", $"NVIDIA's frame generation needs an RTX 40 or 50 card; this PC has {GpuInfo.Names}. Choose FidelityFX.");
            else if (profile.ScreenFrameGenFactor is 3 or 4 && GpuInfo.OnlyRtx20To40) yield return Error("screen-fg-factor", $"3× and 4× need an RTX 50 card; this PC has {GpuInfo.Names}. Choose 2×.");
        }
        if (readFiles)
        {
            string? problem = null;
            try { Locate(profile.ScreenEngineDirectory, profile.ScreenFrameGenOutput); }
            catch (InvalidDataException e) { problem = e.Message; }
            if (problem is not null) yield return Error("screen-engine", problem);
        }
        if (profile.NeuralRendering && VramAdvice.IsLow(GpuInfo.DcsAdapter?.MemoryBytes))
            yield return new("screen-fg-vram", IssueSeverity.Warning, "Frame generation and DLSS 5 both need video memory. If DCS stutters, lower DLSS 5's Working scale or turn one of them off.");
    }

    /// <summary>What happens to another program's dxgi.dll with this profile, for the check that names it.</summary>
    internal static string DxgiNote(VrProfile profile, ForeignDxgi dxgi, string name)
    {
        var start = $"DCS's bin folder has a dxgi.dll from {name} ({dxgi.Path}). Frame generation on a monitor needs that file name, so Launch DCS backs it up and ";
        return start + (IsOptiScaler(dxgi.Product) ? $"sets it aside: {name} does the same work, and two of them in one DCS do not run together. Back to stock DCS puts it back."
            : profile.KeepOtherDxgi ? $"loads it after its own: {name} keeps working. If DCS misbehaves with both, turn off Keep existing dxgi.dll under DLSS 5."
            : $"sets it aside while this profile is applied: {name} is off in DCS until Back to stock DCS puts it back.");
    }

    /// <summary>The HUD in generated frames: DCS has to draw it after DLSS, and the engine has to leave it out.</summary>
    internal static ReadinessCheck HudCheck(VrProfile profile, bool hudAfterDlss, string optionsPath) =>
        new("hud-after-dlss", hudAfterDlss ? CheckState.Pass : CheckState.Warning, "HUD after DLSS", hudAfterDlss
            ? "autoexec.cfg draws the HUD and MFDs after DLSS." + (profile.ScreenFrameGenSharpHud ? "" : " Sharp HUD is off, so symbols can still smear in generated frames.")
            : $"The HUD and MFDs can blur in generated frames. To keep them sharper, add HUD_MFD_after_DLSS = true to {Path.Combine(Path.GetDirectoryName(Path.GetFullPath(optionsPath)) ?? "", "autoexec.cfg")} (create the file if needed).");

    /// <summary>A dxgi.dll that is itself an OptiScaler: never loaded behind the engine, which is one too.</summary>
    public static bool IsOptiScaler(string? product) => product?.Contains("OptiScaler", StringComparison.OrdinalIgnoreCase) == true || product?.Contains("OptiShade", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The settings DCS Control owns in the engine's file; everything else stays as the download has it.</summary>
    public static IReadOnlyDictionary<string, string> Values(VrProfile profile)
    {
        static string N(double value) => value.ToString(CultureInfo.InvariantCulture);
        static string B(bool value) => value ? "true" : "false";
        var values = new Dictionary<string, string>
        {
            // DCS renders in D3D11; this path hands the picture to D3D12, where frame generation runs.
            ["Upscalers.Dx11Upscaler"] = "dlss_12",
            ["FrameGen.Enabled"] = B(profile.UsesScreenEngine),
            ["FrameGen.FGInput"] = "upscaler",
            ["FrameGen.FGOutput"] = profile.ScreenFrameGenOutput == ScreenFrameGenOutput.FidelityFx ? "fsrfg" : "dlssg",
            ["FrameGen.FGNvngxReplacement"] = "None",
            ["DLSSG.InterpolationCount"] = N(profile.ScreenFramesPerRendered - 1),
            ["OptiFG.HUDFix"] = B(profile.ScreenFrameGenSharpHud),
            ["DlssNr.Enabled"] = B(profile.NeuralRendering),
            ["Plugins.LoadAsiPlugins"] = "false",
            ["Hotfix.CheckForUpdate"] = "false",
            // Its log says whether frames were generated; Back to stock DCS removes it.
            ["Log.LogToFile"] = "true"
        };
        if (!profile.NeuralRendering) return values;
        values["DlssNr.RunBeforeSR"] = B(profile.NeuralBeforeUpscaling);
        // Two other placements that would override RunBeforeSR.
        values["DlssNr.FinishedPicture"] = "false";
        values["DlssNr.DeferredDLSS"] = "false";
        values["DlssNr.WorkingScale"] = N(profile.NeuralWorkingScale);
        values["DlssNr.Intensity"] = N(profile.NeuralIntensity);
        values["DlssNr.LocalTone"] = N(profile.NeuralLocalTone);
        values["DlssNr.LocalStructure"] = N(profile.NeuralLocalStructure);
        values["DlssNr.SkinStructure"] = N(profile.NeuralSkinStructure);
        values["DlssNr.Style"] = N((int)profile.NeuralStyle);
        // 1 is the original model, 0 the one the file starts with (Faster in version 310.9).
        values["DlssNr.Preset"] = profile.NeuralModel == NeuralModel.Original ? "1" : "0";
        // The engine knows no Ctrl, Alt or Shift for this key: one with them is left out, not bound to its last key alone.
        values["DlssNr.ToggleKey"] = NeuralHotkeys.TryParse(profile.NeuralToggleKey ?? NeuralHotkeys.Default, out var key) && key is { IsOff: false, Modifiers: 0 } ? N(key.VirtualKey) : "-1";
        values["DlssNr.AutoMask"] = B(profile.NeuralAutomaticMask);
        values["DlssNr.ColourStrength"] = N(profile.NeuralColorStrength);
        values["DlssNr.TransferStrength"] = N(profile.NeuralTransferStrength);
        values["DlssNr.WhitePointScale"] = N(profile.NeuralPaperWhiteScale);
        // The edges are not left out here but squeezed: DLSS 5 sees them at half their size, the centre as it is.
        var edges = profile.NeuralMonitorArea < 100; var work = profile.NeuralMonitorArea + (100 - profile.NeuralMonitorArea) / 2.0;
        values["DlssNr.SpatialCompression"] = B(edges);
        if (edges)
        {
            foreach (var axis in new[] { "X", "Y" })
            {
                values["DlssNr.SpatialCenter" + axis] = N(profile.NeuralMonitorArea);
                values["DlssNr.SpatialWork" + axis] = N(work);
                values["DlssNr.SpatialOffset" + axis] = values["DlssNr.SpatialShift" + axis] = "0";
            }
        }
        values["InitFlags.DepthInverted"] = profile.NeuralDepth switch { NeuralDepthMode.Normal => "false", NeuralDepthMode.Reversed => "true", _ => "auto" };
        return values;
    }
}
