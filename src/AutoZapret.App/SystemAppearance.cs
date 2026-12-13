using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace AutoZapret.App;

public sealed record SystemAppearance(
    bool IsWindows11,
    bool IsDark,
    bool TransparencyEnabled,
    bool IsHighContrast,
    Color AccentColor)
{
    public static SystemAppearance Read()
    {
        var dark = false;
        var transparent = true;
        var accent = Color.FromRgb(0, 120, 215);
        try
        {
            using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = personalize?.GetValue("AppsUseLightTheme") is int light && light == 0;
            transparent = personalize?.GetValue("EnableTransparency") is not int enabled || enabled != 0;
            using var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("AccentColor") is int value)
            {
                var color = unchecked((uint)value);
                accent = Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        var highContrast = SystemParameters.HighContrast;
        var windows11 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        return new SystemAppearance(
            windows11,
            dark,
            windows11 && transparent && !highContrast && !SystemParameters.IsRemoteSession,
            highContrast,
            highContrast ? SystemColors.HighlightColor : accent);
    }
}

public static class SystemAppearancePalette
{
    public static void Apply(ResourceDictionary resources, SystemAppearance appearance)
    {
        var dark = appearance.IsDark;
        var modern = appearance.IsWindows11;
        var accent = appearance.AccentColor;
        var background = Parse(dark ? "#202020" : modern ? "#F3F3F3" : "#F2F2F2");
        var surface = Parse(dark ? "#2D2D2D" : "#FFFFFF");
        var input = Parse(dark ? "#252525" : "#FFFFFF");
        var text = Parse(dark ? "#F5F5F5" : "#1B1B1B");
        var muted = Parse(dark ? "#CECECE" : "#535353");
        var subtle = Parse(dark ? "#B8B8B8" : "#666666");
        var stroke = Parse(dark ? "#505050" : "#C6C6C6");
        var accentForeground = ContrastColor(accent);
        var highlight = Blend(accent, dark ? Colors.Black : Colors.White, dark ? 0.72 : 0.9);

        if (appearance.IsHighContrast)
        {
            background = SystemColors.WindowColor;
            surface = SystemColors.WindowColor;
            input = SystemColors.WindowColor;
            text = SystemColors.WindowTextColor;
            muted = SystemColors.WindowTextColor;
            subtle = SystemColors.WindowTextColor;
            stroke = SystemColors.WindowTextColor;
            accent = SystemColors.HighlightColor;
            accentForeground = SystemColors.HighlightTextColor;
            highlight = background;
        }

        SetBrush(resources, "Bg", background);
        SetBrush(resources, "WindowFallback", background);
        SetBrush(resources, "Sidebar", WithAlpha(background, appearance, 110));
        SetBrush(resources, "Surface", WithAlpha(surface, appearance, modern ? (byte)215 : (byte)170));
        SetBrush(resources, "Surface2", WithAlpha(surface, appearance, 235));
        SetBrush(resources, "Surface3", Parse(dark ? "#3A3A3A" : "#E8E8E8"));
        SetBrush(resources, "PopupSurface", surface);
        SetBrush(resources, "InputSurface", input);
        SetBrush(resources, "Stroke", WithAlpha(stroke, appearance, 150));
        SetBrush(resources, "ControlStroke", stroke);
        SetBrush(resources, "Accent", accent);
        SetBrush(resources, "AccentForeground", accentForeground);
        SetBrush(resources, "AccentHover", Blend(accent, dark ? Colors.White : Colors.Black, 0.1));
        SetBrush(resources, "AccentSoft", highlight);
        SetBrush(resources, "ContentSelectionSurface", appearance.IsHighContrast ? background : highlight);
        SetBrush(resources, "NavigationSelectionSurface", appearance.IsHighContrast ? accent : highlight);
        SetBrush(resources, "NavigationSelectionText", appearance.IsHighContrast ? accentForeground : text);
        SetBrush(resources, "AccentText", appearance.IsHighContrast ? accent : Blend(accent, dark ? Colors.White : Colors.Black, dark ? 0.4 : 0.2));
        SetBrush(resources, "Cyan", appearance.IsHighContrast ? text : Blend(accent, dark ? Colors.White : Colors.Black, dark ? 0.4 : 0.2));
        SetBrush(resources, "Text", text);
        SetBrush(resources, "Muted", muted);
        SetBrush(resources, "Subtle", subtle);
        SetBrush(resources, "SelectionText", text);
        SetBrush(resources, "ScrollThumb", subtle);
        SetBrush(resources, "Success", appearance.IsHighContrast ? text : Parse(dark ? "#6CCB5F" : "#0F7B0F"));
        SetBrush(resources, "Warning", appearance.IsHighContrast ? text : Parse(dark ? "#FCE100" : "#9D5D00"));
        SetBrush(resources, "Danger", appearance.IsHighContrast ? text : Parse(dark ? "#FF99A4" : "#C42B1C"));

        if (appearance.IsHighContrast)
        {
            SetBrush(resources, "Surface3", SystemColors.WindowColor);
            SetBrush(resources, "AccentHover", accent);
        }

        resources["ControlCornerRadius"] = new CornerRadius(modern ? 4 : 0);
        resources["CardCornerRadius"] = new CornerRadius(modern ? 8 : 0);
        resources["NavigationCornerRadius"] = new CornerRadius(modern ? 4 : 0);
        resources["IndicatorCornerRadius"] = new CornerRadius(modern ? 2 : 0);
        resources["CheckCornerRadius"] = new CornerRadius(modern ? 3 : 0);
        resources["CardBorderThickness"] = new Thickness(1);
        resources["ControlMinHeight"] = modern ? 34d : 32d;
        resources["InputFocusLineHeight"] = modern ? 2d : 0d;
        resources["ControlPadding"] = new Thickness(12, modern ? 7 : 6, 12, modern ? 7 : 6);
        resources["WindowFontFamily"] = new FontFamily(modern ? "Segoe UI Variable Text, Segoe UI" : "Segoe UI");
    }

    public static void SetBackdrop(ResourceDictionary resources, bool enabled)
    {
        var background = enabled ? Colors.Transparent : ((SolidColorBrush)resources["WindowFallback"]).Color;
        SetBrush(resources, "Bg", background);
    }

    private static Color WithAlpha(Color color, SystemAppearance appearance, byte opacity) =>
        appearance.IsWindows11 && appearance.TransparencyEnabled && !appearance.IsHighContrast
            ? Color.FromArgb(opacity, color.R, color.G, color.B)
            : color;

    private static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static Color Blend(Color color, Color other, double amount) => Color.FromRgb(
        (byte)Math.Round(color.R + (other.R - color.R) * amount),
        (byte)Math.Round(color.G + (other.G - color.G) * amount),
        (byte)Math.Round(color.B + (other.B - color.B) * amount));

    private static Color ContrastColor(Color color)
    {
        static double Linear(byte value)
        {
            var component = value / 255d;
            return component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return luminance > 0.179 ? Colors.Black : Colors.White;
    }
}
