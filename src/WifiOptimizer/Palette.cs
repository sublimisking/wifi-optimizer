using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace WifiOptimizer;

public static class Palette
{
    public static bool Light { get; } =
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 1;

    private static readonly (string Name, string Dark, string Light)[] Colors =
    [
        ("Page", "#1A2330", "#EDF2F7"),
        ("Panel", "#222E3D", "#FFFFFF"),
        ("Raise", "#304156", "#DDE7F1"),
        ("Line", "#3B4B60", "#CBD8E5"),
        ("Text", "#EDF2F7", "#16212E"),
        ("Muted", "#A3B4C7", "#50637A"),
        ("Accent", "#7DB7F5", "#1B62BF"),
        ("OnAccent", "#0F1825", "#FFFFFF"),
        ("Good", "#5FD0A0", "#0B7350"),
        ("Fair", "#F2C15B", "#855500"),
        ("Bad", "#FF8F80", "#BC3425"),
    ];

    public static void Apply(ResourceDictionary target)
    {
        foreach (var (name, dark, light) in Colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Light ? light : dark));
            brush.Freeze();
            target[name] = brush;
        }
    }
}
