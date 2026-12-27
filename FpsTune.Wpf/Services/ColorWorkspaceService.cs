using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal static class ColorWorkspaceService
{
    internal static string Apply(string identity, ScreenColorSettings settings, bool iccMode,
        IccFilterPreset? preset, string? file, int? vibrance, bool applyScreen = true, bool restoreIcc = false,
        bool startNewBaselineOnDrift = true, bool perApp = false)
    {
        settings.Validate();
        using var gate = SystemMutationGate.Acquire();
        FilterWriteGuard.RequireDesktop(identity);
        DisplayTopology.Require(identity);
        if (iccMode)
        {
            var state = IccFilterService.GetState(identity);
            if (!state.CanApply) throw new InvalidOperationException(state.UnsupportedReason);
            if (preset is null && file is null) throw new InvalidOperationException(Str.T("Str.ColorSelectIcc"));
        }
        var filter = iccMode && (applyScreen || perApp) ? ReadFilterCurves(file) : null;
        var hasCalibration = filter is { EncodedRamp: true, IsIdentity: false };
        string? calibrationUnavailable = null;
        if (applyScreen || perApp && hasCalibration)
        {
            var state = ScreenColorService.GetState(identity);
            if (state.Supported) applyScreen = true;
            else if (applyScreen) throw new InvalidOperationException(state.Detail);
            else calibrationUnavailable = state.Detail;
        }
        var vibranceUnavailable = false;
        if (vibrance is not null && !DigitalVibranceService.GetState(identity).Supported)
        {
            if (!perApp || !iccMode && !applyScreen)
                throw new InvalidOperationException(Str.T("Str.DisplayDvcUnavailable"));
            vibranceUnavailable = true;
            vibrance = null;
        }
        restoreIcc &= !iccMode;
        if (!iccMode && !applyScreen && vibrance is null && !restoreIcc)
            throw new InvalidOperationException(Str.T("Str.ColorReadFailed"));
        var outcomes = new List<string>();
        try
        {
            if (restoreIcc && IccFilterService.Restore(identity))
                outcomes.Add("ICC: " + Str.T("Str.ColorRestored"));
            if (iccMode)
            {
                var name = file is not null ? IccFilterService.ApplyFromFile(file, identity, startNewBaselineOnDrift)
                    : IccFilterService.Apply(preset!.Value, identity, startNewBaselineOnDrift);
                outcomes.Add(Str.T("Str.IccApplied", System.IO.Path.GetFileName(name)));
            }
            if (applyScreen)
            {
                // 将 ICC 的 vcgt 校准表并入游戏可用的显示曲线。
                ScreenColorService.Apply(settings, identity, startNewBaselineOnDrift, preserveIcc: iccMode || perApp, filter: filter);
                outcomes.Add(Str.T("Str.ColorApplied"));
                // 只有真的折了校准 ramp（vcgt）才敢说「曲线已并入屏幕」；
                // 外部 ICC 若没有 vcgt，就只能关联——那类文件对游戏没有可见效果，如实说出来。
                if (hasCalibration)
                    outcomes.Add(Str.T("Str.ColorFilterCurveApplied"));
                else if (iccMode && file is not null)
                    outcomes.Add(Str.T("Str.ColorIccNoCalibration"));
            }
            if (vibrance is { } percent)
            {
                DigitalVibranceService.SetPercent(percent, identity, startNewBaselineOnDrift);
                outcomes.Add(Str.T("Str.ColorVibranceApplied", percent));
            }
            if (calibrationUnavailable is not null) outcomes.Add(calibrationUnavailable);
            if (vibranceUnavailable) outcomes.Add(Str.T("Str.DisplayDvcUnavailable"));
            return string.Join("\n", outcomes);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(string.Join("\n", outcomes.Append(Str.T("Str.ColorWorkspaceFailed", ex.Message))), ex);
        }
    }
    /// <summary>读取要折进屏幕曲线的校准表（vcgt）；读不到或不是校准表就按「没有」处理，不阻断写入。</summary>
    private static IccCurves? ReadFilterCurves(string? file)
    {
        try
        {
            // 内置预设不折：它的 vcgt 与 ForPreset 的画面参数是同一条曲线，折两遍就套了两次。
            // 外部 .icc 才有必要折——那里没有参数可用，vcgt 是唯一能让游戏看见的东西。
            return file is null ? null : IccCurveReader.TryRead(System.IO.File.ReadAllBytes(file));
        }
        catch { return null; }
    }

    internal static string Restore(string identity)
    {
        using var gate = SystemMutationGate.Acquire();
        FilterWriteGuard.RequireDesktop(identity);
        var outcomes = new List<string>(); var failed = false;
        void Restore(string name, Func<bool> action)
        {
            try { if (action()) outcomes.Add(name + ": " + Str.T("Str.ColorRestored")); }
            catch (Exception ex) { failed = true; outcomes.Add(name + ": " + ex.Message); }
        }
        Restore(Str.T("Str.ColorPanelTitle"), () => ScreenColorService.Restore(identity));
        Restore("ICC", () => IccFilterService.Restore(identity));
        Restore(Str.T("Str.VibCard"), () => DigitalVibranceService.Restore(identity));
        var text = outcomes.Count == 0 ? Str.T("Str.ColorNoBackup") : string.Join("\n", outcomes);
        if (failed) throw new InvalidOperationException(text);
        return text;
    }
}
