using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Argonaut.Shell.Updates;

/// <summary>Release notes from the repository's GitHub Releases, which is also where the updates
/// themselves come from.</summary>
public sealed class GitHubReleaseNotes(HttpClient http) : IReleaseNotesSource
{
    /// <summary>One page is the most GitHub gives at once. Someone further behind than this sees
    /// the newest of what they missed.</summary>
    private static readonly Uri Releases =
        new(AppInfo.RepoUrl.Replace("https://github.com/", "https://api.github.com/repos/", StringComparison.Ordinal) + "/releases?per_page=100");

    public async Task<IReadOnlyList<ReleaseNotes>> BetweenAsync(Version installed, Version offered, CancellationToken abandoned)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Releases);
        // GitHub refuses a request that names no client.
        request.Headers.UserAgent.ParseAdd("Argonaut");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await http.SendAsync(request, abandoned);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(abandoned);
        var releases = await JsonSerializer.DeserializeAsync(body, GitHubReleaseJson.Default.ListGitHubRelease, abandoned);
        return Between(releases ?? [], installed, offered);
    }

    internal static IReadOnlyList<ReleaseNotes> Between(IEnumerable<GitHubRelease> releases, Version installed, Version offered) =>
        releases
            .Where(static release => !release.Draft && !release.Prerelease)
            .Select(static release => Version.TryParse(release.TagName.TrimStart('v'), out var version)
                ? new ReleaseNotes(version, release.PublishedAt ?? default, release.Body ?? "")
                : null)
            .OfType<ReleaseNotes>()
            .Where(notes => notes.Version > installed && notes.Version <= offered)
            .OrderByDescending(static notes => notes.Version)
            .ToList();
}

/// <summary>The parts of GitHub's description of a release that are shown.</summary>
internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = "";

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }
}

[JsonSerializable(typeof(List<GitHubRelease>))]
internal sealed partial class GitHubReleaseJson : JsonSerializerContext;
