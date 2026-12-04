using System.ComponentModel;
using System.Threading.Tasks;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.Csv;

/// <summary>
/// The CSV view's toolbar: the document as a Markdown table, copied or saved. Both wait for the
/// whole document to be indexed - the table is written from all of it.
/// </summary>
public sealed class CsvToolbarViewModel : ObservableObject
{
    private readonly CsvViewModel document;

    public CsvToolbarViewModel(CsvViewModel document)
    {
        this.document = document;
        document.PropertyChanged += OnDocumentChanged;
    }

    public bool IsIndexed => this.document.IsIndexed;

    public bool CanSaveMarkdown => this.document.CanSaveMarkdown;

    public Task<string?> MarkdownTableForClipboardAsync() => this.document.MarkdownTableForClipboardAsync();

    public Task SaveMarkdownTableAsync() => this.document.SaveMarkdownTableAsync();

    private void OnDocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CsvViewModel.IsIndexed))
            OnPropertyChanged(nameof(IsIndexed));
    }
}
