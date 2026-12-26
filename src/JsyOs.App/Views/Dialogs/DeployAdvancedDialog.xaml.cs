using System.Windows;
using JsyOs.App.Services;

namespace JsyOs.App.Views.Dialogs;

public partial class DeployAdvancedDialog : Window
{
    public DeployAdvancedDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
