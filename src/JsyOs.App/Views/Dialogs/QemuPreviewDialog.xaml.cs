using System.Windows;
using JsyOs.App.Services;

namespace JsyOs.App.Views.Dialogs;

public partial class QemuPreviewDialog : Window
{
    public QemuPreviewDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
