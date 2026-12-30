using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Effects;
using Microsoft.Win32;
using OwnTV.Core.Ports;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// Applies catalog settings to the shared WPF resource brushes. Resources are referenced with
/// DynamicResource so entries can be replaced: XAML styles seal and freeze their brush instances.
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

    // Accents aligned with OwnTV_Mobile core `AccentColor` (TEAL/BLUE/VIOLET/GREEN/AMBER) on dark.
    // `orange` kept as alias for `amber` for existing backups; values match OwnTV_Mobile `AmberPalette`.
    private static readonly Dictionary<string, Color> Accents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["teal"] = Color.FromRgb(0x52, 0xDB, 0xC8),
        ["blue"] = Color.FromRgb(0x6F, 0xB0, 0xFF),
        ["violet"] = Color.FromRgb(0xCB, 0xBE, 0xFF),
        ["green"] = Color.FromRgb(0x6F, 0xDB, 0x94),
        ["amber"] = Color.FromRgb(0xFF, 0xB9, 0x5C),
        ["orange"] = Color.FromRgb(0xFF, 0xB9, 0x5C),
    };

    /// <summary>
    /// The real preset colour for a canonical accent key (`teal`/`blue`/`violet`/`green`/`amber`;
    /// `orange` aliases `amber`). Returns false for unknown keys instead of inventing a colour.
    /// </summary>
    internal static bool TryGetAccentColor(string? key, out Color color)
    {
        color = default;
        return !string.IsNullOrWhiteSpace(key) && Accents.TryGetValue(key, out color);
    }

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
        SetAccentGlow(accent, string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase));
        SetBrush("OnAccentBrush", OnAccent(accent));
        SetShellSurfaces(string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase));
        SetBrush("PrimaryContainerBrush", Shade(accent, 0.45));
        SetBrush("OnPrimaryContainerBrush", Lighten(accent));
        SetBrush("SheetDividerBrush", WithAlpha(palette.Text, 0.08));
        SetBrush("SheetScrimBrush", WithAlpha(Colors.Black, string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? 0.44 : 0.66));

        // OwnTV_Mobile parity aliases. OwnTVWindows keeps its historical resource names, but exposes
        // the shared OwnTV_Core `OwnTVPalette` / `StagePalette` / `StageRadii` values for new screens.
        var isLight = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        var stage = isLight ? StagePalette.Light : StagePalette.Dark;
        SetBrush("StagePageBrush", stage.Page);
        SetBrush("StageCardSolidBrush", stage.CardSolid);
        SetBrush("StageGlassTintBrush", stage.GlassTint);
        SetBrush("StageGlassOffBrush", stage.GlassOff);
        SetBrush("StageControlFillBrush", stage.ControlFill);
        SetBrush("StageTextBrush", stage.Text);
        SetBrush("StageMutedBrush", stage.Muted);
        SetBrush("StageDimBrush", stage.Dim);
        SetBrush("StageBodyBrush", stage.Body);
        SetBrush("StageItemBrush", stage.Item);
        SetBrush("StageTagTextBrush", stage.TagText);
        SetBrush("StageNavTextBrush", stage.NavText);
        SetBrush("StageInkBrush", stage.Ink);
        SetBrush("StageScrimBrush", stage.Scrim);
        SetBrush("StageWashBrush", stage.Wash);
        SetBrush("StageOkBrush", stage.Ok);
        SetBrush("StageWarnBrush", stage.Warn);
        SetBrush("StageDangerBrush", stage.Danger);
        SetBrush("StageShadowBrush", stage.Shadow);
        // Material 3 aliases from OwnTV_Core `OwnTVPalette`.
        SetBrush("SurfaceContainerLowestBrush", isLight ? OwnTVPalette.LightSurfaceContainerLowest : OwnTVPalette.DarkSurfaceContainerLowest);
        SetBrush("SurfaceContainerLowBrush", isLight ? OwnTVPalette.LightSurfaceContainerLow : OwnTVPalette.DarkSurfaceContainerLow);
        SetBrush("SurfaceContainerBrush", isLight ? OwnTVPalette.LightSurfaceContainer : OwnTVPalette.DarkSurfaceContainer);
        SetBrush("SurfaceContainerHighBrush", isLight ? OwnTVPalette.LightSurfaceContainerHigh : OwnTVPalette.DarkSurfaceContainerHigh);
        SetBrush("SurfaceContainerHighestBrush", isLight ? OwnTVPalette.LightSurfaceContainerHighest : OwnTVPalette.DarkSurfaceContainerHighest);
        SetBrush("SurfaceVariantBrush", isLight ? OwnTVPalette.LightSurfaceContainerHigh : OwnTVPalette.DarkSurfaceContainerHigh);
        SetBrush("OutlineBrush", isLight ? OwnTVPalette.LightOutline : OwnTVPalette.DarkOutline);
        SetBrush("OutlineVariantBrush", isLight ? OwnTVPalette.LightOutlineVariant : OwnTVPalette.DarkOutlineVariant);
        SetBrush("OnSurfaceBrush", isLight ? OwnTVPalette.LightOnSurface : OwnTVPalette.DarkOnSurface);
        SetBrush("OnSurfaceVariantBrush", isLight ? OwnTVPalette.LightOnSurfaceVariant : OwnTVPalette.DarkOnSurfaceVariant);
        SetBrush("ErrorBrush", isLight ? OwnTVPalette.LightError : OwnTVPalette.DarkError);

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
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var blur = Math.Clamp(settings.GetInt("glass_blur"), 0, 24);
        var sharp = string.Equals(settings.Get("glass_look"), "sharp", StringComparison.OrdinalIgnoreCase);
        resources["SettingsSheetEffect"] = new DropShadowEffect
        {
            Color = Colors.Black,
            Opacity = sharp ? 0.38 : 0.55,
            BlurRadius = sharp ? Math.Min(blur, 6) : blur,
            ShadowDepth = sharp ? 6 : 18,
            Direction = 90,
        };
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

        // OwnTV_Mobile default is PLUS_JAKARTA_SANS; `system` still maps to Segoe UI.
        resources["UiFontFamily"] = new FontFamily(Families.GetValueOrDefault(settings.Get("ui_font"), Families["jakarta"]));
        resources["PopupFontFamily"] = new FontFamily(Families.GetValueOrDefault(settings.Get("popup_font"), Families["jakarta"]));
        resources["UiFontSize"] = (double)Math.Clamp(settings.GetInt("font_size"), 10, 20);
        resources["PopupFontSize"] = (double)Math.Clamp(settings.GetInt("popup_font_size"), 10, 20);
    }

    /// <summary>
    /// Home `Fundo-App` glow (`rect291`): keep the accent hue but the SVG's fixed S/V
    /// (0.57 / 0.24) so the glow stays a dark backdrop in every accent.
    /// </summary>
    // Shell surfaces that were static dark XAML brushes: the legacy ShellSurface backdrop
    // (AppBackdropBrush), the rail, tooltips and action sheets. Dark keeps the exact
    // pre-existing XAML values; light uses the Light palette equivalents.
    private static void SetShellSurfaces(bool isLight)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        resources["AppBackdropBrush"] = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0, 1),
            GradientStops =
            {
                new GradientStop(isLight ? Color.FromRgb(0xF4, 0xF7, 0xF6) : Color.FromRgb(0x0B, 0x12, 0x16), 0),
                new GradientStop(isLight ? Color.FromRgb(0xED, 0xF3, 0xF0) : Color.FromRgb(0x06, 0x0A, 0x0C), 0.5),
                new GradientStop(isLight ? Color.FromRgb(0xE7, 0xEE, 0xEB) : Color.FromRgb(0x07, 0x0A, 0x10), 1),
            },
        };
        SetBrush("RailBrush", isLight
            ? WithAlpha(Light.Sidebar, 0.94)
            : Color.FromArgb(0xF0, 0x12, 0x1A, 0x1E));
        SetBrush("RailBorderBrush", isLight
            ? WithAlpha(Light.Text, 0.10)
            : Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
        resources["LivePanelBrush"] = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0, 1),
            GradientStops =
            {
                new GradientStop(isLight ? Light.Surface : Color.FromRgb(0x0C, 0x12, 0x15), 0),
                new GradientStop(isLight ? Light.SurfaceHover : Color.FromRgb(0x08, 0x0D, 0x10), 1),
            },
        };
        var sheetTop = isLight ? Light.Surface : Color.FromRgb(0x16, 0x20, 0x24);
        var sheetBottom = isLight ? Light.SurfaceHover : Color.FromRgb(0x10, 0x17, 0x1B);
        foreach (var key in new[] { "ToolTipBackgroundBrush", "SheetBackgroundBrush" })
        {
            resources[key] = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(0, 1),
                GradientStops =
                {
                    new GradientStop(sheetTop, 0),
                    new GradientStop(sheetBottom, 1),
                },
            };
        }

        // Decorative dark glows over the backdrop: transparent in light so no dark smudge remains.
        foreach (var key in new[] { "BackdropGlowBlueBrush", "BackdropGlowWarmBrush" })
        {
            if (resources[key] is not RadialGradientBrush existing)
            {
                continue;
            }

            var origin = key == "BackdropGlowBlueBrush"
                ? Color.FromRgb(0x15, 0x1B, 0x36)
                : Color.FromRgb(0x1A, 0x18, 0x18);
            var alpha = isLight ? (byte)0 : (byte)0xFF;
            resources[key] = new RadialGradientBrush
            {
                Center = existing.Center,
                GradientOrigin = existing.GradientOrigin,
                RadiusX = existing.RadiusX,
                RadiusY = existing.RadiusY,
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(alpha, origin.R, origin.G, origin.B), 0),
                    new GradientStop(Color.FromArgb(0, origin.R, origin.G, origin.B), 1),
                },
            };
        }
    }

    private static void SetAccentGlow(Color accent, bool isLight = false)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var (hue, _, _) = ToHsv(accent);
        var center = FromHsv(hue, 0.57, 0.24);
        if (isLight)
        {
            center = WithAlpha(center, 0.30);
        }
        // radialGradient293 sits on the rect's top-left corner and spans the full rect.
        resources["AccentGlowBrush"] = new RadialGradientBrush
        {
            Center = new System.Windows.Point(0, 0),
            // WPF defaults GradientOrigin to (0.5,0.5); SVG fx/fy here equal the centre,
            // so the focal point must match Center or the glow shifts to the box middle.
            GradientOrigin = new System.Windows.Point(0, 0),
            RadiusX = 1,
            RadiusY = 1,
            GradientStops =
            {
                new GradientStop(center, 0),
                new GradientStop(Color.FromArgb(0, center.R, center.G, center.B), 1),
            },
        };
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        var r = color.R / 255d;
        var g = color.G / 255d;
        var b = color.B / 255d;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var hue = 0d;
        if (delta > 0)
        {
            if (max == r)
            {
                hue = 60 * (((g - b) / delta) % 6);
            }
            else if (max == g)
            {
                hue = 60 * ((b - r) / delta + 2);
            }
            else
            {
                hue = 60 * ((r - g) / delta + 4);
            }
        }

        if (hue < 0)
        {
            hue += 360;
        }

        var saturation = max <= 0 ? 0 : delta / max;
        return (hue, saturation, max);
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        var c = value * saturation;
        var x = c * (1 - Math.Abs((hue / 60d) % 2 - 1));
        var m = value - c;
        var (r, g, b) = (hue % 360) switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static void SetBrush(string key, Color color)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is not null)
        {
            // XAML styles seal and freeze their brushes, so the resource entry is replaced instead.
            resources[key] = new SolidColorBrush(color);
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

    // Matches OwnTV_Mobile `accentRolesFromSeed` `onPrimary`: readable ink on the exact accent.
    private static Color OnAccent(Color color) => Luminance(color) > 0.5 ? Colors.Black : Colors.White;

    private static double Luminance(Color color)
    {
        static double Linearize(byte c)
        {
            var v = c / 255d;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
    }
}
