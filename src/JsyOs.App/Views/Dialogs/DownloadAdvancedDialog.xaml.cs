using System.Windows;
using JsyOs.App.Services;

namespace JsyOs.App.Views.Dialogs;

public partial class DownloadAdvancedDialog : Window
{
    public DownloadAdvancedDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
