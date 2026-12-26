using System.Windows;
using JsyOs.App.Services;
using JsyOs.App.ViewModels;

namespace JsyOs.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        SourceInitialized += (_, _) => ThemeManager.ApplyWindowDwmEffects(this);
        Loaded += async (_, _) => await _viewModel.InitializeAsync();
    }
}
