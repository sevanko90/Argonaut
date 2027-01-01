using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Argonaut.Shell.Tabs;

/// <summary>The window's tabs: click one to show it, its close button or the middle button to close
/// it. What closing asks, and which tab is next, is <see cref="MainWindowViewModel"/>'s.</summary>
public partial class TabStripView : UserControl
{
    public TabStripView()
    {
        InitializeComponent();

        // A plain mouse wheel has no sideways motion, and sideways is the only way the strip goes.
        TabScroller.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);

        // A window made narrower must not leave the tab on show out of sight. Once the tabs have
        // been laid out at the new width, hence the later turn.
        TabScroller.SizeChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is MainWindowViewModel window)
                Reveal(window.ActiveTab);
        });
    }

    /// <summary>Scrolls <paramref name="tab"/> into sight.</summary>
    public void Reveal(DocumentTabViewModel tab) => TabItems.ContainerFromItem(tab)?.BringIntoView();

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        double delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        TabScroller.Offset = TabScroller.Offset.WithX(TabScroller.Offset.X - delta * 50);
        e.Handled = true;
    }

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel window || (sender as Control)?.DataContext is not DocumentTabViewModel tab)
            return;

        var pressed = e.GetCurrentPoint(this).Properties;
        if (pressed.IsMiddleButtonPressed)
            _ = window.CloseTabAsync(tab);
        else if (pressed.IsLeftButtonPressed)
            window.ActiveTab = tab;
        else
            return;

        e.Handled = true;
    }

    private void OnCloseTab(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel window && (sender as Control)?.DataContext is DocumentTabViewModel tab)
            _ = window.CloseTabAsync(tab);
    }

    private void OnNewTab(object? sender, RoutedEventArgs e) => (DataContext as MainWindowViewModel)?.AddTab();
}
