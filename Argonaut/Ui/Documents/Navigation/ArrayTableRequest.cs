using Argonaut.Engine.Bytes;

namespace Argonaut.Ui.Documents.Navigation;

/// <summary>
/// One "view this array as a table" request, fully resolved by the JSON document that made it.
/// </summary>
/// <param name="Origin">The input the array is in.</param>
/// <param name="Offset">Byte offset of the array's opening bracket, relative to the whole input -
/// the document making the request is responsible for converting out of its own coordinates first;
/// a nested document's offsets are relative to its own sub-range.</param>
/// <param name="Length">Byte length of the array, opening bracket through closing bracket
/// inclusive, so [Offset, Offset + Length) is a valid JSON document on its own.</param>
/// <param name="ArrayPath">JSONPath the array sits at in the source document - the banner's
/// text, and where Back navigates to.</param>
public readonly record struct ArrayTableRequest(IByteOrigin Origin, long Offset, long Length, string ArrayPath);
