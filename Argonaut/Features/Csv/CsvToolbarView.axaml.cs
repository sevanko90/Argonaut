using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Argonaut.Ui.Notifications;

namespace Argonaut.Features.Csv;

/// <summary>The CSV view's toolbar - see <see cref="CsvToolbarViewModel"/>.</summary>
public partial class CsvToolbarView : UserControl
{
    public CsvToolbarView()
    {
        InitializeComponent();
    }

    private async void OnCopyMarkdown(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CsvToolbarViewModel toolbar
            || await toolbar.MarkdownTableForClipboardAsync() is not { } table
            || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        await clipboard.SetTextAsync(table);
        ToastService.Show("Markdown table copied to clipboard");
    }

    private async void OnSaveMarkdown(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CsvToolbarViewModel toolbar)
            await toolbar.SaveMarkdownTableAsync();
    }
}
