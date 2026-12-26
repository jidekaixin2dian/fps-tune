using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

/// <summary>备份文件列表的一行展示（P2-11）。</summary>
public sealed record BackupFileRow(string FileName, string LastWriteText, string StateText, string Kind);

public partial class BackupLogView : UserControl
{
    private readonly string _tempDir;
    private readonly string _backupDir;
    private bool _listingFiles;

    public BackupLogView()
    {
        InitializeComponent();
        _tempDir = Path.Combine(Path.GetTempPath(), "delta-tune-wpf-tmp");
        _backupDir = Path.Combine(UserDataPaths.Root, "backup");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_backupDir);

        BackupDirText.Text = _backupDir;
        TempDirText.Text = _tempDir;
        Loaded += (_, _) =>
        {
            _ = RefreshBackupListAsync();
            _ = RefreshAuditAsync();
        };
    }

    /// <summary>
    /// 备份文件状态列表（P2-11）：区分还能还原的 .json 与已消费的 .json.restored 审计文件，
    /// 避免用户误以为已用掉的备份还能再还原。目录读取在线程池，文案在 UI 线程组配。
    /// </summary>
    private async Task RefreshBackupListAsync()
    {
        if (_listingFiles)
            return;
        _listingFiles = true;
        try
        {
            var statuses = await Task.Run(BackupService.ListBackupStatuses);
            var rows = statuses.Select(s => new BackupFileRow(
                s.FileName,
                s.LastWrite.ToString("yyyy-MM-dd HH:mm"),
                !s.Valid
                    ? Str.T("Str.BackupInvalidFile")
                    : s.PendingCount > 0
                        ? Str.T("Str.BackupPendingN", s.PendingCount)
                        : s.RestoredCount > 0
                            ? Str.T("Str.BackupConsumedN", s.RestoredCount)
                            : Str.T("Str.BackupFileEmpty"),
                !s.Valid ? "invalid" : s.PendingCount > 0 ? "pending" : "consumed")).ToList();
            var scopes = await Task.Run(RecoveryCoordinator.Inventory);
            rows.AddRange(scopes.Where(scope => scope.Module != "system").Select(scope => new BackupFileRow(
                scope.Module + " / " + scope.Target, "", scope.Error ?? Str.T("Str.RecoveryPending"), scope.Error is null ? "pending" : "invalid")));
            BackupFileList.ItemsSource = rows;
            BackupEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            BackupEmptyHint.Visibility = Visibility.Visible;
            BackupFileList.ItemsSource = null;
            StatusText.Text = Str.T("Str.BackupListFailed") + ex.Message;
        }
        finally
        {
            _listingFiles = false;
        }
    }

    private void RefreshBackupList_Click(object sender, RoutedEventArgs e)
        => _ = RefreshBackupListAsync();

    private async void ListBackup_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = Str.T("Str.LoadingRestorables");
        await Run(NativeOptimizationEngine.ListRestoreAsync);
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        // 与优化页还原同款预检：待还原记录含电源/服务/HKLM 时需要管理员。
        if (!AdminHelper.IsAdministrator() && RecoveryCoordinator.NeedsAdmin())
        {
            var elevate = DialogService.Confirm(
                Str.T("Str.NeedsAdmin"),
                Str.T("Str.RestoreNeedsAdminBody"),
                confirmText: Str.T("Str.RestartAsAdminShort"),
                danger: false);
            if (elevate)
                AdminHelper.RestartAsAdministrator();
            return;
        }
        if (!DialogService.Confirm(Str.T("Str.RestoreConfirm"), Str.T("Str.ConfirmRestoreAll"), danger: true))
            return;

        StatusText.Text = Str.T("Str.Restoring");
        await Run(NativeOptimizationEngine.RestoreAsync);
    }

    private async Task Run(Func<Task<RunResult>> action)
    {
        AuditList.IsEnabled = ReviewInterruptedButton.IsEnabled = false;
        ListBackupButton.IsEnabled = false;
        RestoreAllButton.IsEnabled = false;
        LogBox.Text = Str.T("Str.Executing");
        try
        {
            var result = await action();
            LogBox.Text = result.Success
                ? result.Output
                : $"exit={result.ExitCode}\n\nSTDOUT:\n{result.Output}";
            StatusText.Text = result.Success ? Str.T("Str.OperationDone") : Str.T("Str.OperationFailed");
        }
        catch (Exception ex)
        {
            LogBox.Text = ex.ToString();
            StatusText.Text = Str.T("Str.ExecException");
        }
        finally
        {
            ListBackupButton.IsEnabled = true;
            RestoreAllButton.IsEnabled = true;
            AuditList.IsEnabled = ReviewInterruptedButton.IsEnabled = true;
            _ = RefreshAuditAsync();
            _ = RefreshBackupListAsync(); // 列表/还原之后，文件状态可能已变化
        }
    }

    // ---------- 0.2.2 M4 改动总览 + C-B 备份导出/导入 ----------

    private int _auditGeneration;
    private void RefreshAudit_Click(object sender, RoutedEventArgs e) => _ = RefreshAuditAsync();

    internal void RevealTuningRecord(string id, string path, string? plan) => _ = RefreshAuditAsync(id, path, plan);

    private async Task RefreshAuditAsync(string? id = null, string? path = null, string? plan = null)
    {
        var request = ++_auditGeneration;
        AuditFeedback.Visibility = Visibility.Collapsed;
        AuditList.ItemsSource = null;
        AuditEmptyHint.Visibility = Visibility.Visible;
        AuditEmptyHint.Text = Str.T("Str.AuditLoading");
        try
        {
            var rows = await Task.Run(ChangeAudit.CollectPending);
            if (request != _auditGeneration) return;
            AuditEmptyHint.Text = Str.T("Str.ChangeAuditEmpty");
            AuditEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var matches = rows.FirstOrDefault(r => r.MatchesTuning(id, path, plan));
            if (matches?.TargetPlanGuid is not null)
            {
                try
                {
                    var active = await Task.Run(NativePowerSettings.RequireActiveGuid);
                    if (!ChangeAudit.SamePlan(active, plan)) matches = null;
                }
                catch { matches = null; }
                if (request != _auditGeneration) return;
            }
            AuditList.ItemsSource = rows.OrderByDescending(r => ReferenceEquals(r, matches)).Select(r => new AuditVm(
                r.ItemName, Str.T("Str.AuditRowDetail", r.BackedUpAt.ToString("yyyy-MM-dd HH:mm"), r.BackupSummary),
                r.CurrentNow, r.OptimizedNow, r)).ToList();
            if (id is null || !IsLoaded || !string.Equals(path, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
            AuditFeedback.Text = matches is null ? Str.T("Str.TuneBackupMissing") : Str.T("Str.TuneBackupFound", matches.ItemName);
            AuditFeedback.Visibility = Visibility.Visible;
            AuditList.UpdateLayout();
            AuditFeedback.BringIntoView();
            if (matches is not null && AuditList.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement row)
                row.BringIntoView();
        }
        catch (Exception ex)
        {
            if (request == _auditGeneration) AuditEmptyHint.Text = PrivacyScrub.Sanitize(ex.Message);
        }
    }

    private async void RestoreOne_Click(object sender, RoutedEventArgs e)
    {
        if (!AuditList.IsEnabled || sender is not Button { DataContext: AuditVm model }) return;
        var source = model.Source;
        if (source.RequiresAdmin && !AdminHelper.IsAdministrator())
        {
            if (DialogService.Confirm(Str.T("Str.NeedsAdmin"), Str.T("Str.RestoreNeedsAdminBody"),
                confirmText: Str.T("Str.RestartAsAdminShort"))) AdminHelper.RestartAsAdministrator();
            return;
        }
        if (!DialogService.Confirm(Str.T("Str.RestoreConfirm"),
            Str.T("Str.AuditConfirmOne", source.ItemName, model.Detail, source.BackupFileName),
            danger: true, confirmText: Str.T("Str.AuditRestoreOne"))) return;

        IsEnabled = false;
        AuditFeedback.Visibility = Visibility.Visible;
        AuditFeedback.Text = Str.T("Str.Restoring2");
        string message;
        try
        {
            var file = Path.Combine(_backupDir, source.BackupFileName);
            var result = await Task.Run(() =>
            {
                using var gate = SystemMutationGate.Acquire();
                ChangeAudit.VerifyAuditTarget(source, BackupService.ReadRecords(file, requireLocalOrigin: true));
                return BackupService.RestoreOperationBackup(file, [source.ItemId]);
            });
            var definition = OptimizationCatalog.Items.First(i => i.Id == source.ItemId);
            message = result.Failures.Count > 0 ? PrivacyScrub.Sanitize(string.Join(Environment.NewLine, result.Failures))
                : result.Restored.Count == 0 ? Str.T("Str.AuditNothing")
                : Str.T(definition.Reboot ? "Str.AuditDoneReboot" : "Str.AuditDoneOne", model.Title);
            if (result.Restored.Count > 0)
            {
                GainArchiveService.MarkRestoredFromResults(result.Restored, result.Failures);
                var game = AppState.GamePath;
                (bool Optimized, string Current) state;
                try { state = await Task.Run(() => DetectionService.GetItemState(definition, game)); }
                catch (Exception) { state = (false, Str.T("Str.StatusNotDetected")); }
                if (game == AppState.GamePath)
                    AppState.Items = AppState.Items.Select(i => i.Id != source.ItemId ? i
                        : i with { Current = state.Current, Optimized = state.Optimized }).ToList();
            }
        }
        catch (Exception ex) { message = PrivacyScrub.Sanitize(ex.Message); }
        await Task.WhenAll(RefreshBackupListAsync(), RefreshAuditAsync());
        IsEnabled = true;
        AuditFeedback.Text = StatusText.Text = LogBox.Text = message;
        AuditFeedback.Visibility = Visibility.Visible;
        AuditFeedback.BringIntoView();
    }

    private async void ReviewInterrupted_Click(object sender, RoutedEventArgs e)
    {
        if (!AdminHelper.IsAdministrator() && BackupService.RestoreNeedsAdmin())
        {
            if (DialogService.Confirm(Str.T("Str.NeedsAdmin"), Str.T("Str.RestoreNeedsAdminBody"), confirmText: Str.T("Str.RestartAsAdminShort")))
                AdminHelper.RestartAsAdministrator();
            return;
        }
        IsEnabled = false;
        try
        {
            var review = await Task.Run(BackupService.ReviewInterrupted);
            if (review.Count == 0) { StatusText.Text = Str.T("Str.RecoveryReviewEmpty"); return; }
            if (!DialogService.Confirm(Str.T("Str.RecoveryReviewTitle"), Str.T("Str.RecoveryReviewBody") + "\n\n" + review.Summary,
                confirmText: Str.T("Str.RecoveryReviewConfirm"))) return;
            var count = await Task.Run(() => BackupService.ConfirmInterruptedReview(review));
            StatusText.Text = Str.T("Str.RecoveryReviewDone", count);
            await RefreshBackupListAsync();
            await RefreshAuditAsync();
        }
        catch (Exception ex) { DialogService.Warning(Str.T("Str.RecoveryReviewTitle"), ex.Message); }
        finally { IsEnabled = true; }
    }

    private async void ExportBackups_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Str.T("Str.ExportBackups"),
            Filter = "Zip|*.zip",
            FileName = $"fps-tune-backups-{DateTime.Now:yyyyMMdd-HHmm}.zip",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        IsEnabled = false;
        try
        {
            var count = await Task.Run(() => BackupService.ExportBackups(dialog.FileName));
            StatusText.Text = Str.T("Str.BackupsExported", count, dialog.FileName);
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.ExportBackups"), Str.T("Str.BackupTransferFailed", ex.Message));
        }
        finally { IsEnabled = true; }
    }

    private async void ImportBackups_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Str.T("Str.ImportBackups"),
            Filter = "Zip|*.zip",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        IsEnabled = false;
        try
        {
            var (imported, dup, invalid) = await Task.Run(() => BackupService.ImportBackups(dialog.FileName));
            StatusText.Text = Str.T("Str.BackupsImported", imported, dup, invalid);
            _ = RefreshBackupListAsync();
            await RefreshAuditAsync();
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.ImportBackups"), Str.T("Str.BackupTransferFailed", ex.Message));
        }
        finally { IsEnabled = true; }
    }

    private sealed record AuditVm(string Title, string Detail, string NowText, bool OptimizedNow, ChangeAuditRow Source);

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
        => OpenInExplorer(_backupDir);

    private void OpenTemp_Click(object sender, RoutedEventArgs e)
        => OpenInExplorer(_tempDir);

    // 与 SettingsView.OpenInExplorer 同款：UseShellExecute + 失败给上下文提示，
    // 而不是抛给全局异常框。
    private static void OpenInExplorer(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.OpenFolder"), Str.T("Str.OpenFolderFailed") + ex.Message);
        }
    }

    private void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = Str.T("Str.FilterLogText"),
            FileName = "fps-tune-log.txt"
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            System.IO.File.WriteAllText(dialog.FileName, LogBox.Text);
            DialogService.Info(Str.T("Str.AppName"), Str.T("Str.LogExported"));
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.AppName"), Str.T("Str.ExportLogFailed") + ex.Message);
        }
    }
}
