using Argonaut.Engine.Indexing;

namespace Argonaut.Features.Json.Indexing;

/// <summary>What the JSON views say of a document that is not valid JSON.</summary>
internal static class JsonFailureText
{
    /// <summary>
    /// Only checking ends at the first error: the structure is indexed to the end of the document
    /// (see <see cref="JsonSparseIndex"/>) and search reads the bytes themselves, so the rest is
    /// there and is said to be. A failure with no line is not about the text - it could not be
    /// read - and says why instead. <paramref name="locate"/> false leaves the line out, for a view
    /// over part of a document, whose lines are not the document's.
    /// </summary>
    public static string Describe(IndexFailure? failure, bool locate = true) => failure switch
    {
        null => "indexing failed",
        { Line: not null } when !locate =>
            "not valid JSON — everything is still shown and searchable, but may be misread",
        { Line: { } line, Column: { } column } =>
            $"not valid JSON from line {line:N0}, column {column:N0} — everything is still shown and searchable, but may be misread after that point",
        _ => $"indexing failed: {failure.Message}",
    };
}
