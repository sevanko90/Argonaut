using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Xml.Tree;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Hints;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.Rows;
using Argonaut.Ui.Tree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Argonaut.Features.Xml;

/// <summary>
/// The XML tree: a <see cref="TreeSurface"/> over the view model's <see cref="XmlViewModel.Rows"/>,
/// a pan scrollbar under it, and the <see cref="TreePathBar"/>. Everything a row does beyond selecting and
/// expanding arrives as a link the surface raises - the jump to the raw view for a truncated
/// value - and is acted on here.
/// </summary>
public partial class XmlView : UserControl
{
    private XmlViewModel? subscribedViewModel;
    private DateSchemeFlyout? dateSchemeFlyout;

    private readonly RowScrollBars scrollBars;

    public XmlView()
    {
        InitializeComponent();

        Loaded += OnLoaded;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        ActualThemeVariantChanged += OnThemeChanged;

        Surface.SelectionChanged += OnSurfaceSelectionChanged;
        Surface.LinkClicked += OnLinkClicked;
        HintCard.OpenRequested += decoded => subscribedViewModel?.OpenDecodedValue(decoded);
        Surface.ExpandLimitReached += OnExpandLimitReached;
        Surface.SizeChanged += OnSurfaceSizeChanged;
        scrollBars = new RowScrollBars(Surface, VerticalScrollBar, PanScrollBar);

        // Right-click opens the node menu. The surface has already selected the row on the
        // press, so the menu acts on what is now selected.
        Surface.AddHandler(PointerReleasedEvent, OnSurfacePointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ApplyRunBrushes();
        scrollBars.Refresh();
        ApplyPendingReveal();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyRunBrushes();

    /// <summary>The row palette, from the theme - again whenever the theme changes.</summary>
    private void ApplyRunBrushes() => XmlTreePalette.Apply(Surface, this);

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        Loaded -= OnLoaded;
        DataContextChanged -= OnDataContextChanged;
        ActualThemeVariantChanged -= OnThemeChanged;
        Surface.SelectionChanged -= OnSurfaceSelectionChanged;
        Surface.LinkClicked -= OnLinkClicked;
        Surface.ExpandLimitReached -= OnExpandLimitReached;
        Surface.SizeChanged -= OnSurfaceSizeChanged;
        scrollBars.Dispose();
        Surface.RemoveHandler(PointerReleasedEvent, OnSurfacePointerReleased);

        UnsubscribeViewModel();

        // Let go of the tree before the view model releases the bytes it reads.
        Surface.Document = null;
        if (DataContext is IDisposable d)
            d.Dispose();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribeViewModel();

        if (DataContext is XmlViewModel vm)
        {
            subscribedViewModel = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.RevealRequested += OnRevealRequested;
            vm.RowsInvalidated += OnRowsInvalidated;
            vm.ExpansionReset += OnExpansionReset;
            vm.RowsReflowed += OnRowsReflowed;
            Surface.Document = vm.Rows;
            Surface.HighlightTerm = vm.HighlightTerm;
            ApplyPendingReveal();
        }
        else
        {
            Surface.Document = null;
        }

        scrollBars.Refresh();
    }

    private void UnsubscribeViewModel()
    {
        if (subscribedViewModel is null)
            return;

        subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        subscribedViewModel.RevealRequested -= OnRevealRequested;
        subscribedViewModel.RowsInvalidated -= OnRowsInvalidated;
        subscribedViewModel.ExpansionReset -= OnExpansionReset;
        subscribedViewModel.RowsReflowed -= OnRowsReflowed;
        subscribedViewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not XmlViewModel vm)
            return;

        if (e.PropertyName is null or nameof(XmlViewModel.HighlightTerm))
        {
            Surface.HighlightTerm = vm.HighlightTerm;
            Surface.CurrentMatch = vm.CurrentMatchIn(Surface.SelectedRow);
        }
    }

    private void OnRevealRequested(object? sender, EventArgs e) => ApplyPendingReveal();

    /// <summary>Shows the view model's pending reveal once the surface can: it needs a document
    /// and a height to centre the row in.</summary>
    private void ApplyPendingReveal()
    {
        if (subscribedViewModel is not { PendingReveal: { } offset } vm || Surface.Document is null || Surface.Bounds.Height <= 0)
            return;

        vm.ClearPendingReveal();
        Surface.Reveal(offset, expandAncestors: true);
        Surface.CurrentMatch = vm.CurrentMatchIn(Surface.SelectedRow);
    }

    private void OnRowsInvalidated(object? sender, EventArgs e)
    {
        Surface.InvalidateRows();
        Surface.InvalidateGutters();
        scrollBars.Refresh();
    }

    private void OnExpansionReset(object? sender, EventArgs e) => Surface.Reseat();

    private void OnRowsReflowed(object? sender, EventArgs e)
    {
        Surface.ReflowRows();
        Surface.CurrentMatch = subscribedViewModel?.CurrentMatchIn(Surface.SelectedRow);
        scrollBars.Refresh();
    }

    private void OnSurfaceSelectionChanged(object? sender, EventArgs e)
        => subscribedViewModel?.OnRowSelected(Surface.SelectedRow);

    private void OnExpandLimitReached(object? sender, EventArgs e) => ToastService.Show("Expanded to the display limit");

    private void OnLinkClicked(object? sender, TreeLinkClickedEventArgs e)
    {
        switch (e.Link)
        {
            case ViewInRawLink raw:
                subscribedViewModel?.ShowOffsetInText(raw.Offset);
                break;
            case DateSchemeLink hint:
                if (subscribedViewModel is { } hinted)
                    (dateSchemeFlyout ??= new DateSchemeFlyout()).Show(Surface, hinted.HintSettings, hint.ValueOffset);
                break;
            case ExpandHintLink expand:
                _ = ShowHintCardAsync(expand, e.Bounds);
                break;
            case OpenUrlLink url:
                subscribedViewModel?.OpenAddress(url.Address);
                break;
        }
    }

    /// <summary>Opens the card by the clicked chip with what its value encodes, decoded first off
    /// the UI thread.</summary>
    private async Task ShowHintCardAsync(ExpandHintLink link, Rect chip)
    {
        if (subscribedViewModel is not { } vm)
            return;

        var shown = await vm.PreviewHintAsync(link);
        if (shown is null)
        {
            ToastService.Show("That value doesn't decode after all.");
            return;
        }

        HintCard.Show(shown, chip);
    }

    /// <summary>
    /// Right-click offers what can be done with the node under the pointer. The menu's items act
    /// on the selection, as the footer's buttons do, and the press has already selected the row
    /// clicked - a closing row stands for the container it closes.
    /// </summary>
    private void OnSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right || subscribedViewModel is not { SelectedRow: not null } vm)
            return;

        e.Handled = true;
        BuildNodeMenu(vm).ShowAt(Surface, showAtPointer: true);
    }

    /// <summary>The menu for the selected row, built each time since it names the element's own
    /// attributes.</summary>
    internal MenuFlyout BuildNodeMenu(XmlViewModel vm)
    {
        var menu = new MenuFlyout();
        // Copy value first: it is what right-click did on its own, and still the likeliest want.
        AddNodeMenuItem(menu, "Copy value", OnCopyValueClick);
        AddAttributeItems(menu, vm);
        AddNodeMenuItem(menu, "Copy XPath", OnCopyPathClick);
        AddNodeMenuItem(menu, "Show in text view", OnShowInTextClick);
        return menu;
    }

    /// <summary>On an attribute's own row, copying it with its name; on an element's, a submenu of
    /// its attributes for copying a value and one for copying a name and value.</summary>
    private void AddAttributeItems(MenuFlyout menu, XmlViewModel vm)
    {
        if (vm.SelectedAttribute is { } own)
        {
            AddNodeMenuItem(menu, "Copy name and value", (_, _) => _ = CopyAsync(vm.AttributeText(own), "Attribute copied to clipboard"));
            return;
        }

        var attributes = vm.SelectedAttributes(XmlViewModel.ListedAttributes);
        if (attributes.Count == 0)
            return;

        var values = new MenuItem { Header = "Copy attribute value" };
        var pairs = new MenuItem { Header = "Copy attribute name and value" };
        foreach (var attribute in attributes)
        {
            string name = vm.AttributeNameText(attribute);
            values.Items.Add(AttributeItem(name, () => CopyAsync(vm.AttributeValueText(attribute), "Attribute value copied to clipboard")));
            pairs.Items.Add(AttributeItem(name, () => CopyAsync(vm.AttributeText(attribute), "Attribute copied to clipboard")));
        }

        if (attributes.Count > 1)
        {
            pairs.Items.Add(new Separator());
            pairs.Items.Add(AttributeItem("All attributes", () => CopyAsync(vm.AllAttributesText(), "Attributes copied to clipboard")));
        }

        menu.Items.Add(values);
        menu.Items.Add(pairs);
    }

    /// <summary>The label is a text block, not a string header: a menu reads an underscore in a
    /// string as an access key, and drops it.</summary>
    private static MenuItem AttributeItem(string label, Func<Task> copy)
    {
        var item = new MenuItem { Header = new TextBlock { Text = label } };
        item.Click += (_, _) => _ = copy();
        return item;
    }

    private async Task CopyAsync(string copied, string message)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        await clipboard.SetTextAsync(copied);
        ToastService.Show(message);
    }

    private static void AddNodeMenuItem(MenuFlyout menu, string header, EventHandler<RoutedEventArgs> click)
    {
        var item = new MenuItem { Header = header };
        item.Click += click;
        menu.Items.Add(item);
    }

    private async void OnCopyValueClick(object? sender, RoutedEventArgs e) => await PathBar.CopyValueAsync();

    private async void OnCopyPathClick(object? sender, RoutedEventArgs e) => await PathBar.CopyPathAsync();

    private void OnShowInTextClick(object? sender, RoutedEventArgs e) => subscribedViewModel?.ShowSelectionInText();

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyPendingReveal();
}
