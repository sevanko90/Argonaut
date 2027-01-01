# Privacy

Argonaut works on your own computer. It has no account, no analytics, no advertising and no crash
reporting, and the files you open are never uploaded anywhere.

This program will not transfer any information to other networked systems unless specifically
requested by the user or the person installing or operating it, except for the update check
described below, which you can turn off.

## When Argonaut uses the network

**Checking for updates**
:   The installed Windows and macOS versions ask GitHub whether there is a newer release when they
    start, at most once a day, and if there is, for its release notes. Like any web request, this shows GitHub your IP address. Nothing
    about you or your files is added to it. An update is downloaded only after you agree to it.
    To turn the check off, open the About box and clear **Automatically check for updates**. The
    Linux version and the portable zips don't check.

**HTTP requests you send**
:   When you press **Send** in the [request pane](guide/opening.md#http-requests), Argonaut sends
    the request to the address you entered. Opening a saved request doesn't send it.

**Links you open**
:   A link you choose to open goes to your web browser or mail program.

GitHub handles what it receives under the
[GitHub Privacy Statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).
A server you send a request to has its own policy.

## What Argonaut keeps on your computer

Everything is in one folder, in your own user profile:

| System | Folder |
| --- | --- |
| Windows | `%APPDATA%\Argonaut` |
| macOS | `~/Library/Application Support/Argonaut` |
| Linux | `~/.config/Argonaut` |

- **Settings**, such as the theme and font.
- **Recent and pinned files and requests.** This list is encrypted, because addresses can hold API
  keys. It protects a copied or backed-up settings file, not against other programs running under
  your user account.
- **The last response to each saved request**, up to 1 GB in total. Responses are *not* encrypted.
  **Clear kept responses** on the start screen deletes them.
- **Your own recipes, schemas and struct definitions.**
- **Working copies** of a paste, a response or unescaped text, when one is needed to show it or to
  open it in another app. They are deleted the next time Argonaut starts.

Uninstalling Argonaut may leave this folder behind. Delete it to remove everything.

## This website

The site sets no analytics or advertising cookies. It is hosted on GitHub Pages, and your browser
also loads fonts from Google Fonts, the download count from shields.io and the repository's details
from GitHub. Each of them sees your IP address, as any website does.

## Questions

Ask in an [issue on GitHub](https://github.com/sevanko90/Argonaut/issues). Issues are public, so
leave out anything private.
