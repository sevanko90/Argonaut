# Download

Argonaut is free and open source. Pick your platform:

<div class="grid cards" markdown>

-   :material-microsoft-windows:{ .lg .middle } __Windows__

    ---

    64-bit installer. Keeps itself up to date.

    [Download for Windows](https://github.com/sevanko90/Argonaut/releases/latest/download/Argonaut-win-Setup.exe){ .md-button .md-button--primary }

-   :material-apple:{ .lg .middle } __macOS__

    ---

    Apple silicon. Signed and notarised installer. Keeps itself up to date.

    [Download for macOS](https://github.com/sevanko90/Argonaut/releases/latest/download/Argonaut-osx-Setup.pkg){ .md-button .md-button--primary }

-   :material-linux:{ .lg .middle } __Linux__

    ---

    64-bit, as a zip. Unpack it and run `Argonaut`.

    [Download for Linux](https://github.com/sevanko90/Argonaut/releases/latest/download/argonaut-linux-x64.zip){ .md-button .md-button--primary }

</div>

Every version, with what changed in it, is on the
[releases page](https://github.com/sevanko90/Argonaut/releases).

## Updates

On Windows and macOS, Argonaut checks for a new version when it starts - at most once a day - and
offers to install it. Choose **Restart to update** and it comes back on the new version. You can
turn the check off in the About box.

The Linux build doesn't update itself yet: download the new zip from the releases page.

## Uninstalling

- **Windows:** Settings, **Apps**, **Installed apps**, then **Uninstall** beside Argonaut.
- **macOS:** move Argonaut from Applications to the Bin.
- **Linux:** delete the folder you unpacked.

Your settings stay behind: the [privacy page](privacy.md#what-argonaut-keeps-on-your-computer) says
where they are.

## Code signing policy

The macOS installer is signed and notarised. The Windows installer isn't signed yet, so Windows may
warn that the publisher is unknown. The [code signing policy](code-signing-policy.md) explains how
releases are built and how to check a download, and the [privacy page](privacy.md) what Argonaut
sends and keeps.

## Building it yourself

Argonaut is a .NET application. With the [.NET SDK](https://dotnet.microsoft.com/download)
installed, clone the [repository](https://github.com/sevanko90/Argonaut) and run

```
dotnet publish Argonaut
```
