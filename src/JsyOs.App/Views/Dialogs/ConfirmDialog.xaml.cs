using System.Windows;
using JsyOs.App.Services;

namespace JsyOs.App.Views.Dialogs;

public partial class ConfirmDialog : Window
{
    public string DialogTitle { get; }
    public string Message { get; }
    public string ConfirmButtonText { get; }

    public ConfirmDialog(string title, string message, string confirmButtonText = "确认执行", bool isDanger = false)
    {
        DialogTitle = title;
        Message = message;
        ConfirmButtonText = confirmButtonText;
        DataContext = this;
        InitializeComponent();

        ConfirmBtn.Style = (Style)FindResource(isDanger ? "DangerButton" : "PrimaryAccentButton");
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
