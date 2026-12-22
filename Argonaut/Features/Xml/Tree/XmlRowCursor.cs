using System;
using System.Collections.Generic;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Tree;

/// <summary>
/// Walks a tree's rows with each start tag's attributes as rows between the element's own row and
/// what follows it. A default namespace declaration (<c>xmlns="..."</c>) has no row: it stays with
/// the element's name wherever in the tag it is written, since an element has at most one and it
/// says what the element is rather than something about it. Prefixed declarations are attributes
/// like any other, since a root element may hold a dozen.
///
/// Stands on a row of the tree's cursor, and optionally on one of that element's attributes;
/// every step between attributes re-reads the tag from the bytes, so nothing is held for a tag
/// however many it has. A collapsed element stays one row: collapsed means one line.
/// </summary>
public sealed class XmlRowCursor : ITreeRowCursor
{
    private readonly ITreeRowCursor rows;
    private readonly IByteSource bytes;
    private readonly XmlRowSource options;

    // The attribute stood on, or null on the tree's own row.
    private XmlAttribute? attribute;
    private long attributeOrdinal;

    internal XmlRowCursor(ITreeRowCursor rows, IByteSource bytes, XmlRowSource options)
    {
        this.rows = rows;
        this.bytes = bytes;
        this.options = options;
    }

    public TreeRow Current { get; private set; }

    public IEnumerable<TreeRow> Ancestors
    {
        get
        {
            foreach (var ancestor in rows.Ancestors)
                yield return ancestor;

            if (attribute is not null)
                yield return rows.Current;
        }
    }

    public ITreeRowCursor Clone() => new XmlRowCursor(rows.Clone(), bytes, options)
    {
        attribute = attribute,
        attributeOrdinal = attributeOrdinal,
        Current = Current,
    };

    public bool MoveToStart() => rows.MoveToStart() && StandOnElement();

    public bool MoveToEnd() => rows.MoveToEnd() && StandOnLastAttributeBefore(long.MaxValue);

    public bool MoveNext()
    {
        if (Splits(rows.Current))
        {
            long position = attribute?.End ?? AttributesStart();
            if (TryReadOwnLine(ref position, out var next))
                return StandOn(next, attribute is null ? 0 : attributeOrdinal + 1);
        }

        return rows.MoveNext() && StandOnElement();
    }

    public bool MovePrevious() => attribute is { } current
        ? StandOnLastAttributeBefore(current.Start)
        : rows.MovePrevious() && StandOnLastAttributeBefore(long.MaxValue);

    /// <summary>An offset inside a split start tag is its attribute's row, or the element's for the
    /// default namespace; one after the attributes - a text-only element's text - is on the last
    /// one's.</summary>
    public bool SeekTo(long position)
    {
        if (!rows.SeekTo(position))
            return false;

        StandOnElement();
        if (!Splits(rows.Current))
            return true;

        long at = AttributesStart();
        if (position < at || (Current.Detail is XmlSplitStartTag { DefaultNamespace: { } declared }
                              && position >= declared.Start && position < declared.End))
            return true;

        XmlAttribute? found = null;
        long ordinal = -1;
        while ((found is not { } passed || passed.End <= position) && TryReadOwnLine(ref at, out var read))
        {
            found = read;
            ordinal++;
        }

        return found is not { } target || StandOn(target, ordinal);
    }

    /// <summary>Whether a row's element may have attribute rows: an element shown in full.</summary>
    private bool Splits(in TreeRow row)
        => options.AttributesOnOwnLines && (XmlNodeKind)row.Node.FormatKind switch
        {
            XmlNodeKind.Element => row is { Shape: TreeRowShape.Open, IsExpanded: true },
            XmlNodeKind.TextElement or XmlNodeKind.EmptyElement => true,
            _ => false,
        };

    private long AttributesStart() => XmlAttributeScanner.ElementNameEnd(bytes, rows.Current.Node.ValueStart);

    /// <summary>The next attribute with a row of its own: any but the default namespace.</summary>
    private bool TryReadOwnLine(ref long position, out XmlAttribute read)
    {
        while (XmlAttributeScanner.TryReadNext(bytes, ref position, out read))
        {
            if (!IsDefaultNamespace(read))
                return true;
        }

        return false;
    }

    private bool IsDefaultNamespace(XmlAttribute candidate)
    {
        Span<byte> name = stackalloc byte[5];
        return candidate.NameEnd - candidate.Start == name.Length
            && bytes.CopyTo(candidate.Start, name) == name.Length && name.SequenceEqual("xmlns"u8);
    }

    private bool StandOnElement()
    {
        attribute = null;
        Current = rows.Current;
        if (!Splits(Current))
            return true;

        long position = AttributesStart();
        XmlAttribute? defaultNamespace = null;
        bool hasOwnLines = false;
        while ((defaultNamespace is null || !hasOwnLines) && XmlAttributeScanner.TryReadNext(bytes, ref position, out var read))
        {
            if (IsDefaultNamespace(read))
                defaultNamespace ??= read;
            else
                hasOwnLines = true;
        }

        if (hasOwnLines)
            Current = Current with { Detail = new XmlSplitStartTag(defaultNamespace) };
        return true;
    }

    /// <summary>Stands on the element's last attribute row that starts before
    /// <paramref name="before"/>, or its own row. Read forward from the element's name: a tag cannot
    /// be read backwards, since only its start says which quotes open a value.</summary>
    private bool StandOnLastAttributeBefore(long before)
    {
        StandOnElement();
        if (!Splits(rows.Current))
            return true;

        long position = AttributesStart();
        XmlAttribute? last = null;
        long ordinal = -1;
        while (TryReadOwnLine(ref position, out var read) && read.Start < before)
        {
            last = read;
            ordinal++;
        }

        return last is not { } found || StandOn(found, ordinal);
    }

    private bool StandOn(XmlAttribute target, long ordinal)
    {
        attribute = target;
        attributeOrdinal = ordinal;
        var element = rows.Current;
        long position = target.End;
        bool isLast = !TryReadOwnLine(ref position, out _);
        var node = new TreeNode(target.Start, target.Start, target.End, IsContainer: false, (byte)XmlNodeKind.Attribute);
        Current = new TreeRow(TreeRowShape.Leaf, node, target.Start, element.Depth + 1, ordinal, element.Node.FormatKind,
            element.Node.ValueStart, IsExpanded: false, new XmlAttributeRow(element.Node, target, isLast));
        return true;
    }
}
