extern alias JsySystem;

using System.Windows;
using System.Windows.Interop;
using JsyOs.Core.Models;
using JsySystem::JsyOs.System.Native;

namespace JsyOs.App.Services;

public sealed record ThemeDescriptor(UiTheme Theme, string DisplayName, string Description);

public static class ThemeManager
{
    private static readonly Uri DarkThemeUri = new("pack://application:,,,/JsyOsStudio;component/Themes/FluentColorsDark.xaml", UriKind.Absolute);
    private static readonly Uri LightThemeUri = new("pack://application:,,,/JsyOsStudio;component/Themes/FluentColorsLight.xaml", UriKind.Absolute);
    private static readonly Uri CompactClassicThemeUri = new("pack://application:,,,/JsyOsStudio;component/Themes/ThemeCompactClassic.xaml", UriKind.Absolute);
    private static readonly Uri HighContrastGraphiteThemeUri = new("pack://application:,,,/JsyOsStudio;component/Themes/ThemeHighContrastGraphite.xaml", UriKind.Absolute);

    public static IReadOnlyList<ThemeDescriptor> AvailableThemes { get; } =
    [
        new ThemeDescriptor(UiTheme.Dark, "Windows 深色 (Dark)", "现代 Windows 11 深色质感，适合长时间维护作业"),
        new ThemeDescriptor(UiTheme.Light, "Windows 浅色 (Light)", "清爽明亮的常规桌面风格，层次分明"),
        new ThemeDescriptor(UiTheme.CompactClassic, "紧凑经典 (Compact Classic)", "高信息密度 Win32 工具风格，直角边框与紧凑行高"),
        new ThemeDescriptor(UiTheme.HighContrastGraphite, "高对比度石墨 (Graphite)", "低眩光深石墨底色与高对比度边框文字，便于强光/PE 观察")
    ];

    public static UiTheme CurrentTheme { get; private set; } = UiTheme.Dark;
    public static bool CurrentUseMica { get; private set; } = true;

    public static string GetDisplayName(UiTheme theme) =>
        AvailableThemes.FirstOrDefault(t => t.Theme == theme)?.DisplayName ?? theme.ToString();

    public static Uri GetThemeUri(UiTheme theme) => theme switch
    {
        UiTheme.Light => LightThemeUri,
        UiTheme.CompactClassic => CompactClassicThemeUri,
        UiTheme.HighContrastGraphite => HighContrastGraphiteThemeUri,
        _ => DarkThemeUri
    };

    public static void ApplyTheme(UiTheme theme, bool useMica)
    {
        CurrentTheme = theme;
        CurrentUseMica = useMica;

        var app = Application.Current;
        if (app is null) return;

        var dicts = app.Resources.MergedDictionaries;
        var existingTheme = dicts.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("FluentColorsDark", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("FluentColorsLight", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("ThemeCompactClassic", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("ThemeHighContrastGraphite", StringComparison.OrdinalIgnoreCase)));

        var targetUri = GetThemeUri(theme);
        var newDict = new ResourceDictionary { Source = targetUri };

        if (existingTheme is not null)
        {
            int idx = dicts.IndexOf(existingTheme);
            dicts[idx] = newDict;
        }
        else
        {
            dicts.Insert(0, newDict);
        }

        foreach (Window win in app.Windows)
        {
            ApplyWindowDwmEffects(win, theme, useMica);
        }
    }

    public static void ApplyWindowDwmEffects(Window window, UiTheme? theme = null, bool? useMica = null)
    {
        if (window is null) return;
        UiTheme effectiveTheme = theme ?? CurrentTheme;
        bool isDark = effectiveTheme is UiTheme.Dark or UiTheme.HighContrastGraphite;
        bool effectiveMica = (useMica ?? CurrentUseMica) && effectiveTheme is UiTheme.Dark or UiTheme.Light;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            Win32Interop.EnableDwmWindowEffects(hwnd, isDark, effectiveMica);
        }
        catch
        {
            // Safe fallback if DWM attributes are unsupported in older environments.
        }
    }
}
