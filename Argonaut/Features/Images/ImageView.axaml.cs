using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Argonaut.Features.Images;

/// <summary>The image view - see <see cref="ImageViewModel"/>. Reports the size the picture is
/// laid out at, for the toolbar to say whether it is scaled.</summary>
public partial class ImageView : UserControl
{
    public ImageView()
    {
        InitializeComponent();
        Shown.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty)
                ReportShownSize();
        };
    }

    /// <summary>A turn later rather than inline: bounds change during the arrange pass, and what
    /// this sets off re-lays out the toolbar, another control.</summary>
    private void ReportShownSize()
        => Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is ImageViewModel image)
                image.RecordShownSize(Shown.Bounds.Width, Shown.Bounds.Height);
        });
}
