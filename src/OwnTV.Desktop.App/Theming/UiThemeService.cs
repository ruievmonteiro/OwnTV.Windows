using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Effects;
using Microsoft.Win32;
using OwnTV.Core.Ports;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using TextBlock = System.Windows.Controls.TextBlock;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// Applies catalog settings to the shared WPF resource brushes. Resources are referenced with
/// StaticResource throughout the app, so the brush instances are mutated in place instead of
/// being replaced.
/// </summary>
internal static class UiThemeService
{
    private sealed record Palette(
        Color Background,
        Color Sidebar,
        Color Surface,
        Color SurfaceHover,
        Color Text,
        Color SoftText,
        Color MutedText,
        Color DimText,
        Color Border);

    private static readonly Palette Dark = new(
        Color.FromRgb(0x05, 0x08, 0x0A), Color.FromRgb(0x12, 0x1A, 0x1C),
        Color.FromRgb(0x12, 0x1A, 0x1E), Color.FromRgb(0x1C, 0x26, 0x2A),
        Color.FromRgb(0xF1, 0xF5, 0xF3), Color.FromRgb(0xC9, 0xD3, 0xCF),
        Color.FromRgb(0xA7, 0xB3, 0xAE), Color.FromRgb(0x6D, 0x7A, 0x75),
        Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));

    private static readonly Palette Light = new(
        Color.FromRgb(0xF4, 0xF7, 0xF6), Color.FromRgb(0xE7, 0xEE, 0xEB),
        Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xEC, 0xF3, 0xF0),
        Color.FromRgb(0x12, 0x1A, 0x1E), Color.FromRgb(0x35, 0x45, 0x41),
        Color.FromRgb(0x5A, 0x6B, 0x66), Color.FromRgb(0x83, 0x91, 0x8C),
        Color.FromArgb(0x33, 0x10, 0x20, 0x1C));

    private static readonly Dictionary<string, Color> Accents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["teal"] = Color.FromRgb(0x52, 0xDB, 0xC8),
        ["blue"] = Color.FromRgb(0x5B, 0xA9, 0xFF),
        ["violet"] = Color.FromRgb(0xB4, 0x8C, 0xF5),
        ["orange"] = Color.FromRgb(0xFF, 0xA0, 0x5C),
    };

    private static readonly Dictionary<string, string> Families = new(StringComparer.OrdinalIgnoreCase)
    {
        ["system"] = "Segoe UI",
        ["jakarta"] = "/Resources/Fonts/#Plus Jakarta Sans,Segoe UI",
        ["segoe"] = "Segoe UI",
    };

    public static void Apply(GeneralSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var theme = settings.Get("theme");
        if (string.Equals(theme, "system", StringComparison.OrdinalIgnoreCase))
        {
            theme = SystemUsesLightTheme() ? "light" : "dark";
        }
        var palette = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? Light : Dark;
        var accent = Accents.GetValueOrDefault(settings.Get("accent"), Accents["teal"]);

        if (settings.GetBool("ambient_glow"))
        {
            palette = palette with { Background = Blend(palette.Background, accent, 0.10) };
        }
        var darken = Math.Clamp(settings.GetInt("glass_darken"), 0, 100);
        if (darken > 0)
        {
            palette = palette with { Background = Shade(palette.Background, 1d - darken / 200d) };
        }

        var opacity = Math.Clamp(settings.GetInt("glass_opacity"), 20, 100) / 100d;
        SetBrush("AppBackgroundBrush", palette.Background);
        SetBrush("SidebarBrush", WithAlpha(palette.Sidebar, 0.96));
        SetBrush("SurfaceBrush", WithAlpha(palette.Surface, Math.Max(0.35, opacity)));
        SetBrush("SurfaceHoverBrush", WithAlpha(palette.SurfaceHover, Math.Max(0.45, opacity)));
        SetBrush("TextBrush", palette.Text);
        SetBrush("SoftTextBrush", palette.SoftText);
        SetBrush("MutedTextBrush", palette.MutedText);
        SetBrush("DimTextBrush", palette.DimText);
        SetBrush("SubtleBorderBrush", palette.Border);
        SetBrush("AccentBrush", accent);
        SetBrush("AccentHoverBrush", Lighten(accent));
        SetBrush("AccentPressedBrush", Shade(accent, 0.45));
        SetBrush("AccentSoftBrush", WithAlpha(accent, 0.13));
        SetBrush("SheetDividerBrush", WithAlpha(palette.Text, 0.08));
        SetBrush("SheetScrimBrush", WithAlpha(Colors.Black, string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? 0.44 : 0.66));

        ApplyPicture(settings, palette.Background);
        ApplyFonts(settings);
        ApplyFocus(settings, accent);
        ApplySheetEffect(settings);
    }

    private static void ApplyFocus(GeneralSettings settings, Color accent)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        SetBrush("SelectionBrush", Accents.GetValueOrDefault(settings.Get("highlight_color"), accent));
        resources["SelectionThickness"] = new Thickness(Math.Clamp(settings.GetInt("highlight_thickness"), 1, 6));
    }

    private static void ApplySheetEffect(GeneralSettings settings)
    {
        if (System.Windows.Application.Current?.Resources["SettingsSheetBorder"] is not Style style)
        {
            return;
        }

        var blur = Math.Clamp(settings.GetInt("glass_blur"), 0, 24);
        var sharp = string.Equals(settings.Get("glass_look"), "sharp", StringComparison.OrdinalIgnoreCase);
        var effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Opacity = sharp ? 0.38 : 0.55,
            BlurRadius = sharp ? Math.Min(blur, 6) : blur,
            ShadowDepth = sharp ? 6 : 18,
            Direction = 90,
        };
        if (style.Setters.OfType<Setter>().FirstOrDefault(candidate => candidate.Property == UIElement.EffectProperty) is Setter setter)
        {
            setter.Value = effect;
        }
        else
        {
            style.Setters.Add(new Setter(UIElement.EffectProperty, effect));
        }
    }

    private static void ApplyPicture(GeneralSettings settings, Color fallback)
    {
        if (System.Windows.Application.Current?.MainWindow is not Window window)
        {
            return;
        }

        var path = settings.Get("glass_picture");
        if (string.Equals(settings.Get("glass_background"), "picture", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
        {
            try
            {
                window.Background = new ImageBrush(new BitmapImage(new Uri(path)))
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                };
                return;
            }
            catch (Exception)
            {
                // A missing or unsupported picture falls back to the theme colour.
            }
        }
        window.Background = new SolidColorBrush(fallback);
    }

    private static void ApplyFonts(GeneralSettings settings)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var uiFamily = new FontFamily(Families.GetValueOrDefault(settings.Get("ui_font"), Families["system"]));
        var popupFamily = new FontFamily(Families.GetValueOrDefault(settings.Get("popup_font"), Families["system"]));
        var uiSize = Math.Clamp(settings.GetInt("font_size"), 10, 20);
        var popupSize = Math.Clamp(settings.GetInt("popup_font_size"), 10, 20);

        if (resources[typeof(Window)] is Style windowStyle)
        {
            SetSetter(windowStyle, TextElement.FontFamilyProperty, uiFamily);
            SetSetter(windowStyle, TextElement.FontSizeProperty, (double)uiSize);
        }
        if (resources[typeof(TextBlock)] is Style textStyle)
        {
            SetSetter(textStyle, TextElement.FontFamilyProperty, uiFamily);
            SetSetter(textStyle, TextElement.FontSizeProperty, (double)uiSize);
        }
        if (resources["SettingsSheetBorder"] is Style sheetStyle)
        {
            SetSetter(sheetStyle, TextElement.FontFamilyProperty, popupFamily);
            SetSetter(sheetStyle, TextElement.FontSizeProperty, (double)popupSize);
        }
    }

    private static void SetSetter(Style style, DependencyProperty property, object value)
    {
        var setter = style.Setters.OfType<Setter>().FirstOrDefault(candidate => candidate.Property == property);
        if (setter is null)
        {
            style.Setters.Add(new Setter(property, value));
        }
        else
        {
            setter.Value = value;
        }
    }

    private static void SetBrush(string key, Color color)
    {
        if (System.Windows.Application.Current?.Resources[key] is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Clamp(alpha * 255, 0, 255), color.R, color.G, color.B);

    private static Color Blend(Color color, Color other, double amount) => Color.FromRgb(
        (byte)Math.Clamp(color.R + (other.R - color.R) * amount, 0, 255),
        (byte)Math.Clamp(color.G + (other.G - color.G) * amount, 0, 255),
        (byte)Math.Clamp(color.B + (other.B - color.B) * amount, 0, 255));

    private static Color Shade(Color color, double factor) => Color.FromRgb(
        (byte)(color.R * factor), (byte)(color.G * factor), (byte)(color.B * factor));

    private static Color Lighten(Color color) => Blend(color, Colors.White, 0.22);
}
