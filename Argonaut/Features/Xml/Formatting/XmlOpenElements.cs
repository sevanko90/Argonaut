using System;
using System.Collections.Generic;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Formatting;

/// <summary>The elements open at a point in a document, by where their start tags are. Names are
/// read from the document when a close tag needs matching.</summary>
internal sealed class XmlOpenElements(IByteSource document)
{
    private readonly List<long> starts = [];

    public int Count => this.starts.Count;

    public void Push(long tagStart) => this.starts.Add(tagStart);

    /// <summary>The innermost open element the close tag at <paramref name="closeTag"/> names, or
    /// -1 when it closes nothing.</summary>
    public int FindMatch(long closeTag)
    {
        for (int i = this.starts.Count - 1; i >= 0; i--)
        {
            if (IsClosedBy(document, this.starts[i], closeTag))
                return i;
        }

        return -1;
    }

    /// <summary>Closes the element at <paramref name="index"/> and every one inside it.</summary>
    public void PopTo(int index) => this.starts.RemoveRange(index, this.starts.Count - index);

    /// <summary>Whether the close tag at <paramref name="closeTag"/> has the name of the start tag
    /// at <paramref name="startTag"/>.</summary>
    public static bool IsClosedBy(IByteSource document, long startTag, long closeTag)
    {
        long name = startTag + 1;
        long closeName = closeTag + 2;
        long length = XmlAttributeScanner.ElementNameEnd(document, startTag) - name;
        if (XmlAttributeScanner.ElementNameEnd(document, closeTag + 1) - closeName != length)
            return false;

        while (length > 0)
        {
            var expected = document.GetContiguousSpan(name, (int)Math.Min(4096, length));
            var actual = document.GetContiguousSpan(closeName, expected.Length);
            if (actual.IsEmpty || !expected.StartsWith(actual))
                return false;

            name += actual.Length;
            closeName += actual.Length;
            length -= actual.Length;
        }

        return true;
    }
}
