using System.Text;

namespace Argonaut.Tests.Support;

/// <summary>Text made of JSON's pieces in no valid order, for holding what reads it to its rules
/// where the grammar gives no help.</summary>
internal static class BrokenJson
{
    private static readonly string[] Pieces =
    [
        "{", "{", "[", "[", "}", "}", "]", "]", ",", ",", ",", ":", ":", " ", " ", "\n", "\t", "\u0001",
        "\"a\"", "\"b c\"", "\"\"", "\"x\\\"y\"", "\"[,:{\"", "\"name\": ", "\"key\":", "1", "-2.5e3", "01", "true", "null", "truex",
        "Report, 25 Dec 2026 at 11:33 UTC Page 11 of 21\n", "word", "é", "\\", "\\\"", "                                        ",
    ];

    private static readonly string[] Slashes = ["/", "/", "// note ] \" ,\n", "/* , [ \" */", "/**/", "a/b", "https://x.y"];

    public static byte[] Soup(Random random, int pieces, bool slashes)
    {
        var text = new StringBuilder();
        for (int i = 0; i < pieces; i++)
        {
            var from = slashes && random.Next(8) == 0 ? Slashes : Pieces;
            text.Append(from[random.Next(from.Length)]);
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
