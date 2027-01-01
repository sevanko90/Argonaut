using System;
using System.Collections.Generic;

namespace Argonaut.Shell.Updates;

/// <summary>What one release changed, in the Markdown its page was written in.</summary>
public sealed record ReleaseNotes(Version Version, DateTimeOffset PublishedAt, string Markdown);
