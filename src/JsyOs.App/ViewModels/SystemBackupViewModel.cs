using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed class SystemBackupViewModel : ObservableObject
{
    private readonly AppContextService _ctx;
    private readonly ISystemBackupService _backupService;
    private readonly IImageDeployService _imageDeployService;
    private readonly IDiskGuidResolver? _diskGuidResolver;

    private int _selectedTabIndex;
    private string _backupSourcePath = "C:\\";
    private string _backupDestinationWim = string.Empty;
    private string _backupImageName = $"Windows_Backup_{DateTime.Now:yyyyMMdd}";
    private BackupCompression _backupCompression = BackupCompression.Fast;
    private bool _backupUseWinPeOffline;

    private string _restoreSourceImage = string.Empty;
    private ImageIndexInfo? _selectedRestoreIndex;
    private string _restoreTargetPath = "C:\\";
    private bool _restoreUseWinPeOffline = true;
    private string _restoreInspectStatus = "请选择 .wim / .esd / .gho 映像文件并解析索引";

    public SystemBackupViewModel(
        AppContextService ctx,
        ISystemBackupService backupService,
        IImageDeployService imageDeployService,
        IDiskGuidResolver? diskGuidResolver = null)
    {
        _ctx = ctx;
        _backupService = backupService;
        _imageDeployService = imageDeployService;
        _diskGuidResolver = diskGuidResolver;

        BrowseBackupSourceFolderCommand = new RelayCommand(BrowseBackupSourceFolder);
        BrowseBackupDestWimCommand = new RelayCommand(BrowseBackupDestWim);
        PreviewBackupPlanCommand = new AsyncRelayCommand(PreviewBackupPlanAsync, () => !_ctx.IsBusy, OnError);
        ExecuteBackupCommand = new AsyncRelayCommand(ExecuteBackupAsync, () => !_ctx.IsBusy, OnError);

        BrowseRestoreSourceImageCommand = new RelayCommand(BrowseRestoreSourceImage);
        InspectRestoreImageCommand = new AsyncRelayCommand(InspectRestoreImageAsync, () => !_ctx.IsBusy && !string.IsNullOrWhiteSpace(RestoreSourceImage), OnError);
        BrowseRestoreTargetFolderCommand = new RelayCommand(BrowseRestoreTargetFolder);
        PreviewRestorePlanCommand = new AsyncRelayCommand(PreviewRestorePlanAsync, () => !_ctx.IsBusy, OnError);
        ExecuteRestoreCommand = new AsyncRelayCommand(ExecuteRestoreAsync, () => !_ctx.IsBusy, OnError);

        ApplySettingsToFields();
        _ctx.SettingsApplied += ApplySettingsToFields;
        _ctx.DisksUpdated += SyncVolumePresets;
    }

    public ObservableCollection<string> VolumePresets { get; } = new() { "C:\\" };
    public ObservableCollection<ImageIndexInfo> RestoreIndexes { get; } = new();
    public IReadOnlyList<BackupCompression> CompressionModes { get; } = Enum.GetValues<BackupCompression>();

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public string BackupSourcePath
    {
        get => _backupSourcePath;
        set => SetProperty(ref _backupSourcePath, value);
    }

    public string BackupDestinationWim
    {
        get => _backupDestinationWim;
        set => SetProperty(ref _backupDestinationWim, value);
    }

    public string BackupImageName
    {
        get => _backupImageName;
        set => SetProperty(ref _backupImageName, value);
    }

    public BackupCompression BackupCompression
    {
        get => _backupCompression;
        set => SetProperty(ref _backupCompression, value);
    }

    public bool BackupUseWinPeOffline
    {
        get => _backupUseWinPeOffline;
        set => SetProperty(ref _backupUseWinPeOffline, value);
    }

    public string RestoreSourceImage
    {
        get => _restoreSourceImage;
        set => SetProperty(ref _restoreSourceImage, value);
    }

    public ImageIndexInfo? SelectedRestoreIndex
    {
        get => _selectedRestoreIndex;
        set => SetProperty(ref _selectedRestoreIndex, value);
    }

    public string RestoreTargetPath
    {
        get => _restoreTargetPath;
        set => SetProperty(ref _restoreTargetPath, value);
    }

    public bool RestoreUseWinPeOffline
    {
        get => _restoreUseWinPeOffline;
        set => SetProperty(ref _restoreUseWinPeOffline, value);
    }

    public string RestoreInspectStatus
    {
        get => _restoreInspectStatus;
        private set => SetProperty(ref _restoreInspectStatus, value);
    }

    public ICommand BrowseBackupSourceFolderCommand { get; }
    public ICommand BrowseBackupDestWimCommand { get; }
    public ICommand PreviewBackupPlanCommand { get; }
    public ICommand ExecuteBackupCommand { get; }

    public ICommand BrowseRestoreSourceImageCommand { get; }
    public ICommand InspectRestoreImageCommand { get; }
    public ICommand BrowseRestoreTargetFolderCommand { get; }
    public ICommand PreviewRestorePlanCommand { get; }
    public ICommand ExecuteRestoreCommand { get; }

    public void Initialize()
    {
        SyncVolumePresets();
    }

    private void ApplySettingsToFields()
    {
        var s = _ctx.Settings;
        BackupCompression = s.BackupCompression;
        if (string.IsNullOrWhiteSpace(BackupDestinationWim))
        {
            BackupDestinationWim = Path.Combine(s.SystemBackupDirectory, $"sys_backup_{DateTime.Now:yyyyMMdd}.wim");
        }
    }

    private void SyncVolumePresets()
    {
        var disks = _ctx.Disks.ToList();
        AppContextService.RunOnUi(() =>
        {
            VolumePresets.Clear();
            foreach (var disk in disks)
            {
                if (disk.IsRemovable) continue;
                foreach (var vol in disk.Volumes)
                {
                    if (string.IsNullOrWhiteSpace(vol.DriveLetter)) continue;
                    string root = $"{vol.DriveLetter.TrimEnd('\\', ':')}:\\";
                    if (!VolumePresets.Contains(root))
                    {
                        VolumePresets.Add(root);
                    }
                }
            }
            if (VolumePresets.Count == 0)
            {
                VolumePresets.Add("C:\\");
            }
        });
    }

    private void BrowseBackupSourceFolder()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择要备份的源分区或目录", BackupSourcePath);
        if (!string.IsNullOrWhiteSpace(dir)) BackupSourcePath = dir;
    }

    private void BrowseBackupDestWim()
    {
        string? file = _ctx.Dialogs.PickSaveFile(
            "保存系统备份 WIM 映像",
            "Windows 映像 (*.wim)|*.wim",
            ".wim",
            $"sys_backup_{DateTime.Now:yyyyMMdd_HHmm}.wim",
            _ctx.Settings.SystemBackupDirectory);
        if (!string.IsNullOrWhiteSpace(file)) BackupDestinationWim = file;
    }

    private SystemBackupRequest BuildBackupRequest() => new(
        BackupSourcePath.Trim(),
        BackupDestinationWim.Trim(),
        string.IsNullOrWhiteSpace(BackupImageName) ? "Windows_Backup" : BackupImageName.Trim(),
        BackupCompression,
        BackupUseWinPeOffline,
        _ctx.Settings.WorkingDirectory);

    private async Task PreviewBackupPlanAsync()
    {
        var plan = await _backupService.PreviewBackupAsync(BuildBackupRequest());
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    private async Task ExecuteBackupAsync()
    {
        var req = BuildBackupRequest();
        var plan = await _backupService.PreviewBackupAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("备份参数受阻", plan.BlockingReason ?? "请检查源路径与目标 WIM 路径。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认执行系统备份",
                $"源路径: {req.SourcePathOrVolume}\n" +
                $"目标 WIM: {req.DestinationWimPath}\n" +
                $"压缩级别: {req.Compression}\n" +
                $"模式: {(req.UseWinPeOfflineHandoff ? "WinPE 离线备份任务" : "在线 DISM 捕获")}\n\n" +
                "确定开始执行吗？",
                "开始备份",
                isDanger: false);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _backupService.BackupAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "系统备份");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void BrowseRestoreSourceImage()
    {
        string? file = _ctx.Dialogs.PickOpenFile(
            "选择用于还原的备份映像 (.wim / .esd / .gho)",
            "系统映像 (*.wim;*.esd;*.gho)|*.wim;*.esd;*.gho|所有文件 (*.*)|*.*",
            _ctx.Settings.SystemBackupDirectory);
        if (!string.IsNullOrWhiteSpace(file))
        {
            RestoreSourceImage = file;
        }
    }

    public async Task InspectRestoreImageAsync()
    {
        if (string.IsNullOrWhiteSpace(RestoreSourceImage)) return;
        _ctx.IsBusy = true;
        _ctx.SetProgress("系统还原", 25, "正在解析备份映像索引...");
        try
        {
            var meta = await _imageDeployService.InspectImageAsync(RestoreSourceImage.Trim());
            AppContextService.RunOnUi(() =>
            {
                RestoreInspectStatus = meta.ValidationMessage;
                RestoreIndexes.Clear();
                foreach (var idx in meta.Images)
                {
                    RestoreIndexes.Add(idx);
                }
                SelectedRestoreIndex = RestoreIndexes.FirstOrDefault();
            });
            _ctx.SetProgress("系统还原", 100, meta.ValidationMessage);
            _ctx.RefreshLogs();
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void BrowseRestoreTargetFolder()
    {
        string? dir = _ctx.Dialogs.PickFolder("选择还原目标分区或目录", RestoreTargetPath);
        if (!string.IsNullOrWhiteSpace(dir)) RestoreTargetPath = dir;
    }

    private SystemRestoreRequest BuildRestoreRequest() => new(
        RestoreSourceImage.Trim(),
        SelectedRestoreIndex?.Index ?? 1,
        RestoreTargetPath.Trim(),
        RestoreUseWinPeOffline,
        _ctx.Settings.WorkingDirectory);

    private async Task PreviewRestorePlanAsync()
    {
        var plan = await _backupService.PreviewRestoreAsync(BuildRestoreRequest());
        _ctx.Dialogs.ShowPlanPreview(plan with { DryRun = _ctx.DryRunMode });
    }

    private async Task ExecuteRestoreAsync()
    {
        var req = BuildRestoreRequest();
        var plan = await _backupService.PreviewRestoreAsync(req);
        if (!plan.CanExecute)
        {
            _ctx.Dialogs.ShowError("还原参数受阻", plan.BlockingReason ?? "请检查源映像与目标路径。");
            return;
        }

        bool dryRun = _ctx.DryRunMode;
        if (!dryRun)
        {
            bool ok = _ctx.Dialogs.Confirm(
                "确认执行系统还原",
                $"源映像: {req.SourceImagePath} (Index {req.ImageIndex})\n" +
                $"目标位置: {req.TargetPathOrVolume}\n" +
                $"模式: {(req.UseWinPeOfflineHandoff ? "生成 WinPE 离线还原任务 (安全)" : "立即 DISM /Apply-Image 写入")}\n\n" +
                "目标目录内的同名系统文件可能被覆盖，确定继续吗？",
                "确认还原",
                isDanger: true);
            if (!ok) return;
        }

        _ctx.IsBusy = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => _ctx.SetProgress(p.Stage, p.Percentage, p.Message));
            var result = await _backupService.RestoreAsync(req, dryRun, progress);
            _ctx.ReportResult(result, "系统还原");
        }
        finally
        {
            _ctx.IsBusy = false;
        }
    }

    private void OnError(Exception ex)
    {
        _ctx.Log.Error("SystemBackup", "Operation failed.", ex);
        _ctx.RefreshLogs();
        _ctx.Dialogs.ShowError("系统备份与还原失败", ex.Message);
    }
}
