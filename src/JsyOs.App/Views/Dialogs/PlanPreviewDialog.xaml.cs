using System.Windows;
using JsyOs.App.Services;

namespace JsyOs.App.Views.Dialogs;

public partial class PlanPreviewDialog : Window
{
    public string HeaderTitle { get; }
    public string SubTitle { get; }
    public string BodyText { get; }

    public PlanPreviewDialog(string headerTitle, string subTitle, string bodyText)
    {
        HeaderTitle = headerTitle;
        SubTitle = subTitle;
        BodyText = bodyText;
        DataContext = this;
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BodyText);
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
