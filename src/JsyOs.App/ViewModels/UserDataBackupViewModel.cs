using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed class UserDataBackupViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly IUserDataBackupService _userBackupService;

    private bool _includeDocuments = true;
    private bool _includeDesktop = true;
    private bool _includePublicDesktop = true;
    private bool _includeFavorites = true;
    private string? _selectedExtraDirectory;
    private string _backupRootDirectory = string.Empty;
    private bool _overwriteExisting = true;
    private string _customRestoreRoot = string.Empty;
    private string _manifestSummary = "尚未执行备份/还原；操作完成后将在此显示 SHA-256 清单校验摘要。";

    public UserDataBackupViewModel(AppContextService ctx, IUserDataBackupService userBackupService)
    {
        _ctx = ctx;
        _userBackupService = userBackupService;

        AddExtraFolderCommand = new RelayCommand(AddExtraFolder);
        RemoveExtraFolderCommand = new RelayCommand(RemoveExtraFolder, () => !string.IsNullOrWhiteSpace(SelectedExtraDirectory));
        AddWeChatPresetCommand = new RelayCommand(AddWeChatPreset);
        AddQqPresetCommand = new RelayCommand(AddQqPreset);
        AddBrowserPresetCommand = new RelayCommand(AddBrowserPreset);
        BrowseBackupDestCommand = new RelayCommand(BrowseBackupDest);
        BrowseCustomRestoreRootCommand = new RelayCommand(BrowseCustomRestoreRoot);
        ClearCustomRestoreRootCommand = new RelayCommand(() => CustomRestoreRoot = string.Empty);
        BackupNowCommand = new AsyncRelayCommand(BackupNowAsync, () => !_ctx.IsBusy, OnError);
        RestoreBackupCommand = new AsyncRelayCommand(RestoreBackupAsync, () => !_ctx.IsBusy, OnError);
        InspectManifestCommand = new RelayCommand(InspectManifest);

        ApplySettingsToFields();
        _ctx.SettingsApplied += ApplySettingsToFields;
    }

    public ObservableCollection<string> ExtraDirectories { get; } = new();

    public bool IncludeDocuments
    {
        get => _includeDocuments;
        set => SetProperty(ref _includeDocuments, value);
    }

    public bool IncludeDesktop
    {
        get => _includeDesktop;
        set => SetProperty(ref _includeDesktop, value);
    }

    public bool IncludePublicDesktop
    {
        get => _includePublicDesktop;
        set => SetProperty(ref _includePublicDesktop, value);
    }

    public bool IncludeFavorites
    {
        get => _includeFavorites;
        set => SetProperty(ref _includeFavorites, value);
    }

    public string? SelectedExtraDirectory
    {
        get => _selectedExtraDirectory;
        set => SetProperty(ref _selectedExtraDirectory, value);
    }

    public string BackupRootDirectory
    {
        get => _backupRootDirectory;
        set => SetProperty(ref _backupRootDirectory, value);
    }

    public bool OverwriteExisting
    {
        get => _overwriteExisting;
        set => SetProperty(ref _overwriteExisting, value);
    }

    public string CustomRestoreRoot
    {
        get => _customRestoreRoot;
        set => SetProperty(ref _customRestoreRoot, value);
    }

    public string ManifestSummary
    {
        get => _manifestSummary;
        private set => SetProperty(ref _manifestSummary, value);
    }

    public string DocumentsPathPreview => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public string DesktopPathPreview => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string PublicDesktopPathPreview => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    public string FavoritesPathPreview => Environment.GetFolderPath(Environment.SpecialFolder.Favorites);

    public ICommand AddExtraFolderCommand { get; }
    public ICommand RemoveExtraFolderCommand { get; }
    public ICommand AddWeChatPresetCommand { get; }
    public ICommand AddQqPresetCommand { get; }
    public ICommand AddBrowserPresetCommand { get; }
    public ICommand BrowseBackupDestCommand { get; }
    public ICommand BrowseCustomRestoreRootCommand { get; }
    public ICommand ClearCustomRestoreRootCommand { get; }
    public ICommand BackupNowCommand { get; }
    public ICommand RestoreBackupCommand { get; }
    public ICommand InspectManifestCommand { get; }

    private void ApplySettingsToFields()
    {
        var s = _ctx.Settings;
        BackupRootDirectory = s.UserBackupDirectory;
        OverwriteExisting = s.OverwriteExistingOnBackupRestore;

        AppContextService.RunOnUi(() =>
        {
            ExtraDirectories.Clear();
            foreach (string path in s.ExtraUserBackupPaths)
            {
                if (!string.IsNullOrWhiteSpace(path) && !ExtraDirectories.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    ExtraDirectories.Add(path);
                }
            }
        });
    }

    private void AddExtraFolder()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择要纳入个人数据备份的额外目录");
        if (!string.IsNullOrWhiteSpace(dir))
        {
            AddPathIfUnique(dir);
        }
    }

    private void RemoveExtraFolder()
    {
        if (string.IsNullOrWhiteSpace(SelectedExtraDirectory)) return;
        ExtraDirectories.Remove(SelectedExtraDirectory);
    }

    private void AddWeChatPreset()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string[] candidates =
        [
            Path.Combine(docs, "WeChat Files"),
            Path.Combine(docs, "xwechat_files")
        ];
        AddPresetCandidates("微信数据目录", candidates);
    }

    private void AddQqPreset()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string[] candidates =
        [
            Path.Combine(docs, "Tencent Files")
        ];
        AddPresetCandidates("QQ 数据目录", candidates);
    }

    private void AddBrowserPreset()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(userProfile, "AppData", "Local", "Microsoft", "Edge", "User Data", "Default"),
            Path.Combine(userProfile, "AppData", "Local", "Google", "Chrome", "User Data", "Default")
        ];
        AddPresetCandidates("浏览器配置文件 (Edge/Chrome)", candidates);
    }

    private void AddPresetCandidates(string label, string[] candidates)
    {
        int added = 0;
        foreach (string path in candidates)
        {
            if (Directory.Exists(path) && AddPathIfUnique(path))
            {
                added++;
            }
        }

        if (added == 0)
        {
            bool anyExists = candidates.Any(Directory.Exists);
            _ctx.Dialogs.ShowInfo(
                label,
                anyExists
                    ? $"{label} 已在附加目录列表中。"
                    : $"未在默认路径检测到 {label}：\n{string.Join("\n", candidates)}\n\n如果您的聊天/浏览器数据放在自定义盘符，请点击“添加自定义目录”手动选择。");
        }
    }

    private bool AddPathIfUnique(string path)
    {
        string normalized = Path.GetFullPath(path.Trim());
        if (ExtraDirectories.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        ExtraDirectories.Add(normalized);
        return true;
    }

    private void BrowseBackupDest()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择个人数据备份存放目录", BackupRootDirectory);
        if (!string.IsNullOrWhiteSpace(dir)) BackupRootDirectory = dir;
    }

    private void BrowseCustomRestoreRoot()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择自定义还原目标目录 (留空则还原回原路径)", CustomRestoreRoot);
        if (!string.IsNullOrWhiteSpace(dir)) CustomRestoreRoot = dir;
    }

    private async Task BackupNowAsync()
    {
        string dest = string.IsNullOrWhiteSpace(BackupRootDirectory)
            ? _ctx.Settings.UserBackupDirectory
            : BackupRootDirectory.Trim();

        var selection = new UserDataSelection(
            IncludeDocuments,
            IncludeDesktop,
            IncludePublicDesktop,
            IncludeFavorites,
            ExtraDirectories.ToList(),
            dest,
            OverwriteExisting);

        bool dryRun = _ctx.DryRunMode;
        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _userBackupService.BackupAsync(selection, dryRun, progress);
            UpdateManifestSummary(dest, result);
            _ctx.ReportResult(result, "个人数据备份");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private async Task RestoreBackupAsync()
    {
        string backupRoot = string.IsNullOrWhiteSpace(BackupRootDirectory)
            ? _ctx.Settings.UserBackupDirectory
            : BackupRootDirectory.Trim();
        string? customTarget = string.IsNullOrWhiteSpace(CustomRestoreRoot)
            ? null
            : CustomRestoreRoot.Trim();

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            string targetDesc = customTarget ?? "原始备份路径 (我的文档 / 桌面 / 收藏夹 / 附加目录)";
            bool ok = _ctx.Dialogs.Confirm(
                "确认还原个人数据备份",
                $"备份源目录: {backupRoot}\n" +
                $"还原目标: {targetDesc}\n" +
                $"覆盖同名文件: {(OverwriteExisting ? "是" : "否")}\n\n" +
                "还原过程将自动校验 backup_manifest.json 中的 SHA-256 哈希值。",
                "开始还原",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _userBackupService.RestoreAsync(backupRoot, customTarget, OverwriteExisting, dryRun, progress);
            UpdateManifestSummary(backupRoot, result);
            _ctx.ReportResult(result, "个人数据还原");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void InspectManifest()
    {
        string backupRoot = string.IsNullOrWhiteSpace(BackupRootDirectory)
            ? _ctx.Settings.UserBackupDirectory
            : BackupRootDirectory.Trim();
        string manifestPath = Path.Combine(backupRoot, "backup_manifest.json");
        if (!File.Exists(manifestPath))
        {
            _ctx.Dialogs.ShowInfo("清单文件不存在", $"未在 {backupRoot} 找到 backup_manifest.json。请先执行一次个人数据备份。");
            return;
        }

        string content = File.ReadAllText(manifestPath);
        _ctx.Dialogs.ShowTextPreview("个人数据备份 SHA-256 清单", manifestPath, content);
    }

    private void UpdateManifestSummary(string backupRoot, OperationResult result)
    {
        string manifestPath = Path.Combine(backupRoot, "backup_manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                int entryCount = 0;
                if (doc.RootElement.TryGetProperty("Entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    entryCount = entries.GetArrayLength();
                }
                else if (doc.RootElement.TryGetProperty("entries", out var entriesLower) && entriesLower.ValueKind == JsonValueKind.Array)
                {
                    entryCount = entriesLower.GetArrayLength();
                }
                else if (doc.RootElement.TryGetProperty("Files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    entryCount = files.GetArrayLength();
                }
                else if (doc.RootElement.TryGetProperty("files", out var filesLower) && filesLower.ValueKind == JsonValueKind.Array)
                {
                    entryCount = filesLower.GetArrayLength();
                }

                ManifestSummary = $"{result.Summary}\n清单路径: {manifestPath} | 已校验条目数: {entryCount} | 产生产物数: {result.ProducedArtifacts.Count}";
                return;
            }
            catch
            {
                // Fall back to summary
            }
        }
        ManifestSummary = result.Summary;
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("UserDataBackup", "Operation failed.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("个人数据备份/还原失败", ex.Message);
    }
}
