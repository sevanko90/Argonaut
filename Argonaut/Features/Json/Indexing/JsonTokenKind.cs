namespace Argonaut.Features.Json.Indexing;

/// <summary>
/// What a JSON value is - the format kind the JSON tree's nodes carry
/// (<c>TreeNode.FormatKind</c>). A container is <see cref="StartObject"/> or
/// <see cref="StartArray"/>; the end kinds name a closing bracket.
/// </summary>
public enum JsonTokenKind
{
    StartObject,
    EndObject,
    StartArray,
    EndArray,
    String,
    Number,
    True,
    False,
    Null,

    /// <summary>Text standing where a value should that is not JSON: a run of unquoted text that
    /// is no number or keyword, or nothing at all after a member's name.</summary>
    Invalid,
}
