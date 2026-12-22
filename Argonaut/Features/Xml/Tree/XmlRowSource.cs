using System;
using System.Collections.Generic;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Ui.Tree;

namespace Argonaut.Features.Xml.Tree;

/// <summary>
/// The rows an XML view draws: the document's tree, and with <see cref="AttributesOnOwnLines"/>
/// on, a row per attribute under each start tag. Attributes are rows of the view, not nodes of the
/// tree: the index, its ordinals and the expansion know nothing of them, so turning them on or off
/// re-reads only what is on screen.
/// </summary>
public sealed class XmlRowSource(TreeDocument tree, IByteSource bytes) : ITreeRowSource
{
    /// <summary>Whether attributes have rows of their own. A cursor already standing on a row
    /// shows a change after its next seek.</summary>
    public bool AttributesOnOwnLines { get; set; }

    public ITreeRowPainter Painter => tree.Painter;

    public IReadOnlyList<ITreeGutter> Gutters => tree.Gutters;

    public event EventHandler? Grew
    {
        add => tree.Grew += value;
        remove => tree.Grew -= value;
    }

    public event EventHandler? Closing
    {
        add => tree.Closing += value;
        remove => tree.Closing -= value;
    }

    public ITreeRowCursor NewCursor() => new XmlRowCursor(tree.NewCursor(), bytes, this);

    public void Toggle(in TreeRow row) => tree.Toggle(row);

    public void SetExpanded(in TreeRow row, bool expanded) => tree.SetExpanded(row, expanded);

    public bool ExpandDeep(in TreeRow row, int rowBudget) => tree.ExpandDeep(row, rowBudget);

    public void CollapseDeep(in TreeRow row) => tree.CollapseDeep(row);

    public bool Hides(in TreeRow row, long position) => tree.Hides(row, position);

    public long ScrollLength => tree.ScrollLength;

    public long ScrollPosition(in TreeRow row) => tree.ScrollPosition(row);

    public void SeekScrollPosition(ITreeRowCursor cursor, long position) => tree.SeekScrollPosition(cursor, position);

    public bool IsComplete => tree.IsComplete;
}
