using System.Text;
using System.Text.Json;
using Argonaut.Features.Xml;
using Argonaut.Tests.Support;
using Argonaut.Ui.Tree;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static Argonaut.Tests.Support.HeadlessUi;

namespace Argonaut.Tests.Features.Xml;

/// <summary>
/// Attributes in the XML view: the toolbar's choice of lines of their own, applied live and
/// remembered, what selecting an attribute's row says, and copying attributes from the menu.
/// </summary>
public sealed class XmlViewAttributeTests : IDisposable
{
    private const string Sample =
        "<root><item my_id=\"1\" href=\"?a=1&amp;b=2\">text</item><bare/><group k=\"v\"><leaf/></group><many a=\"urn:a\" xmlns=\"urn:n\"/></root>";

    private readonly string path = Path.Combine(Path.GetTempPath(), $"attributes-{Guid.NewGuid():N}.xml");

    public void Dispose() => File.Delete(path);

    private async Task WithView(Func<Window, XmlViewModel, TreeSurface, Task> body, XmlViewSettings? settings = null)
    {
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(Sample));
        var vm = new XmlViewModel(settings ?? new XmlViewSettings());
        var window = new Window { Width = 900, Height = 500 };
        try
        {
            await vm.LoadAsync(path);
            await vm.IndexingTask;
            window.Content = new XmlView { DataContext = vm };
            window.Show();
            await PumpAsync();
            await body(window, vm, window.GetVisualDescendants().OfType<TreeSurface>().Single());
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    private static int At(string text) => Sample.IndexOf(text, StringComparison.Ordinal);

    [AvaloniaFact]
    public Task TheToggleSplitsAndJoinsTheRowsAndIsRemembered()
    {
        var settings = new XmlViewSettings();
        return WithView(async (_, vm, surface) =>
        {
            int joined = surface.RealizedRows.Count;
            vm.Reveal(At("href"));
            await PumpAsync();
            Assert.Equal("/root/item", vm.SelectedPath);

            vm.Toolbar!.AttributesOnOwnLines = true;

            Assert.True(settings.AttributesOnOwnLines);
            Assert.Equal(joined + 4, surface.RealizedRows.Count); // two on item, one on the open group, one on many
            Assert.Equal("<item", surface.SelectedRowText);

            vm.Reveal(At("href"));
            await PumpAsync();
            Assert.Equal("/root/item/@href", vm.SelectedPath);
            Assert.Equal("?a=1&amp;b=2", vm.SelectedValueText);
            Assert.Equal(At("href"), vm.SelectedByteRange!.Value.Offset);

            vm.Toolbar.AttributesOnOwnLines = false;

            Assert.Equal(joined, surface.RealizedRows.Count);
            Assert.Equal("/root/item", vm.SelectedPath);
            Assert.Equal("text", vm.SelectedValueText);
        }, settings);
    }

    [AvaloniaFact]
    public Task ARememberedChoiceOpensSplit() => WithView((_, vm, surface) =>
    {
        Assert.True(vm.Toolbar!.AttributesOnOwnLines);
        Assert.Contains(surface.RealizedRows, r => r.Start == At("href"));
        return Task.CompletedTask;
    }, new XmlViewSettings { AttributesOnOwnLines = true });

    [AvaloniaFact]
    public Task AnAttributePathGoesToTheAttribute() => WithView(async (_, vm, _) =>
    {
        await vm.NavigateToPathAsync("/root/item/@href");
        await PumpAsync();
        Assert.Equal("/root/item/@href", vm.SelectedPath);
    }, new XmlViewSettings { AttributesOnOwnLines = true });

    [AvaloniaFact]
    public Task TheMenuCopiesAnAttributesValueOrItsNameAndValue() => WithView(async (window, vm, surface) =>
    {
        var view = (XmlView)window.Content!;
        vm.Reveal(At("<item"));
        await PumpAsync();
        var menu = view.BuildNodeMenu(vm).Items.OfType<MenuItem>().ToList();
        var values = menu.Single(i => i.Header as string == "Copy attribute value").Items.OfType<MenuItem>().ToList();
        var pairs = menu.Single(i => i.Header as string == "Copy attribute name and value").Items.OfType<MenuItem>().ToList();

        Assert.Equal(["my_id", "href"], values.Select(Label));
        Assert.Equal(["my_id", "href", "All attributes"], pairs.Select(Label));
        Assert.Equal("?a=1&amp;b=2", await Clicked(window, values[1]));
        Assert.Equal("my_id=\"1\"", await Clicked(window, pairs[0]));
        Assert.Equal("my_id=\"1\"\nhref=\"?a=1&amp;b=2\"", await Clicked(window, pairs[2]));
    });

    [AvaloniaFact]
    public Task AnElementWithNoAttributesOffersNone() => WithView(async (window, vm, _) =>
    {
        vm.Reveal(At("<bare"));
        await PumpAsync();
        Assert.DoesNotContain(((XmlView)window.Content!).BuildNodeMenu(vm).Items.OfType<MenuItem>(),
            i => i.Header is string header && header.Contains("attribute", StringComparison.Ordinal));
    });

    [AvaloniaFact]
    public Task AMatchInANamespacePulledUpToItsElementIsTheCurrentOneThere() => WithView((_, vm, surface) =>
    {
        // "urn" is also in the attribute written before the namespace, which has a row of its own.
        vm.HighlightTerm = "urn";
        vm.RevealMatch(At("urn:n"));
        Assert.Equal(At("<many"), surface.SelectedRow!.Value.Start);
        Assert.Equal(0, vm.CurrentMatchIn(surface.SelectedRow)!.Value.Occurrence);
        return Task.CompletedTask;
    }, new XmlViewSettings { AttributesOnOwnLines = true });

    [AvaloniaFact]
    public Task AnAttributesOwnRowCopiesItself() => WithView(async (window, vm, _) =>
    {
        vm.Reveal(At("href"));
        await PumpAsync();
        var pair = ((XmlView)window.Content!).BuildNodeMenu(vm).Items.OfType<MenuItem>().Single(i => i.Header as string == "Copy name and value");
        Assert.Equal("href=\"?a=1&amp;b=2\"", await Clicked(window, pair));
    }, new XmlViewSettings { AttributesOnOwnLines = true });

    [Fact]
    public void SettingsThatLeaveTheChoiceOutKeepAttributesInline()
        => Assert.False(JsonSerializer.Deserialize("{\"expandDepth\":3}", XmlViewSettings.JsonTypeInfo)!.AttributesOnOwnLines);

    private static string? Label(MenuItem item) => ((TextBlock)item.Header!).Text;

    private static async Task<string?> Clicked(Window window, MenuItem item)
    {
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await PumpAsync();
        return await window.Clipboard!.TryGetTextAsync();
    }
}
