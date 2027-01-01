using Argonaut.Engine.Bytes;
using Argonaut.Ui.Documents.Navigation;

namespace Argonaut.Tests.Support;

/// <summary>Remembers what a document asked of its host, and does none of it.</summary>
public sealed class RecordingDocumentNavigation : IDocumentNavigation
{
    public List<ByteRange> ShownInText { get; } = [];

    public List<ArrayTableRequest> ArrayTables { get; } = [];

    public List<OpenDocumentRequest> OpenedDocuments { get; } = [];

    public void ShowInTextView(ByteRange range) => ShownInText.Add(range);

    public void OpenArrayTable(ArrayTableRequest request) => ArrayTables.Add(request);

    public void OpenDocument(OpenDocumentRequest request) => OpenedDocuments.Add(request);
}
