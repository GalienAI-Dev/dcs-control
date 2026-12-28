using System.Globalization;

namespace DcsVr.Core;

/// <summary>DCS's frame limit and VSync for a flight on a monitor (<see cref="VrProfile.Desktop"/>, Optimizations only). They
/// have settings of their own (<see cref="VrProfile.ScreenFpsLimit"/>): the VR ones follow the headset, and stay in the
/// profile for the next VR flight. With both at their default DCS keeps the pilot's own.</summary>
public static class ScreenPacing
{
    /// <summary>What graphics.maxFPS takes in DCS (optionsDb.lua).</summary>
    public const double Lowest = 30, Highest = 300;
    /// <summary>How far <see cref="ScreenFpsLimitMode.BelowMonitor"/> stays under the refresh rate, so that G-SYNC or
    /// FreeSync keeps pacing the picture instead of VSync or tearing.</summary>
    public const double Margin = 3;

    /// <summary>The primary monitor's refresh rate as Windows reports it now; replaceable for tests.</summary>
    public static Func<double?> Monitor { get; set; } = () => ReadPrimary(new WindowsDisplayModes());

    /// <summary>Null when no display can be read, or for 0 and 1, which stand for "the hardware's default".</summary>
    internal static double? ReadPrimary(IDisplayModes displays) =>
        displays.PrimaryDevice() is { } device && displays.Current(device) is { Refresh: > 1 } mode ? mode.Refresh : null;

    /// <summary>The limit Launch DCS writes, or null to leave DCS's own: for a VR profile, with Keep, and while the monitor's
    /// refresh rate cannot be read. The setting is about the frames shown: with generated frames DCS renders only its share
    /// of them, and the engine adds the others after DCS's own limit.</summary>
    public static double? RequestedCap(VrProfile profile) => ShownCap(profile) is not { } shown ? null
        : profile.ScreenFramesPerRendered is > 1 and var frames ? Math.Clamp(Math.Round(shown / frames, 1), Lowest, Highest) : shown;

    private static double? ShownCap(VrProfile profile) => !profile.Desktop ? null : profile.ScreenFpsLimit switch
    {
        ScreenFpsLimitMode.MatchMonitor => Monitor() is { } hz ? Math.Clamp(hz, Lowest, Highest) : null,
        ScreenFpsLimitMode.BelowMonitor => Monitor() is { } hz ? Math.Clamp(hz - Margin, Lowest, Highest) : null,
        ScreenFpsLimitMode.Custom => profile.ScreenFpsCap,
        _ => null
    };

    public static bool FollowsMonitor(VrProfile profile) => profile.Desktop && profile.ScreenFpsLimit is ScreenFpsLimitMode.MatchMonitor or ScreenFpsLimitMode.BelowMonitor;

    /// <summary>Why the applied limit no longer fits the monitor, or null. A refresh rate that cannot be read now is no
    /// reason: the applied limit stays.</summary>
    internal static string? CapOutOfDate(VrProfile draft, double? installed)
    {
        if (!FollowsMonitor(draft) || RequestedCap(draft) is not { } wanted) return null;
        return installed is { } had && Math.Abs(had - wanted) <= 0.01 ? null
            : installed is null ? "the monitor's refresh rate is known now" : "the monitor's refresh rate changed";
    }

    /// <summary>The limit's lines on the Checks list. Nothing with Keep and no second limit in autoexec.cfg.</summary>
    public static IReadOnlyList<ReadinessCheck> Checks(VrProfile profile, InventorySnapshot inventory)
    {
        var checks = new List<ReadinessCheck>();
        if (!profile.Desktop) return checks;
        var cap = RequestedCap(profile);
        if (profile.ScreenFpsLimit != ScreenFpsLimitMode.Preserve)
            checks.Add(cap is { } fps
                ? new("screen-fps-cap", CheckState.Pass, "DCS frame limit", string.Create(CultureInfo.InvariantCulture, $"Set to {fps:0.###} FPS at launch. Your original value is backed up and comes back with Back to stock DCS."))
                : new("screen-fps-cap", CheckState.Warning, "DCS frame limit", "Windows does not report the monitor's refresh rate now, so DCS keeps its own limit. Choose Custom to set one yourself."));
        if (inventory.AutoexecPath is not null && inventory.AutoexecMaxFps is { } second)
            checks.Add(new("autoexec-pacing", CheckState.Warning, "autoexec.cfg frame limit", "DCS's autoexec.cfg sets max_fps = " + second + ", a second frame limit that can hold DCS back. DCS Control leaves this file as it is: check that line yourself."));
        return checks;
    }
}
