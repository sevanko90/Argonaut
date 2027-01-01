using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Updates;
using Argonaut.Tests.Support;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static Argonaut.Tests.Support.HeadlessUi;

namespace Argonaut.Tests.Shell.Dialogs;

public sealed class UpdateDialogTests
{
    private static readonly Version Installed = new(1, 0, 0);
    private static readonly Version Offered = new(1, 2, 0);

    private sealed class Notes : IReleaseNotesSource
    {
        public TaskCompletionSource<IReadOnlyList<ReleaseNotes>> Answer { get; } = new();

        public CancellationToken Abandoned { get; private set; }

        public Task<IReadOnlyList<ReleaseNotes>> BetweenAsync(Version installed, Version offered, CancellationToken abandoned)
        {
            Abandoned = abandoned;
            return Answer.Task;
        }
    }

    private readonly Notes notes = new();
    private readonly Window owner = new();

    private async Task<(UpdateDialog Dialog, Task<bool> Taken)> OfferAsync()
    {
        owner.Show();
        var taken = UpdateDialog.Offer(owner, Installed, Offered, notes, new RecordingSystemLauncher());
        await PumpAsync();
        return ((UpdateDialog)Assert.Single(owner.OwnedWindows), taken);
    }

    private static T Named<T>(UpdateDialog dialog, string name) where T : Control => dialog.FindControl<T>(name)!;

    private static void Click(UpdateDialog dialog, string name) =>
        Named<Button>(dialog, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public async Task ShowsEveryReleaseMissed()
    {
        var (dialog, _) = await OfferAsync();
        Assert.True(Named<TextBlock>(dialog, "NotesStatus").IsVisible);

        notes.Answer.SetResult([new(Offered, default, "* second"), new(new Version(1, 1, 0), default, "* first")]);
        await PumpAsync();

        Assert.False(Named<TextBlock>(dialog, "NotesStatus").IsVisible);
        string shown = string.Join(" ", Named<StackPanel>(dialog, "NotesPanel").GetVisualDescendants().OfType<TextBlock>()
            .Select(static text => text.Inlines is { Count: > 0 } inlines ? inlines.Text : text.Text));
        Assert.Matches("1\\.2\\.0.*second.*1\\.1\\.0.*first", shown);
        dialog.Close(false);
    }

    [Fact]
    public async Task TheUpdateCanBeTaken_WhenTheNotesCannotBeRead()
    {
        var (dialog, taken) = await OfferAsync();
        notes.Answer.SetException(new HttpRequestException("offline"));
        await PumpAsync();
        Assert.Contains("couldn't be loaded", Named<TextBlock>(dialog, "NotesStatus").Text);

        Click(dialog, "UpdateButton");

        Assert.True(await taken);
    }

    [Fact]
    public async Task Cancelling_StopsLoadingTheNotes()
    {
        var (dialog, taken) = await OfferAsync();

        Click(dialog, "CancelButton");

        Assert.False(await taken);
        Assert.True(notes.Abandoned.IsCancellationRequested);
    }
}
