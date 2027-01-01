using Argonaut.Engine.Bytes;

namespace Argonaut.Ui.Documents.Navigation;

/// <summary>
/// Where a document sends the user next, when that is not within the document itself: its bytes in
/// the text view, one of its arrays as a table, a value it decoded as a document of its own.
/// Implemented by whatever hosts the document and handed to it when it is built, so a document
/// never learns what the host is, and a request always reaches the host it was opened in.
///
/// Requests, not results: each returns at once, and the host may ask the user something first or
/// decline. UI thread only.
/// </summary>
public interface IDocumentNavigation
{
    /// <summary>Shows <paramref name="range"/> of the open input in the text view.</summary>
    void ShowInTextView(ByteRange range);

    /// <summary>Opens an array of the open input as a table.</summary>
    void OpenArrayTable(ArrayTableRequest request);

    /// <summary>Opens bytes as a document of their own.</summary>
    void OpenDocument(OpenDocumentRequest request);
}
