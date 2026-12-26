using System.Collections.ObjectModel;
using System.Windows;
using JsyOs.App.Services;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.App.ViewModels;

public sealed class AppContextService : ObservableObject
{
    private readonly ILogService _log;
    private readonly ISettingsService _settingsService;

    private bool _isBusy;
    private double _progressPercentage;
    private string _statusMessage = "就绪";
    private bool _dryRunMode;
    private bool _isAdmin;
    private SystemOverview? _systemOverview;
    private BcdStoreSnapshot? _bcdSnapshot;

    public AppContextService(ILogService log, ISettingsService settingsService, IDialogService dialogs)
    {
        _log = log;
        _settingsService = settingsService;
        Dialogs = dialogs;
        _dryRunMode = settingsService.Current.DryRunMode;
    }

    public ILogService Log => _log;
    public ISettingsService SettingsService => _settingsService;
    public IDialogService Dialogs { get; }
    public AppSettings Settings => _settingsService.Current;

    public ObservableCollection<string> LogLines { get; } = new();
    public ObservableCollection<DiskInfo> Disks { get; } = new();

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public double ProgressPercentage
    {
        get => _progressPercentage;
        set => SetProperty(ref _progressPercentage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public bool DryRunMode
    {
        get => _dryRunMode;
        set
        {
            if (SetProperty(ref _dryRunMode, value))
            {
                Settings.DryRunMode = value;
            }
        }
    }

    public string WorkspacePath => string.IsNullOrWhiteSpace(Settings.WorkingDirectory)
        ? AppPaths.DefaultWorkspaceDir
        : Settings.WorkingDirectory;

    public bool IsAdmin
    {
        get => _isAdmin;
        set => SetProperty(ref _isAdmin, value);
    }

    public SystemOverview? SystemOverview
    {
        get => _systemOverview;
        set => SetProperty(ref _systemOverview, value);
    }

    public BcdStoreSnapshot? BcdSnapshot
    {
        get => _bcdSnapshot;
        set => SetProperty(ref _bcdSnapshot, value);
    }

    public event Action? SettingsApplied;
    public event Action? BcdUpdated;
    public event Action? DisksUpdated;
    public event Action? ModeChanged;

    public void NotifySettingsApplied()
    {
        DryRunMode = Settings.DryRunMode;
        ThemeManager.ApplyTheme(Settings.UiTheme, Settings.UseMicaBackdrop);
        SettingsApplied?.Invoke();
    }

    public void NotifyModeChanged()
    {
        ModeChanged?.Invoke();
    }

    public void UpdateBcdSnapshot(BcdStoreSnapshot snapshot)
    {
        BcdSnapshot = snapshot;
        BcdUpdated?.Invoke();
    }

    public void UpdateDisks(IReadOnlyList<DiskInfo> disks)
    {
        RunOnUi(() =>
        {
            Disks.Clear();
            foreach (var d in disks)
            {
                Disks.Add(d);
            }
        });
        DisksUpdated?.Invoke();
    }

    public void SetProgress(string stage, double percentage, string message)
    {
        RunOnUi(() =>
        {
            ProgressPercentage = Math.Clamp(percentage, 0, 100);
            StatusMessage = string.IsNullOrWhiteSpace(stage) ? message : $"[{stage}] {message}";
        });
    }

    public void RefreshLogs()
    {
        var lines = _log.ReadRecentLines(250);
        RunOnUi(() =>
        {
            LogLines.Clear();
            foreach (string line in lines)
            {
                LogLines.Add(line);
            }
        });
    }

    public void ReportResult(OperationResult result, string title)
    {
        if (result.Success)
        {
            _log.Info(title, result.Summary);
            SetProgress(title, 100, result.Summary);
            RefreshLogs();
            Dialogs.ShowInfo(title, result.Summary);
        }
        else
        {
            string msg = string.IsNullOrWhiteSpace(result.ErrorDetail)
                ? result.Summary
                : $"{result.Summary}\n\n详细信息：{result.ErrorDetail}";
            _log.Error(title, msg);
            SetProgress(title, 0, result.Summary);
            RefreshLogs();
            Dialogs.ShowError(title, msg);
        }
    }

    public static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }
}
