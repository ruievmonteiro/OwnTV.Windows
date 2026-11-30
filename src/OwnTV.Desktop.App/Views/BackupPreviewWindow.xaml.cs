using System.Globalization;
using System.Linq;
using System.Windows;
using OwnTV.Desktop.App.Localization;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Shows the decisions a backup import would take and lets the person choose how to resolve an
/// exact clash. A normal sync always uses <see cref="MergePolicy.Merge"/> so both peers converge.
/// </summary>
public partial class BackupPreviewWindow : Window
{
    private readonly MergePreview _preview;

    private static TranslationSource T => TranslationSource.Instance;

    public BackupPreviewWindow(MergePreview preview)
    {
        _preview = preview;
        InitializeComponent();

        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        Apply();
    }

    public MergePolicy Policy =>
        KeepBothOption.IsChecked == true
            ? MergePolicy.KeepBoth
            : ReplaceOption.IsChecked == true
                ? MergePolicy.Replace
                : MergePolicy.Merge;

    private void Apply()
    {
        Title = T.Get("Preview.Title");
        TitleText.Text = Title;
        DetailText.Text = T.Get(
            "Preview.Detail",
            _preview.TakeLocal,
            _preview.AddRemote,
            _preview.Remove,
            _preview.Conflicts,
            _preview.Total);
        var sections = string.Join(
            ", ",
            _preview.BySection.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal)
                .Select(pair => string.Format(CultureInfo.CurrentCulture, "{0}: {1}", pair.Key, pair.Value)));
        SectionsText.Text = sections.Length == 0 ? string.Empty : T.Get("Preview.Sections", sections);
        ModeHeader.Text = T.Get("Preview.ModeHeader");
        MergeOption.Content = T.Get("Preview.Merge");
        ReplaceOption.Content = T.Get("Preview.Replace");
        KeepBothOption.Content = T.Get("Preview.KeepBoth");
        OkButton.Content = T.Get("Preview.Confirm");
        CancelButton.Content = T.Get("Common.Cancel");
    }

    private void OnLanguageChanged(object? sender, System.EventArgs e) => Apply();

    private void OnClosed(object? sender, System.EventArgs e) => T.LanguageChanged -= OnLanguageChanged;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
