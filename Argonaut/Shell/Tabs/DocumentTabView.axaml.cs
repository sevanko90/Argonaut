using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Argonaut.Shell.Tabs;

/// <summary>
/// One tab's content: the request pane, the failure banner and the document. Every tab's view stays
/// in the window while the tab is open, hidden when another is on show, because a document view
/// disposes its document when it leaves the window - and keeps its scrolling, selection and undo
/// while it does not.
/// </summary>
public partial class DocumentTabView : UserControl
{
    private Control? lastFocused;

    public DocumentTabView()
    {
        InitializeComponent();
        AddHandler(GotFocusEvent, (_, e) => lastFocused = e.Source as Control, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Puts the keyboard back where it was when this tab was last on show, or in the
    /// document.</summary>
    public void RestoreFocus()
    {
        if (lastFocused is not { IsEffectivelyVisible: true } control || !control.Focus())
            FocusContent();
    }

    public void FocusContent() => ContentArea.Focus();

    private void OnJumpToFailureLine(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DocumentTabViewModel tab)
            _ = tab.JumpToRawOffsetAsync(tab.CurrentDocument?.IndexFailure?.ByteOffset ?? 0);
    }
}
