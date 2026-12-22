namespace Argonaut.Features.Xml.Indexing;

/// <summary>One attribute of a start tag, as offsets into the document.</summary>
/// <param name="Start">The first byte of its name - which is empty in a damaged tag holding a
/// value nothing names.</param>
/// <param name="NameEnd">One past its name.</param>
/// <param name="ValueStart">The first byte of its value, inside the quotes. An attribute with no
/// value has an empty one at <paramref name="NameEnd"/>.</param>
/// <param name="ValueEnd">One past its value, inside the quotes.</param>
/// <param name="End">One past the whole of it, its closing quote included.</param>
public readonly record struct XmlAttribute(long Start, long NameEnd, long ValueStart, long ValueEnd, long End);
