using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Dedicated "Who's watching?" profile picker (Mobile ProfileGate equivalent, Campanha 19):
/// brand row, title/subtitle, two-column avatar tiles (104dp at the StageMetrics 0.6 scale,
/// i.e. 62.4 DIP — the same normalization the rail avatar uses), current-profile ring,
/// KIDS/PIN tags, and an outlined Add profile tile that navigates to the existing
/// Settings management leaf (no duplicate CRUD). Selection goes through the existing
/// <see cref="ProfileManager.SwitchAsync"/> semantics, PIN included; management
/// (edit/rename/delete) stays in the Settings leaf unchanged.
/// </summary>
public partial class ProfilePickerView : UserControl
{
    // Mobile tile palette (ProfileAvatar.kt BG): deterministic per-profile colour.
    private static readonly Color[] AvatarColors =
    [
        Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x22, 0xC5, 0x5E),
        Color.FromRgb(0xEF, 0x44, 0x44), Color.FromRgb(0x05, 0x96, 0x69), Color.FromRgb(0x63, 0x66, 0xF1),
        Color.FromRgb(0xD9, 0x77, 0x06), Color.FromRgb(0xEC, 0x48, 0x99), Color.FromRgb(0x8B, 0x5C, 0xF6),
        Color.FromRgb(0x06, 0xB6, 0xD4),
    ];

    private readonly AppServices _services;
    private Profile? _pinProfile;

    public ProfilePickerView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        PinBox.KeyDown += OnPinBoxKeyDown;
    }

    /// <summary>Raised after a profile was entered (SwitchAsync succeeded).</summary>
    public event EventHandler<Profile>? ProfileChosen;

    /// <summary>Raised when the Add profile tile is activated (host navigates to management).</summary>
    public event EventHandler? AddProfileRequested;

    /// <summary>Raised when the picker is dismissed without choosing (switch overlay only).</summary>
    public event EventHandler? Closed;

    /// <summary>
    /// True when the picker is an overlay over the running app (Esc/Back dismisses it);
    /// false at the startup gate, mirroring Mobile where the gate cannot be backed out of.
    /// </summary>
    public bool AllowDismiss { get; set; }

    /// <summary>Mobile profileGateRequired (Core ProfileManager.kt:147): more than one
    /// profile, or a single PIN-locked profile.</summary>
    public static bool GateRequired(IReadOnlyList<Profile> profiles) =>
        profiles.Count > 1 || (profiles.Count == 1 && profiles[0].PinHash is not null);

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var profiles = await _services.Profiles.ListAsync(ct);
        var current = await _services.Profiles.CurrentAsync(ct);
        BuildTiles(profiles, current?.Id ?? (profiles.Count > 0 ? profiles[0].Id : 1));
    }

    private void BuildTiles(IReadOnlyList<Profile> profiles, long currentProfileId)
    {
        TilesPanel.Children.Clear();
        HidePin();
        var tiles = profiles.Cast<Profile?>().Append(null).ToList();
        for (var i = 0; i < tiles.Count; i += 2)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, StageMetrics.Dp(26)) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var c = 0; c < 2 && i + c < tiles.Count; c++)
            {
                var cell = new Grid { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
                Grid.SetColumn(cell, c);
                var profile = tiles[i + c];
                cell.Children.Add(profile is null
                    ? BuildAddTile()
                    : BuildProfileTile(profile, profile.Id == currentProfileId));
                row.Children.Add(cell);
            }

            TilesPanel.Children.Add(row);
        }

        var firstTile = FindVisualChildren<Button>(TilesPanel).FirstOrDefault();
        firstTile?.Focus();
        // At the startup gate the tiles are built before the window is active, so
        // the synchronous Focus() above can miss; retry once presentation settles.
        if (firstTile is not null)
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                () => firstTile.Focus());
        }
    }

    private Button BuildProfileTile(Profile profile, bool isCurrent)
    {
        var panel = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        panel.Children.Add(BuildAvatar(profile, isCurrent));

        var name = new TextBlock
        {
            Text = profile.Name,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextBrush"),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, StageMetrics.Dp(10), 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        panel.Children.Add(name);

        if (profile.IsKids)
        {
            panel.Children.Add(BuildTag(TranslationSource.Instance.Get("Settings.Profile.KidsTag"), showLock: false));
        }
        else if (profile.PinHash is not null)
        {
            panel.Children.Add(BuildTag(TranslationSource.Instance.Get("Settings.Profile.PinTag"), showLock: true));
        }

        var button = new Button
        {
            Style = (Style)FindResource("ProfileTileButton"),
            Content = panel,
            Tag = profile,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(button, profile.Name);
        button.Click += (_, _) => OnTileActivated(profile);
        return button;
    }

    private FrameworkElement BuildAvatar(Profile profile, bool isCurrent)
    {
        var diameter = StageMetrics.Dp(104);
        var color = AvatarColors[(int)(StableHash(profile.Name) % (uint)AvatarColors.Length)];
        var disc = new Border
        {
            Width = diameter,
            Height = diameter,
            CornerRadius = new CornerRadius(diameter / 2),
            Background = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(1, 1),
                GradientStops =
                {
                    new GradientStop(Lighten(color, 0.22f), 0),
                    new GradientStop(color, 0.55),
                    new GradientStop(Darken(color, 0.14f), 1),
                },
            },
            ClipToBounds = true,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        var initial = string.IsNullOrWhiteSpace(profile.Name)
            ? string.Empty
            : profile.Name.Trim()[0].ToString().ToUpperInvariant();
        disc.Child = new TextBlock
        {
            Text = initial,
            FontSize = diameter * 0.42,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x1C)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };

        if (!isCurrent)
        {
            return disc;
        }

        // Mobile current ring: accent halo disc behind a focus ring (ProfileGate drawBehind).
        var halo = StageMetrics.Dp(7);
        var ring = new Grid
        {
            Width = diameter + halo * 2,
            Height = diameter + halo * 2,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        var haloBorder = new Border
        {
            Width = diameter + halo * 2,
            Height = diameter + halo * 2,
            CornerRadius = new CornerRadius((diameter + halo * 2) / 2),
            Background = (Brush)FindResource("AccentBrush"),
            Opacity = 0.3,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };
        var ringBorder = new Border
        {
            Width = diameter + StageMetrics.Dp(3) * 2,
            Height = diameter + StageMetrics.Dp(3) * 2,
            CornerRadius = new CornerRadius((diameter + StageMetrics.Dp(3) * 2) / 2),
            BorderBrush = (Brush)FindResource("AccentBrush"),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };
        ring.Children.Add(haloBorder);
        ring.Children.Add(ringBorder);
        ring.Children.Add(disc);
        return ring;
    }

    private Button BuildAddTile()
    {
        var diameter = StageMetrics.Dp(104);
        var circle = new Border
        {
            Width = diameter,
            Height = diameter,
            CornerRadius = new CornerRadius(diameter / 2),
            BorderBrush = (Brush)FindResource("SubtleBorderBrush"),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        circle.Child = new TextBlock
        {
            Text = "+",
            FontSize = StageMetrics.Dp(30),
            Foreground = (Brush)FindResource("MutedTextBrush"),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };
        var panel = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        panel.Children.Add(circle);
        panel.Children.Add(new TextBlock
        {
            Text = TranslationSource.Instance.Get("Settings.Profile.Add"),
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("MutedTextBrush"),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, StageMetrics.Dp(10), 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        });

        var button = new Button
        {
            Style = (Style)FindResource("ProfileTileButton"),
            Content = panel,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(button, TranslationSource.Instance.Get("Settings.Profile.Add"));
        button.Click += (_, _) => AddProfileRequested?.Invoke(this, EventArgs.Empty);
        return button;
    }

    private FrameworkElement BuildTag(string text, bool showLock)
    {
        var chip = new Border
        {
            Margin = new Thickness(0, StageMetrics.Dp(4), 0, 0),
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(6),
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("SubtleBorderBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (showLock)
        {
            row.Children.Add(new Path
            {
                Data = OwnTVIcons.Lock,
                Width = 10,
                Height = 10,
                Stretch = System.Windows.Media.Stretch.Uniform,
                Stroke = (Brush)FindResource("MutedTextBrush"),
                StrokeThickness = 1.8,
                Fill = System.Windows.Media.Brushes.Transparent,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 0),
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("MutedTextBrush"),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        });
        chip.Child = row;
        return chip;
    }

    private async void OnTileActivated(Profile profile)
    {
        if (profile.PinHash is not null)
        {
            ShowPin(profile);
            return;
        }

        await EnterAsync(profile, pin: null);
    }

    private async Task EnterAsync(Profile profile, string? pin)
    {
        var switched = await _services.Profiles.SwitchAsync(profile.Id, pin);
        if (!switched)
        {
            // Wrong PIN (locked profile): keep the inline sheet open with the error,
            // exactly the Mobile ProfilePinSheet behaviour. A no-PIN switch only
            // fails if the profile vanished; surface nothing interactive then.
            if (ReferenceEquals(_pinProfile, profile))
            {
                PinErrorText.Visibility = Visibility.Visible;
                PinBox.Password = string.Empty;
                PinBox.Focus();
            }

            return;
        }

        HidePin();
        ProfileChosen?.Invoke(this, profile);
    }

    private void ShowPin(Profile profile)
    {
        _pinProfile = profile;
        PinPromptText.Text = profile.Name;
        PinBox.Password = string.Empty;
        PinErrorText.Visibility = Visibility.Collapsed;
        PinPanel.Visibility = Visibility.Visible;
        PinBox.Focus();
    }

    private void HidePin()
    {
        _pinProfile = null;
        PinPanel.Visibility = Visibility.Collapsed;
    }

    private async void OnPinConfirm(object sender, RoutedEventArgs e)
    {
        if (_pinProfile is not null)
        {
            await EnterAsync(_pinProfile, PinBox.Password);
        }
    }

    private void OnPinCancel(object sender, RoutedEventArgs e)
    {
        HidePin();
        var firstTile = FindVisualChildren<Button>(TilesPanel).FirstOrDefault();
        firstTile?.Focus();
    }

    private async void OnPinBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _pinProfile is not null)
        {
            e.Handled = true;
            await EnterAsync(_pinProfile, PinBox.Password);
        }
    }

    /// <summary>
    /// Tab order inside the picker, in visual order: profile/Add tiles, then the
    /// PIN controls while the panel is open. Used to keep Tab cycling inside the
    /// picker (the gate must never tab into controls underneath the overlay).
    /// </summary>
    private List<Control> FocusableControls()
    {
        var controls = new List<Control>();
        foreach (var button in FindVisualChildren<Button>(TilesPanel))
        {
            controls.Add(button);
        }

        if (PinPanel.Visibility == Visibility.Visible)
        {
            controls.Add(PinBox);
            controls.Add(PinConfirmButton);
            controls.Add(PinCancelButton);
        }

        return controls;
    }

    private bool FocusNextControl(bool backward)
    {
        var controls = FocusableControls();
        if (controls.Count == 0)
        {
            return false;
        }

        var current = Keyboard.FocusedElement;
        var index = controls.FindIndex(control => ReferenceEquals(control, current));
        var next = index < 0
            ? (backward ? controls.Count - 1 : 0)
            : (index + (backward ? -1 : 1) + controls.Count) % controls.Count;
        return controls[next].Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Tab is trapped inside the picker: the shell behind the overlay (gate or
        // switch) must never receive keyboard focus while the picker is up.
        if (e.Key == Key.Tab)
        {
            if (FocusNextControl((Keyboard.Modifiers & ModifierKeys.Shift) != 0))
            {
                e.Handled = true;
            }

            return;
        }

        if (e.Key != Key.Escape || !AllowDismiss)
        {
            return;
        }

        if (PinPanel.Visibility == Visibility.Visible)
        {
            HidePin();
            var firstTile = FindVisualChildren<Button>(TilesPanel).FirstOrDefault();
            firstTile?.Focus();
        }
        else
        {
            Closed?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
    }

    private static uint StableHash(string value)
    {
        // FNV-1a: deterministic across processes (unlike string.GetHashCode).
        uint hash = 2166136261;
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= 16777619;
        }

        return hash;
    }

    private static Color Lighten(Color c, float amount) => Color.FromRgb(
        (byte)(c.R + (255 - c.R) * amount),
        (byte)(c.G + (255 - c.G) * amount),
        (byte)(c.B + (255 - c.B) * amount));

    private static Color Darken(Color c, float amount) => Color.FromRgb(
        (byte)(c.R * (1f - amount)),
        (byte)(c.G * (1f - amount)),
        (byte)(c.B * (1f - amount)));

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }
}
