using System.Net;
using Argonaut.Shell.Updates;

namespace Argonaut.Tests.Shell.Updates;

public sealed class ReleaseNotesTests
{
    private sealed class Answering(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static Task<IReadOnlyList<ReleaseNotes>> Between(HttpMessageHandler server, string installed, string offered) =>
        new GitHubReleaseNotes(new HttpClient(server)).BetweenAsync(new Version(installed), new Version(offered), default);

    [Fact]
    public async Task OnlyTheReleasesAfterTheInstalledOne_UpToTheOfferedOne_NewestFirst()
    {
        // 1.10.0 sorts before 1.9.0 as text, and the page is not in version order.
        var server = new Answering(HttpStatusCode.OK, """
            [
              { "tag_name": "v1.11.0", "body": "not offered yet" },
              { "tag_name": "v1.9.0", "body": "nine", "published_at": "2026-05-01T10:00:00Z" },
              { "tag_name": "v1.10.0", "body": "ten" },
              { "tag_name": "v1.9.1", "body": "draft", "draft": true },
              { "tag_name": "v1.9.2", "body": "beta", "prerelease": true },
              { "tag_name": "nightly", "body": "no version" },
              { "tag_name": "v1.8.0", "body": "installed" },
              { "tag_name": "v1.7.0", "body": "older" }
            ]
            """);

        var notes = await Between(server, "1.8.0", "1.10.0");

        Assert.Equal(["ten", "nine"], notes.Select(static release => release.Markdown));
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero), notes[1].PublishedAt);
        Assert.Equal("https://api.github.com/repos/sevanko90/Argonaut/releases?per_page=100", server.Asked!.RequestUri!.ToString());
        Assert.NotEmpty(server.Asked.Headers.UserAgent);
    }

    [Fact]
    public async Task ARefusedRequest_Throws() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Between(new Answering(HttpStatusCode.Forbidden, "{}"), "1.0.0", "2.0.0"));

    private static string Drawn(string markdown) => string.Join("\n", ReleaseNotesText.Lines(markdown).Select(static line =>
        $"{line.Kind}: {string.Concat(line.Texts.Select(static part => part.Style switch
        {
            NoteTextStyle.Bold => $"<b>{part.Text}</b>",
            NoteTextStyle.Code => $"<c>{part.Text}</c>",
            _ => part.Text,
        }))}"));

    [Fact]
    public void AChange_KeepsItsText_AndLosesItsAuthorAndLinks()
    {
        Assert.Equal("""
            Bullet: <b>Tables</b>: write <c>a | b</c>, see the guide.
            Bullet: Faster
            Heading: Known problems
            Paragraph: None.
            """.ReplaceLineEndings("\n"), Drawn("""
            ## What's Changed
            * **Tables**: write `a | b`, see [the guide](https://example.com/guide). By @someone in [#12](https://example.com/12)
            - Faster, by @some-one in https://example.com/pull/13

            ### Known problems
            None.

            **Full Changelog**: https://example.com/compare/v1...v2
            """));
    }

    [Theory]
    [InlineData("* Sorted by @ sign in the address", "Bullet: Sorted by @ sign in the address")]
    [InlineData("* 2 * 3 ** 4 and a lone ` mark", "Bullet: 2 * 3 ** 4 and a lone ` mark")]
    [InlineData("", "")]
    public void AnythingElse_ShowsAsWritten(string markdown, string drawn) => Assert.Equal(drawn, Drawn(markdown));
}
