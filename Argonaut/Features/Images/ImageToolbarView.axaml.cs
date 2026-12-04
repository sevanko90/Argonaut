using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Argonaut.Features.Images;

/// <summary>The image view's toolbar - see <see cref="ImageToolbarViewModel"/>.</summary>
public partial class ImageToolbarView : UserControl
{
    public ImageToolbarView()
    {
        InitializeComponent();
    }

    private async void OnSaveCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ImageToolbarViewModel toolbar)
            await toolbar.SaveCopyAsync();
    }

    private async void OnOpenInDefaultApp(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ImageToolbarViewModel toolbar)
            await toolbar.OpenInDefaultAppAsync();
    }
}
