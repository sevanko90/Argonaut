using System;
using System.IO;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Checking;
using Argonaut.Features.Json.Indexing;

namespace Argonaut.Features.Json.Checking;

/// <summary>Checks JSON as the tree reads it: comments and trailing commas pass.</summary>
public sealed class JsonSyntaxChecker : ISyntaxChecker
{
    public string DisplayName => "JSON";

    public bool Recognises(string? fileName, ReadOnlySpan<byte> start) => Path.GetExtension(fileName)?.ToLowerInvariant() switch
    {
        ".json" or ".jsonc" or ".geojson" => true,

        // A line of these is a document of its own, or the language allows more than JSON does.
        ".ndjson" or ".jsonl" or ".log" or ".json5" => false,
        _ => OpensJson(start),
    };

    public SyntaxProblem? FindProblem(IByteSource document, CancellationToken stopping)
    {
        if (JsonDocumentValidator.FindFailure(document, stopping) is not { } failure)
            return null;

        // The reader ends its message with a line and column of its own.
        int position = failure.Message.IndexOf(" LineNumber:", StringComparison.Ordinal);
        string message = position < 0 ? failure.Message : failure.Message[..position];
        return SyntaxProblem.At(document, failure.ByteOffset ?? 0, message, stopping);
    }

    /// <summary>An object, or an array rather than an INI section's header.</summary>
    private static bool OpensJson(ReadOnlySpan<byte> start)
    {
        if (start.IsEmpty)
            return false;

        if (start[0] == '{')
            return true;

        var inside = start[1..].TrimStart(" \t\r\n"u8);
        return start[0] == '[' && (inside.IsEmpty || inside[0] is (byte)'{' or (byte)'[' or (byte)'"' or (byte)']' or (byte)'-' or (>= (byte)'0' and <= (byte)'9'));
    }
}
