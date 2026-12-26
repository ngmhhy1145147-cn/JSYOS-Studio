using System.IO;
using System.Text;
using System.Windows;
using JsyOs.App.ViewModels;
using JsyOs.App.Views.Dialogs;
using JsyOs.Core.Models;
using Microsoft.Win32;

namespace JsyOs.App.Services;

public interface IDialogService
{
    bool Confirm(string title, string message, string confirmButtonText = "确认执行", bool isDanger = false);
    void ShowInfo(string title, string message);
    void ShowError(string title, string message);
    void ShowPlanPreview(OperationPlan plan);
    void ShowTextPreview(string title, string subTitle, string text);
    string? PickOpenFile(string title, string filter, string? initialDirectory = null);
    string? PickSaveFile(string title, string filter, string defaultExt, string? defaultFileName = null, string? initialDirectory = null);
    string? PickFolder(string title, string? initialDirectory = null);
    void ShowWinPeAdvanced(WinPeViewModel vm) { }
    void ShowDownloadAdvanced(OsReinstallViewModel vm) { }
    void ShowDeployAdvanced(OsReinstallViewModel vm) { }
    void ShowQemuPreview(UsbCreatorViewModel vm) { }
}

public sealed class DialogService : IDialogService
{
    private static Window? GetOwner() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
        ?? Application.Current?.MainWindow;

    public bool Confirm(string title, string message, string confirmButtonText = "确认执行", bool isDanger = false)
    {
        var dlg = new ConfirmDialog(title, message, confirmButtonText, isDanger)
        {
            Owner = GetOwner()
        };
        return dlg.ShowDialog() == true;
    }

    public void ShowInfo(string title, string message)
    {
        Window? owner = GetOwner();
        if (owner is not null)
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public void ShowError(string title, string message)
    {
        Window? owner = GetOwner();
        if (owner is not null)
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void ShowPlanPreview(OperationPlan plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"操作名称: {plan.OperationName}");
        sb.AppendLine($"可执行状态: {(plan.CanExecute ? "就绪 (可执行)" : $"受阻 — {plan.BlockingReason}")}");
        sb.AppendLine($"破坏性操作: {(plan.IsDestructive ? "是 (会修改系统/磁盘)" : "否")}");
        sb.AppendLine($"当前模式: {(plan.DryRun ? "模拟演练 (Dry-Run)" : "真实执行 (Live)")}");
        sb.AppendLine();

        if (plan.SafetyWarnings.Count > 0)
        {
            sb.AppendLine("=== 安全提示 / 警告 ===");
            foreach (string w in plan.SafetyWarnings)
            {
                sb.AppendLine($"  [!] {w}");
            }
            sb.AppendLine();
        }

        if (plan.TargetPaths.Count > 0)
        {
            sb.AppendLine("=== 目标路径 / 产物 ===");
            foreach (string p in plan.TargetPaths)
            {
                sb.AppendLine($"  -> {p}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("=== 计划执行命令序列 ===");
        if (plan.PlannedCommands.Count == 0)
        {
            sb.AppendLine("  (无外部命令)");
        }
        else
        {
            for (int i = 0; i < plan.PlannedCommands.Count; i++)
            {
                sb.AppendLine($"  [{i + 1}] {plan.PlannedCommands[i]}");
            }
        }

        string subTitle = plan.CanExecute
            ? (plan.DryRun ? "演练模式预览：不会对生产磁盘或引导区造成破坏性修改。" : "请仔细核对以下计划命令与目标路径。")
            : $"执行受阻：{plan.BlockingReason}";

        ShowTextPreview($"命令计划预览 — {plan.OperationName}", subTitle, sb.ToString());
    }

    public void ShowTextPreview(string title, string subTitle, string text)
    {
        var dlg = new PlanPreviewDialog(title, subTitle, text)
        {
            Owner = GetOwner()
        };
        dlg.ShowDialog();
    }

    public string? PickOpenFile(string title, string filter, string? initialDirectory = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }
        return dlg.ShowDialog(GetOwner()) == true ? dlg.FileName : null;
    }

    public string? PickSaveFile(string title, string filter, string defaultExt, string? defaultFileName = null, string? initialDirectory = null)
    {
        var dlg = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            DefaultExt = defaultExt,
            FileName = defaultFileName ?? string.Empty
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }
        return dlg.ShowDialog(GetOwner()) == true ? dlg.FileName : null;
    }

    public string? PickFolder(string title, string? initialDirectory = null)
    {
        var dlg = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }
        return dlg.ShowDialog(GetOwner()) == true ? dlg.FolderName : null;
    }

    public void ShowWinPeAdvanced(WinPeViewModel vm)
    {
        var dlg = new WinPeAdvancedDialog
        {
            DataContext = vm,
            Owner = GetOwner()
        };
        dlg.ShowDialog();
    }

    public void ShowDownloadAdvanced(OsReinstallViewModel vm)
    {
        var dlg = new DownloadAdvancedDialog
        {
            DataContext = vm,
            Owner = GetOwner()
        };
        dlg.ShowDialog();
    }

    public void ShowDeployAdvanced(OsReinstallViewModel vm)
    {
        var dlg = new DeployAdvancedDialog
        {
            DataContext = vm,
            Owner = GetOwner()
        };
        dlg.ShowDialog();
    }

    public void ShowQemuPreview(UsbCreatorViewModel vm)
    {
        var dlg = new QemuPreviewDialog
        {
            DataContext = vm,
            Owner = GetOwner()
        };
        dlg.ShowDialog();
    }
}
