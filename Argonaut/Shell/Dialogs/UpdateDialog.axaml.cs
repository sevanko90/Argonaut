using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Shell.Updates;
using Argonaut.Ui.Launching;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Argonaut.Shell.Dialogs;

/// <summary>
/// Offers a new version, showing what changed in every release since the one installed. The offer
/// does not wait for the notes, or need them: it can be taken while they load or if they cannot
/// be read.
/// </summary>
public partial class UpdateDialog : Window
{
    private readonly CancellationTokenSource closing = new();

    // Set by Offer before the dialog is shown. Not a constructor parameter, because the XAML
    // runtime loader needs a parameterless one.
    private ISystemLauncher? launcher;

    public UpdateDialog()
    {
        InitializeComponent();
        Closed += (_, _) => closing.Cancel();
    }

    /// <summary>True when the update was taken.</summary>
    public static Task<bool> Offer(Window owner, Version installed, Version offered, IReleaseNotesSource notes, ISystemLauncher launcher)
    {
        var dialog = Create(installed, offered, launcher);
        _ = dialog.ShowNotesAsync(notes, installed, offered);
        return dialog.ShowDialog<bool>(owner);
    }

    internal static UpdateDialog Create(Version installed, Version offered, ISystemLauncher launcher)
    {
        var dialog = new UpdateDialog { launcher = launcher };
        dialog.OfferedText.Text = $"Argonaut {offered} is available";
        dialog.InstalledText.Text = $"You have {installed}";
        return dialog;
    }

    internal async Task ShowNotesAsync(IReleaseNotesSource source, Version installed, Version offered)
    {
        IReadOnlyList<ReleaseNotes> releases;
        try
        {
            releases = await source.BetweenAsync(installed, offered, closing.Token);
        }
        catch (Exception)
        {
            // Offline, or GitHub's limit on requests from one address. Not worth more than a line:
            // the update itself is still on offer.
            releases = [];
        }

        if (releases.Count == 0)
        {
            NotesStatus.Text = "The release notes couldn't be loaded.";
            return;
        }

        foreach (var release in releases)
            AddRelease(release);
        NotesStatus.IsVisible = false;
        NotesScroller.IsVisible = true;
    }

    private void AddRelease(ReleaseNotes release)
    {
        var heading = new TextBlock { Margin = new Thickness(0, NotesPanel.Children.Count == 0 ? 0 : 16, 0, 0) };
        heading.Inlines!.Add(new Run(release.Version.ToString()) { FontSize = 16, FontWeight = FontWeight.SemiBold });
        var date = new Run("   " + release.PublishedAt.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.CurrentCulture)) { FontSize = 12 };
        date.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("AppMutedTextBrush"));
        heading.Inlines.Add(date);
        NotesPanel.Children.Add(heading);

        foreach (var line in ReleaseNotesText.Lines(release.Markdown))
            NotesPanel.Children.Add(Drawn(line));
    }

    private Control Drawn(NoteLine line)
    {
        var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        if (line.Kind == NoteLineKind.Heading)
            text.FontWeight = FontWeight.SemiBold;
        foreach (var part in line.Texts)
        {
            var run = new Run(part.Text);
            if (part.Style == NoteTextStyle.Bold)
                run.FontWeight = FontWeight.SemiBold;
            else if (part.Style == NoteTextStyle.Code)
                run.Bind(TextElement.FontFamilyProperty, this.GetResourceObservable("AppMonoFontFamily"));
            text.Inlines!.Add(run);
        }

        if (line.Kind != NoteLineKind.Bullet)
            return text;

        var bullet = new TextBlock { Text = "•", LineHeight = 20, Width = 16 };
        DockPanel.SetDock(bullet, Dock.Left);
        return new DockPanel { Children = { bullet, text } };
    }

    private void OnUpdate(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnOpenReleases(object? sender, RoutedEventArgs e) =>
        launcher?.OpenAddress(new Uri(AppInfo.RepoUrl + "/releases"));
}
