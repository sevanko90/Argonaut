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

A recipe is a transform you can edit and save. There are three kinds:

- **List** joins the lines into one list, and can take a list apart again.
- **Reshape lines** rewrites each line from its parts.
- **Replace in lines** changes a piece of text wherever it appears, and leaves the rest of the line.

Five recipes come with Argonaut.

### Lists

| Recipe | Turns the lines `apple` and `pear` into |
| --- | --- |
| SQL IN list | `('apple', 'pear')` - one value a line, quoted and escaped for SQL |
| JSON string array | `["apple", "pear"]` - one string a line, escaped for JSON |
| Comma-separated list | `apple, pear` |

**Reverse a recipe** takes a list apart again - paste a SQL `IN` list and get the bare values
back.

### Reshape lines

The bundled **Strip values** recipe turns `'name' => 'Full name',` into `name`.

Describe a line as it looks, with a marker in braces wherever the text changes, then say what it
becomes:

| Each line looks like | Each line becomes | Turns | Into |
| --- | --- | --- | --- |
| `'{key}' => {value}` | `{key}` | `'name' => 'Full name',` | `name` |
| `{first},{last},{rest}` | `{first} {last},{rest}` | `Ann,Lee,UK` | `Ann Lee,UK` |
| `{field},...` | `{field};...` | `a,"b, c",d` | `a;"b, c";d` |
| `'{field}', ...` | `"{field}", ...` | `'a', 'b'` | `"a", "b"` |

**The names in braces are yours to make up.** They aren't keywords: `{key}` and `{banana}` work the
same way, each standing for whatever text is in that place. Use a marker again in **Each line
becomes** to keep its text, or leave it out to drop it. The one ready-made name is `{line}`, the
whole line.

- Everything outside the braces matches itself, including characters like `[`, `(` and `*`.
- A marker's text runs until whatever follows it in the pattern next appears. A value in quotes is kept whole,
  so a comma inside `"Lee, Ann"` doesn't split it.
- A space matches any spacing. `\t` matches exactly one tab.
- If the pattern ends in a comma or semicolon, a line without it still matches, since the last item in
  a list often has none.
- `...` at the end repeats a single marker for however many fields a line has.

Lines that don't match are left as they are, or removed if you tick **Drop lines that don't match**.
The editor dims each one in the source and puts a dot beside it. Only a list can be reversed, since the other
kinds can throw text away, but Undo always gives the document back.

### Replace in lines

The bundled **Redact password** recipe changes `password=abc123` to `password=redacted`. The markers
work the same way, but the pattern describes only the piece to change:

| Find | Replace with | Turns | Into |
| --- | --- | --- | --- |
| `password={secret}` | `password=redacted` | `id=7,password=abc,user=bob` | `id=7,password=redacted,user=bob` |
| `password is {secret}` | `password is redacted` | `the password is abc, ok` | `the password is redacted, ok` |
| `"token": {secret}` | `"token": "redacted"` | `{"token": "a b", "n": 1}` | `{"token": "redacted", "n": 1}` |
| `'{text}'` | `"{text}"` | `f('a', x)` | `f("a", x)` |
| `{key}:` | `"{key}":` | `url: http://a.b` | `"url": http://a.b` |

A marker with nothing before it starts at the start of the line, so `{key}:` changes only the first
colon there. When nothing follows the last marker, its text stops at the closing quote if it's quoted, or at the next space or
punctuation. To stop somewhere else, type what comes next: `password={secret};` reads up to the
semicolon.

**Ignore case** matches `Password` and `PASSWORD` too, for the letters A to Z.

If you're redacting something to share, check the result. A recipe only finds the wording you give
it, and an unquoted secret with a space or comma in it is only hidden up to there.

### Edit recipes

**Edit recipes…** opens the recipe editor, with the start of the current document
above what the recipe makes of it. Choose what
the recipe does at the top, and the settings for that kind appear below it. To make a new one, press
**+**, which starts from the settings on screen, then give it a name and a description.

If you'd rather not write the pattern yourself, open **Work it out from an example**, edit the line
shown into what you want and press **Work it out**. Argonaut fills in the pattern and shows the result.
If another line comes out wrong, click it in the source and correct it too: the pattern then has to
fit both. Remove an example, or press **Start again**, if they don't agree.

A list recipe also says what goes between items, before the first and after the last. Every kind can
escape values, trim spaces and skip blank lines. Change a bundled recipe and it's saved as your own; delete yours and the bundled one comes back.

## Line endings

**Line endings** converts the whole document to LF or CRLF. The change is written when you save.
