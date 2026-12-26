# Text transforms

The **Transform** menu in the [text view](../views/text.md) toolbar rewrites the whole document in
one step. Undo gives it back.

## Format JSON and XML

**Format** lays the document out again with one member, element or tag to a line, indented by two
spaces. It only runs when you choose it, and it only changes spacing: values, comments, duplicate
keys and mistakes are all kept exactly as they were.

That makes it safe on a broken file, which is often when you need it: once the structure is laid
out, the mistake usually stands out.

- **Broken JSON** is formatted to the end, whatever is wrong with it. In JSON copied from a PDF, page
  headers end up on lines of their own, and strings wrapped over several lines are kept whole.
- **Broken XML** is formatted up to a tag, quote or comment that is never closed. The rest is left as
  it was, and a message takes you to the line to fix.
- **JSON** comments stay beside what they were written beside. NDJSON files aren't offered JSON
  formatting, since each line there is a record.
- **XML** elements that contain text are kept exactly as written, because spaces beside text are part
  of the document. So are elements marked `xml:space="preserve"`.

If the document's lines end in lone carriage returns, as text copied from a PDF can, formatting
replaces them with normal line breaks.

The result is built in memory, so this suits config files and API responses more than multi-gigabyte
ones.

## Encode and decode

Encode or decode the document as an **Escaped string**, **URL** encoding, **Base64** or **Base64 URL**.
An escaped string uses the backslash escapes of a JSON string (RFC 8259) - `\"`, `\\`, `\n`,
`\uXXXX` - and works on any text: decode XML or JSON copied out of a log where every quote reads
`\"`. Escaped text that is a whole file or paste is already unescaped when it opens - see
[Escaped text](../guide/opening.md#escaped-text).
Choose **Each line separately** to treat every line as its own value - a list of encoded IDs, say.

## Recipes

A recipe turns a list of lines into something else, and back again. Three come with Argonaut:

| Recipe | Turns the lines `apple` and `pear` into |
| --- | --- |
| SQL IN list | `('apple', 'pear')` - one value a line, quoted and escaped for SQL |
| JSON string array | `["apple", "pear"]` - one string a line, escaped for JSON |
| Comma-separated list | `apple, pear` |

**Reverse a recipe** takes the result apart again - paste a SQL `IN` list and get the bare values
back.

**Edit recipes…** opens the recipe editor, with a live preview of the current document. A recipe
says what each line becomes, what goes between items and before the first and after the last, how
values are escaped, and whether to trim spaces and skip blank lines. Change a bundled recipe and
it's saved as your own; delete yours and the bundled one comes back.

## Line endings

**Line endings** converts the whole document to LF or CRLF. The change is written when you save.
