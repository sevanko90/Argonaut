using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Argonaut.Shell.Updates;

/// <summary>Where the notes of published releases are read from.</summary>
public interface IReleaseNotesSource
{
    /// <summary>The releases after <paramref name="installed"/>, up to and including
    /// <paramref name="offered"/>, newest first. Throws when they cannot be read.</summary>
    Task<IReadOnlyList<ReleaseNotes>> BetweenAsync(Version installed, Version offered, CancellationToken abandoned);
}
