using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Tree;

/// <summary>What an attribute's own row carries for the painter (<see cref="TreeRow.Detail"/>).</summary>
/// <param name="Element">The element the attribute belongs to.</param>
/// <param name="Attribute">Where the attribute is in the document.</param>
/// <param name="IsLast">Whether the row ends the start tag, and so also shows what follows it: the
/// <c>&gt;</c>, and a text-only element's text and close tag.</param>
public sealed record XmlAttributeRow(TreeNode Element, XmlAttribute Attribute, bool IsLast);

/// <summary>What an element's row carries when its attributes have rows of their own below it: the
/// row shows its name, and its default namespace if it declares one.</summary>
/// <param name="DefaultNamespace">The element's <c>xmlns="..."</c>, wherever in the tag it is.</param>
public sealed record XmlSplitStartTag(XmlAttribute? DefaultNamespace);
