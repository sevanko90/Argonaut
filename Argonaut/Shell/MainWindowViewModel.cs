using Argonaut.Engine.Settings;
using Argonaut.Shell.Tabs;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Shell;

/// <summary>
/// What belongs to the window rather than to a document in it: the tab on show, and the
/// appearance every tab shares. Everything about an open document - opening, switching, saving and
/// closing it - is <see cref="DocumentTabViewModel"/>'s.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject
{
    private readonly AppearanceSettings appearance;
    private ThemeMode themeMode;
    private ContentFontMode contentFontMode;

    /// <param name="settings">The app's settings; the appearance choices are kept there.</param>
    /// <param name="activeTab">The tab the window shows.</param>
    public MainWindowViewModel(ISettingsStore settings, DocumentTabViewModel activeTab)
    {
        ActiveTab = activeTab;
        appearance = settings.Get<AppearanceSettings>();
        themeMode = appearance.Theme;
        contentFontMode = appearance.ContentFont;
    }

    /// <summary>The tab the window shows, which its toolbar, status bar and shortcuts act on.</summary>
    public DocumentTabViewModel ActiveTab { get; }

    public ThemeMode ThemeMode
    {
        get => themeMode;
        private set => SetField(ref themeMode, value);
    }

    /// <summary>Cycles System → Light → Dark → System and persists the choice. The view reacts
    /// to <see cref="ThemeMode"/> to apply the Avalonia theme variant and swap the toggle icon.</summary>
    public void ToggleTheme()
    {
        ThemeMode = ThemeMode switch
        {
            ThemeMode.System => ThemeMode.Light,
            ThemeMode.Light => ThemeMode.Dark,
            _ => ThemeMode.System
        };
        appearance.Theme = ThemeMode;
    }

    public ContentFontMode ContentFontMode
    {
        get => contentFontMode;
        private set => SetField(ref contentFontMode, value);
    }

    /// <summary>Toggles Monospace ↔ SansSerif and persists the choice - unless the document on show
    /// is always monospaced. The view reacts to <see cref="ContentFontMode"/> to swap the
    /// AppContentFontFamily resource and tooltip.</summary>
    public void ToggleContentFont()
    {
        if (!ActiveTab.CanChooseContentFont)
            return;

        ContentFontMode = ContentFontMode == ContentFontMode.Monospace
            ? ContentFontMode.SansSerif
            : ContentFontMode.Monospace;
        appearance.ContentFont = ContentFontMode;
    }
}
