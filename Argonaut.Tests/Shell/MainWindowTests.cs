using Argonaut.Engine.Detection;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Settings;
using Argonaut.Features.Json;
using Argonaut.Features.Raw;
using Argonaut.Shell;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Support;
using Argonaut.Ui.Find;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using static Argonaut.Tests.Support.HeadlessUi;

namespace Argonaut.Tests.Shell;

/// <summary>The real window over its real view models: what it draws follows the tab on show.</summary>
public sealed class MainWindowTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"));
    private readonly MainWindow window = new(SettingsStore.InMemory(), TestSchemas.Catalog(), NullDiagnosticLog.Instance,
        launcher: new RecordingSystemLauncher());

    public MainWindowTests()
    {
        Directory.CreateDirectory(folder);
        window.Show();
    }

    public void Dispose()
    {
        window.Close();

        // The window chooses the content font for the whole app; the next test starts without one.
        Application.Current!.Resources.Remove("AppContentFontFamily");
        try { Directory.Delete(folder, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    private MainWindowViewModel ViewModel => (MainWindowViewModel)window.DataContext!;

    private async Task<DocumentTabViewModel> OpenAsync(string name, string text)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        await window.OpenFilesAsync([path]);
        await PumpAsync();
        return ViewModel.ActiveTab;
    }

    private T Named<T>(string name) where T : Control => window.FindControl<T>(name)!;

    private DocumentTabView ViewOf(DocumentTabViewModel tab)
        => window.GetVisualDescendants().OfType<DocumentTabView>().Single(view => view.DataContext == tab);

    private DocumentViewOption? Switcher => Named<ComboBox>("ViewSwitcherComboBox").SelectedItem as DocumentViewOption;

    private async Task PressAsync(Key key, RawInputModifiers modifiers)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        await PumpAsync();
    }

    [Fact]
    public async Task OpeningAFile_ShowsItInTheTitleTheContentAndTheStatusBar()
    {
        await PumpAsync();
        Assert.True(Named<Control>("EmptyState").IsVisible);
        Assert.Equal("Argonaut", window.Title);

        var tab = await OpenAsync("a.json", """{"a": [1, 2]}""");

        Assert.False(Named<Control>("EmptyState").IsVisible);
        Assert.Equal("Argonaut — a.json", window.Title);
        Assert.StartsWith(folder, Named<TextBlock>("StatusText").Text);
        Assert.IsType<JsonViewModel>(ViewOf(tab).FindControl<ContentControl>("ContentArea")!.Content);
        Assert.True(Named<Control>("CompareFileButton").IsVisible);
        Assert.Equal("JSON", Switcher?.DisplayName);
        Assert.False(Named<Control>("TabStrip").IsVisible);
        Assert.True(Named<Control>("CloseFileButton").IsEffectivelyVisible);
    }

    /// <summary>The switcher must follow the tab, and never write one tab's view - or none - into
    /// another, which would blank it or index the file again as the wrong kind.</summary>
    [Fact]
    public async Task MovingBetweenTabs_MovesTheWindow_AndTouchesNeitherDocument()
    {
        var json = await OpenAsync("a.json", """{"a": [1, 2]}""");
        var text = await OpenAsync("b.log", "plain text\nmore of it\n");
        var documents = (json.CurrentDocument, text.CurrentDocument);
        Assert.IsType<RawViewModel>(text.CurrentDocument);
        Assert.True(Named<Control>("TabStrip").IsVisible);
        Assert.False(Named<Control>("CloseFileButton").IsEffectivelyVisible);

        // Neither an empty tab nor a comparison has a view to show in the switcher.
        ViewModel.AddTab();
        await ViewModel.ActiveTab.TryCompareAsync(json.FilePath!, json.FilePath!);
        ViewModel.AddTab();
        await PumpAsync();
        Assert.Null(Switcher);

        for (int i = 0; i < 9; i++)
        {
            ViewModel.CycleTab(1);
            await PumpAsync();

            Assert.Equal(ViewModel.ActiveTab.SelectedView, Switcher);
            Assert.Equal(ViewModel.ActiveTab.Title, window.Title);
            Assert.Equal(ViewModel.ActiveTab == json, ViewOf(json).IsVisible);
            Assert.Equal(ViewModel.ActiveTab == text, ViewOf(text).IsVisible);
        }

        Assert.Equal(documents, (json.CurrentDocument, text.CurrentDocument));
        Assert.Equal(FileTypeDetector.FileKind.Json, json.SelectedView?.Kind);
        Assert.Equal(FileTypeDetector.FileKind.Unidentified, text.SelectedView?.Kind);
    }

    /// <summary>The strip has the button for a new tab, and is hidden with a single one.</summary>
    [Fact]
    public async Task WithOneDocumentOpen_TheToolbarOffersANewTab()
    {
        var button = Named<Button>("NewTabButton");
        await PumpAsync();
        Assert.False(button.IsEffectivelyVisible);

        await OpenAsync("a.json", "{}");
        Assert.True(button.IsEffectivelyVisible);

        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await PumpAsync();
        Assert.Equal(2, ViewModel.Tabs.Count);
        Assert.True(ViewModel.ActiveTab.IsUnused);
        Assert.False(button.IsEffectivelyVisible);
    }

    [Fact]
    public async Task TheSaveButton_OffersSaveAs_WhenThereIsNothingToSave()
    {
        var tab = await OpenAsync("a.log", "one\ntwo\n");
        await WaitUntilAsync(() => tab.CanSaveAs);
        await PumpAsync();
        var save = Named<Button>("SaveFileButton");
        Assert.True(save.IsEffectivelyEnabled);
        Assert.StartsWith("Save As", (string?)ToolTip.GetTip(save));

        var raw = (RawViewModel)tab.CurrentDocument!;
        raw.SetEditing(true);
        raw.TypeText("x");
        await PumpAsync();

        Assert.StartsWith("Save changes", (string?)ToolTip.GetTip(save));
    }

    /// <summary>The pointer on a tab is on its way to the close button, which is when it matters
    /// most that the tab has unsaved work.</summary>
    [Fact]
    public async Task ATabKeepsItsUnsavedMark_UnderThePointer()
    {
        await OpenAsync("a.json", "{}");
        var tab = await OpenAsync("b.log", "one\n");
        await tab.CurrentDocument!.IndexingTask;
        await PumpAsync();
        var item = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("tab") && border.DataContext == tab);
        var mark = item.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(shape => shape.Classes.Contains("unsaved"));
        Assert.False(mark.IsEffectivelyVisible);

        var raw = (RawViewModel)tab.CurrentDocument!;
        raw.SetEditing(true);
        raw.TypeText("x");
        ViewModel.CycleTab(1);
        await PumpAsync();
        var close = item.GetVisualDescendants().OfType<Button>().Single();
        Assert.Equal(0, close.Opacity);

        ((IPseudoClasses)item.Classes).Set(":pointerover", true);

        Assert.True(mark.IsEffectivelyVisible && mark.Opacity == 1);
        Assert.Equal(1, close.Opacity);
    }

    [Fact]
    public async Task ATabComesBackScrolledWhereItWasLeft()
    {
        var log = await OpenAsync("a.log", string.Join('\n', Enumerable.Range(1, 2000).Select(static i => $"line {i}")));
        await log.CurrentDocument!.IndexingTask;
        await PumpAsync();
        var surface = ViewOf(log).GetVisualDescendants().OfType<RawTextSurface>().Single();
        surface.ScrollByPixels(4000);
        await PumpAsync();
        double left = surface.VerticalOffset;
        Assert.True(left > 1000);

        await OpenAsync("b.json", "{}");
        ViewModel.ActiveTab = log;
        await PumpAsync();

        Assert.Same(surface, ViewOf(log).GetVisualDescendants().OfType<RawTextSurface>().Single());
        Assert.Equal(left, surface.VerticalOffset);
    }

    [Fact]
    public async Task AWindowMadeNarrower_KeepsTheTabOnShowInSight()
    {
        for (int i = 0; i < 9; i++)
            ViewModel.AddTab();
        await PumpAsync();

        window.Width = 760;
        await PumpAsync();

        var tab = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("tab") && border.Classes.Contains("active"));
        double right = tab.TranslatePoint(new Point(tab.Bounds.Width, 0), window)!.Value.X;
        Assert.InRange(right, 0, 760);
    }

    [Fact]
    public async Task PickingAView_ChangesTheTabOnShowOnly()
    {
        var first = await OpenAsync("a.json", """{"a": 1}""");
        var second = await OpenAsync("b.json", """{"b": 1}""");

        Named<ComboBox>("ViewSwitcherComboBox").SelectedItem =
            DocumentViewCatalog.Options.Single(static option => option.Kind == FileTypeDetector.FileKind.Unidentified);
        await WaitUntilAsync(() => second.CurrentDocument is RawViewModel);

        Assert.IsType<JsonViewModel>(first.CurrentDocument);
        ViewModel.ActiveTab = first;
        await PumpAsync();
        Assert.Equal(FileTypeDetector.FileKind.Json, Switcher?.Kind);
        ViewModel.ActiveTab = second;
        await PumpAsync();
        Assert.Equal(FileTypeDetector.FileKind.Unidentified, Switcher?.Kind);
    }

    [Fact]
    public async Task TheFindBar_ShowsTheTermOfTheTabOnShow()
    {
        var first = await OpenAsync("a.json", """{"a": "needle"}""");
        var term = Named<FindBar>("FindBarControl").FindControl<TextBox>("TermBox")!;
        term.Text = "needle";
        Assert.Equal("needle", first.FindTerm);

        var second = await OpenAsync("b.json", """{"b": 1}""");
        Assert.True(string.IsNullOrEmpty(term.Text));
        term.Text = "other";

        ViewModel.ActiveTab = first;
        Assert.Equal("needle", term.Text);
        Assert.Equal("other", second.FindTerm);
    }

    [Fact]
    public async Task TheShortcuts_AddMoveBetweenAndCloseTabs()
    {
        var first = await OpenAsync("a.json", "{}");

        await PressAsync(Key.T, RawInputModifiers.Control);
        Assert.Equal(2, ViewModel.Tabs.Count);
        Assert.True(Named<Control>("EmptyState").IsVisible);

        await PressAsync(Key.Tab, RawInputModifiers.Control);
        Assert.Same(first, ViewModel.ActiveTab);
        await PressAsync(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.NotSame(first, ViewModel.ActiveTab);
        await PressAsync(Key.D1, RawInputModifiers.Meta);
        Assert.Same(first, ViewModel.ActiveTab);
        await PressAsync(Key.D9, RawInputModifiers.Control);
        Assert.NotSame(first, ViewModel.ActiveTab);

        await PressAsync(Key.W, RawInputModifiers.Meta);
        Assert.Same(first, Assert.Single(ViewModel.Tabs));
        await PressAsync(Key.W, RawInputModifiers.Control);
        Assert.True(first.IsUnused);
    }

    [Fact]
    public async Task TheStrip_ShowsATabWhenClicked_AndClosesItWithTheMiddleButton()
    {
        var first = await OpenAsync("a.json", "{}");
        var second = await OpenAsync("b.json", "{}");
        Point On(DocumentTabViewModel tab)
        {
            var item = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("tab") && border.DataContext == tab);
            return item.TranslatePoint(new Point(20, 17), window)!.Value;
        }

        window.MouseDown(On(first), MouseButton.Left);
        window.MouseUp(On(first), MouseButton.Left);
        Assert.Same(first, ViewModel.ActiveTab);

        window.MouseDown(On(second), MouseButton.Middle);
        await PumpAsync();
        Assert.Same(first, Assert.Single(ViewModel.Tabs));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<DocumentTabView>(), view => view.DataContext == second);
    }

    /// <summary>A document view disposes its document when it leaves the window, so closing one tab
    /// must not take another's view out with it.</summary>
    [Fact]
    public async Task ClosingATab_LeavesTheOthersReadable()
    {
        var first = await OpenAsync("a.json", """{"a": 1}""");
        var second = await OpenAsync("b.json", """{"b": 1}""");
        var third = await OpenAsync("c.json", """{"c": 1}""");
        var views = (ViewOf(first), ViewOf(third));

        await ViewModel.CloseTabAsync(second);
        await PumpAsync();

        Assert.Equal(views, (ViewOf(first), ViewOf(third)));
        await first.SwitchViewAsync(FileTypeDetector.FileKind.Unidentified);
        Assert.IsType<RawViewModel>(first.CurrentDocument);
        Assert.False(first.IsFailureBannerVisible);
    }

    /// <summary>The window holds views, handlers and bindings onto its tabs; none may outlast one.</summary>
    [Fact]
    public async Task AClosedTab_IsCollected()
    {
        await OpenAsync("a.json", """{"a": 1}""");
        var closed = await OpenAndCloseAsync();

        await WaitUntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !closed.IsAlive;
        });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<WeakReference> OpenAndCloseAsync()
    {
        var tab = await OpenAsync("b.json", """{"b": 1}""");
        await ViewModel.CloseTabAsync(tab);
        await PumpAsync();
        return new WeakReference(tab);
    }
}
