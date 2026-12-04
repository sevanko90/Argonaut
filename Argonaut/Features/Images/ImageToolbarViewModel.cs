using System.ComponentModel;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Ui.Documents;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Images;

/// <summary>
/// The image view's toolbar: what the image is, fitted or at actual size, and - as the hex view
/// offers - saving a copy of its bytes or opening it in another app.
/// </summary>
public sealed class ImageToolbarViewModel : ObservableObject
{
    private readonly IByteOrigin origin;
    private readonly IDocumentExportActions? actions;
    private readonly ImageViewModel document;

    public ImageToolbarViewModel(IByteOrigin origin, IDocumentExportActions? actions, ImageViewModel document)
    {
        this.origin = origin;
        this.actions = actions;
        this.document = document;
        document.PropertyChanged += OnDocumentChanged;
    }

    /// <summary>"PNG image · 1,920 × 1,080", or null before the header is read.</summary>
    public string? Description => this.document.Header is { } header ? $"{header.FormatName} image · {header.Width:N0} × {header.Height:N0}" : null;

    public bool HasDescription => Description is not null;

    public bool ShowsActualSize
    {
        get => this.document.ShowsActualSize;
        set => this.document.ShowsActualSize = value;
    }

    public bool OffersActions => this.actions is not null;

    public Task SaveCopyAsync() => this.actions?.SaveCopyAsync(this.origin) ?? Task.CompletedTask;

    public Task OpenInDefaultAppAsync() => this.actions?.OpenInDefaultAppAsync(this.origin) ?? Task.CompletedTask;

    private void OnDocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImageViewModel.Header))
        {
            OnPropertyChanged(nameof(Description));
            OnPropertyChanged(nameof(HasDescription));
        }
        else if (e.PropertyName == nameof(ImageViewModel.ShowsActualSize))
        {
            OnPropertyChanged(nameof(ShowsActualSize));
        }
    }
}
