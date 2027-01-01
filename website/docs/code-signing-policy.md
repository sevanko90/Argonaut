# Code signing policy

A signature lets your computer check who published a program and that nobody has changed it since.

## What is signed

| Download | Signed |
| --- | --- |
| macOS | Yes, with an Apple Developer ID, and notarised by Apple |
| Windows | Not yet |
| Linux | No |

For Windows, the plan is free code signing provided by [SignPath.io](https://about.signpath.io/),
certificate by [SignPath Foundation](https://signpath.org/). This isn't in place yet. Until it is,
Windows may warn that the publisher is unknown.

## How releases are made

- Argonaut's [source code](https://github.com/sevanko90/Argonaut) is public, under the MIT License.
- Every download is built from a tagged commit by
  [GitHub Actions](https://github.com/sevanko90/Argonaut/actions/workflows/publish.yml), using the
  build scripts in the repository, and attached to the release by the same run. Nothing is built or
  signed on a personal computer.
- Only Argonaut's own releases are signed. Open source components that ship with it are listed in
  its [third-party notices](https://github.com/sevanko90/Argonaut/blob/main/THIRD-PARTY-NOTICES.txt).

## Who is responsible

- **Committers and reviewers:** the people with write access to the
  [repository](https://github.com/sevanko90/Argonaut). Changes proposed by anyone else are reviewed
  by one of them before they are merged.
- **Approver of releases:** [sevanko90](https://github.com/sevanko90), the owner.

## Checking a download

The [releases page](https://github.com/sevanko90/Argonaut/releases) lists a SHA-256 checksum beside
each file. To compare it with your copy on Windows, run this in PowerShell:

```
Get-FileHash FILE
```

On macOS and Linux, use `shasum -a 256 FILE`. FILE is the name of the file you downloaded.

If they differ, or something signed as Argonaut looks wrong, don't run it. Please report it in an
[issue](https://github.com/sevanko90/Argonaut/issues).

## Privacy

See the [privacy policy](privacy.md) for what Argonaut sends and keeps.
