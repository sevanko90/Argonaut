using System;
using System.IO;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Checking;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Checking;

/// <summary>Checks XML as the tree does: that tags match and everything opened is closed, not
/// names, attributes or entities.</summary>
public sealed class XmlSyntaxChecker : ISyntaxChecker
{
    public string DisplayName => "XML";

    public bool Recognises(string? fileName, ReadOnlySpan<byte> start) => Path.GetExtension(fileName)?.ToLowerInvariant() switch
    {
        ".xml" => true,
        ".html" or ".htm" => false,
        _ => start.Length > 1 && start[0] == '<' && (start[1] is (byte)'?' or (byte)'!' or (byte)'_' || char.IsAsciiLetter((char)start[1])),
    };

    public SyntaxProblem? FindProblem(IByteSource document, CancellationToken stopping)
    {
        // The scan is the tree's, which finds problems on the way to an index not wanted here.
        var structure = new SparseContainerIndex(XmlSparseIndex.DefaultPromotionBytes, XmlSparseIndex.DefaultCheckpointBytes);
        var scan = new XmlIndexScan(document, structure, new XmlSiblingCounts(), progressReporter: null, stopping);
        scan.Run();
        return scan.Failure is { } failure
            ? SyntaxProblem.At(document, failure.ByteOffset ?? 0, failure.Message, stopping)
            : null;
    }
}
