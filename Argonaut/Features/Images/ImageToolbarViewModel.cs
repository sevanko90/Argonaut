using System;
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

    /// <summary>"PNG image · 1,920 × 1,080 px", or null before the header is read.</summary>
    public string? Description => this.document.Header is { } header ? $"{header.FormatName} image · {header.Width:N0} × {header.Height:N0} px" : null;

    public bool HasDescription => Description is not null;

    /// <summary>"shown at 960 × 540 px" while the picture is drawn at another size than its own,
    /// else null.</summary>
    public string? ShownText => this.document is { IsScaled: true, ShownSize: { } shown } ? $"shown at {shown.Width:N0} × {shown.Height:N0} px" : null;

    /// <summary>The badge beside it: "Scaled to 50%" (rounded, never to 0% or 100%).</summary>
    public string? ScaleText => this.document is { IsScaled: true, ShownScale: { } scale } ? $"Scaled to {Percent(scale)}" : null;

    public bool IsScaled => this.document.IsScaled;

    private static string Percent(double scale)
    {
        double percent = scale * 100;
        return percent switch
        {
            < 1 => "<1%",
            > 99 and < 100 => ">99%",
            _ => $"{Math.Round(percent):N0}%",
        };
    }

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
        else if (e.PropertyName is nameof(ImageViewModel.IsScaled) or nameof(ImageViewModel.ShownSize))
        {
            OnPropertyChanged(nameof(ShownText));
            OnPropertyChanged(nameof(ScaleText));
            OnPropertyChanged(nameof(IsScaled));
        }
        else if (e.PropertyName == nameof(ImageViewModel.ShowsActualSize))
        {
            OnPropertyChanged(nameof(ShowsActualSize));
        }
    }
}
