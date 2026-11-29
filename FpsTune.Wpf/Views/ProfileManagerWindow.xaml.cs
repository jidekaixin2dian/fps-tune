using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

/// <summary>方案列表的一行展示（名称 + 项数）。</summary>
public sealed record ProfileRow(string Name, string DisplayName, string CountText);

/// <summary>
/// 「我的方案」管理弹窗：取代原先塞在右栏 Expander 里的名称输入 + 五个小按钮。
/// 打开即见已保存方案列表，载入/导出/删除都在行内一键完成；保存当前勾选在顶部完成。
/// 载入通过 <see cref="LoadRequestedIds"/> 带回给优化页（其余操作在本窗内闭环）。
/// </summary>
public partial class ProfileManagerWindow : Window
{
    /// <summary>多个段名之间的顿号。写成转义，源码里不留中文字面量。</summary>
    private const string SectionSeparator = "\u3001";

    private readonly Func<IReadOnlyList<string>> _collectSelection;

    /// <summary>用户点了某行的「载入」后带回的优化项 id；null 表示本次没有载入动作。</summary>
    public IReadOnlyList<string>? LoadRequestedIds { get; private set; }

    public ProfileManagerWindow(Func<IReadOnlyList<string>> collectSelection)
    {
        InitializeComponent();
        _collectSelection = collectSelection;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
        RefreshSummary();
        RefreshList();
        ProfileNameBox.Focus();
    }

    private void RefreshSummary()
        => SelectionSummaryText.Text = Str.T("Str.ProfileCurrentSelection", _collectSelection().Count);

    private void RefreshList()
    {
        var profiles = ProfileStore.Load();
        EmptyHint.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProfileList.ItemsSource = profiles
            .Select(p => new ProfileRow(p.Name, p.Name, Describe(p)))
            .ToList();
    }

    /// <summary>一行里说清这条方案都存了什么：优化项数 + 系统设置段。</summary>
    private static string Describe(OptProfile profile)
    {
        var parts = new List<string>(2);
        if (profile.Ids.Count > 0)
            parts.Add(Str.T("Str.ProfileItemsCount", profile.Ids.Count));
        var sections = profile.Extras?.SectionLabels() ?? [];
        if (sections.Count > 0)
            parts.Add(string.Join(SectionSeparator, sections));
        return parts.Count == 0 ? Str.T("Str.ProfileBroken", profile.Name) : string.Join(" · ", parts);
    }

    private void ProfileNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Save_Click(sender, e);
            e.Handled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = ProfileNameBox.Text.Trim();
        if (name.Length == 0)
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.EnterProfileName"));
            return;
        }
        var ids = _collectSelection().ToList();
        var extras = IncludeSystemCheck.IsChecked == true ? ProfileCapture.Capture(AppState.GamePath) : null;
        if (extras is not null && extras.IsEmpty)
            extras = null;
        if (IncludeSystemCheck.IsChecked == true && extras is null && ids.Count > 0)
        {
            // 勾了却什么都没抓到：说清这次只存了哪部分，别让用户以为声音和显卡也进了方案。
            DialogService.Info(Str.T("Str.Profiles"), Str.T("Str.ProfileSystemEmpty"));
        }
        if (ids.Count == 0 && extras is null)
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.NoItemsSelected"));
            return;
        }

        var profiles = ProfileStore.Load();
        if (profiles.Any(p => p.Name == name)
            && !DialogService.Confirm(Str.T("Str.Profiles"), Str.T("Str.ProfileOverwriteConfirm", name), danger: true))
            return;
        profiles.RemoveAll(p => p.Name == name);
        profiles.Add(new OptProfile(name, ids, extras));
        if (!ProfileStore.TrySave(profiles, out var error))
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ProfileSaveFailed", error ?? ""));
            return;
        }
        RefreshList();
        RefreshSummary();
    }

    private async void LoadRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProfileRow row)
            return;
        var hit = ProfileStore.Load().FirstOrDefault(p => p.Name == row.Name);
        if (hit is null || (hit.Ids.Count == 0 && (hit.Extras is null || hit.Extras.IsEmpty)))
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ProfileBroken", row.Name));
            RefreshList();
            return;
        }
        if (hit.Extras is { IsEmpty: false } extras)
        {
            // 系统段有副作用（会切分辨率、改显卡配置），先讲清要动什么再执行。
            var labels = string.Join(SectionSeparator, extras.SectionLabels());
            if (DialogService.Confirm(Str.T("Str.Profiles"), Str.T("Str.ProfileApplySystemConfirm", labels), danger: true))
            {
                // 这一段要切分辨率、写 NVIDIA 配置、套 ICC 与振动，全在 UI 线程上会把窗口冻住；
                // 与「跟随默认输出」一样扔到线程池，期间把按钮禁掉避免连点。
                var button = sender as FrameworkElement;
                if (button is not null)
                    button.IsEnabled = false;
                try
                {
                    var steps = await Task.Run(() => ProfileApply.Run(extras, AppState.GamePath));
                    var detail = string.Join("\n", steps.Select(s => (s.Ok ? "✓ " : "· ") + s.Message));
                    DialogService.Info(Str.T("Str.Profiles"),
                        Str.T("Str.ProfileApplySystemDone") + "\n\n" + detail);
                }
                finally
                {
                    if (button is not null)
                        button.IsEnabled = true;
                }
            }
        }
        if (hit.Ids.Count == 0)
        {
            RefreshList();
            return;
        }
        LoadRequestedIds = hit.Ids;
        DialogResult = true;
    }

    private void ExportRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProfileRow row)
            return;
        var hit = ProfileStore.Load().FirstOrDefault(p => p.Name == row.Name);
        if (hit is null)
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ProfileNotFound", row.Name));
            RefreshList();
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Str.T("Str.ExportProfile"),
            Filter = Str.T("Str.ProfileFileFilter"),
            FileName = row.Name + ".fpsprofile.json"
        };
        if (dlg.ShowDialog() != true)
            return;
        try
        {
            File.WriteAllText(dlg.FileName,
                JsonSerializer.Serialize(hit, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ExportProfileFailed") + ex.Message);
        }
    }

    private void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProfileRow row)
            return;
        if (!DialogService.Confirm(Str.T("Str.Profiles"), Str.T("Str.ProfileDeleteConfirm", row.Name), danger: true))
            return;
        var profiles = ProfileStore.Load();
        profiles.RemoveAll(p => p.Name == row.Name);
        if (!ProfileStore.TrySave(profiles, out var error))
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ProfileSaveFailed", error ?? ""));
            return;
        }
        RefreshList();
        RefreshSummary();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Str.T("Str.ImportProfile"),
            Filter = Str.T("Str.ProfileImportFilter")
        };
        if (dlg.ShowDialog() != true)
            return;
        try
        {
            var hit = JsonSerializer.Deserialize<OptProfile>(File.ReadAllText(dlg.FileName, Encoding.UTF8));
            ProfileStore.ValidateImport(hit);
            if (hit is null)
                return;
            var profiles = ProfileStore.Load();
            if (profiles.Any(p => p.Name == hit.Name)
                && !DialogService.Confirm(Str.T("Str.Profiles"), Str.T("Str.ProfileOverwriteConfirm", hit.Name), danger: true))
                return;
            profiles.RemoveAll(p => p.Name == hit.Name);
            profiles.Add(hit);
            if (!ProfileStore.TrySave(profiles, out var error))
                throw new IOException(Str.T("Str.ProfileSaveFailed", error ?? ""));
            RefreshList();
            RefreshSummary();
        }
        catch (Exception ex)
        {
            DialogService.Warning(Str.T("Str.Profiles"), Str.T("Str.ProfileImportFailed", ex.Message));
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
        => Close();

    private void Header_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}

