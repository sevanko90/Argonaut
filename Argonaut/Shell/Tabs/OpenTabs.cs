using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Argonaut.Engine.Http;
using Argonaut.Shell.Sources;

namespace Argonaut.Shell.Tabs;

/// <summary>
/// The window's tabs, for what one of them must know about the rest: whether a file it is about to
/// replace is being read elsewhere, or one it is about to read is being replaced. A tab adds itself
/// when built and leaves when disposed. UI thread only.
/// </summary>
public sealed class OpenTabs : IOpenResponses
{
    private readonly ObservableCollection<DocumentTabViewModel> tabs = [];

    public OpenTabs() => All = new ReadOnlyObservableCollection<DocumentTabViewModel>(tabs);

    /// <summary>The tabs in the order they were opened, which is the order the strip shows.</summary>
    public ReadOnlyObservableCollection<DocumentTabViewModel> All { get; }

    public IEnumerable<HttpResponseOrigin> OpenResponses
        => tabs.Select(static tab => tab.OpenResponse).OfType<HttpResponseOrigin>();

    internal void Add(DocumentTabViewModel tab) => tabs.Add(tab);

    internal void Remove(DocumentTabViewModel tab) => tabs.Remove(tab);

    /// <summary>Another tab reading the file at <paramref name="path"/> - whole, as an excerpt or as
    /// one side of a comparison, open or still opening - or null.</summary>
    internal DocumentTabViewModel? OtherReading(string path, DocumentTabViewModel asking)
        => tabs.FirstOrDefault(tab => tab != asking && tab.IsReading(path));

    /// <summary>Whether another tab is replacing the file at <paramref name="path"/> now.</summary>
    internal bool IsSavedElsewhere(string path, DocumentTabViewModel asking)
        => tabs.Any(tab => tab != asking && tab.IsSavingTo(path));

    /// <summary>Whether two full paths name the same file, by the platform's usual case rule -
    /// Windows and macOS file systems are case-insensitive by default, Linux's are not.</summary>
    internal static bool IsSamePath(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
