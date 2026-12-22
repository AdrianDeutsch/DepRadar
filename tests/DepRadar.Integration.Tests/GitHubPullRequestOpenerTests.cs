using System.Net;
using System.Text;
using DepRadar.Application.Abstractions;
using DepRadar.Infrastructure.External.GitHub;
using Shouldly;
using Xunit;

namespace DepRadar.Integration.Tests;

/// <summary>Opening a pull request takes four API calls; a refused last one must not leave a branch behind.</summary>
public sealed class GitHubPullRequestOpenerTests
{
    [Fact]
    public async Task Removes_the_branch_and_says_why_when_GitHub_refuses_the_pull_request()
    {
        var calls = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return request.RequestUri.AbsolutePath.EndsWith("/pulls", StringComparison.Ordinal)
                ? (HttpStatusCode.Forbidden, """{"message":"GitHub Actions is not permitted to create pull requests"}""")
                : (HttpStatusCode.OK, """{"object":{"sha":"abc"},"sha":"def"}""");
        }))
        {
            BaseAddress = new Uri("https://api.github.com/"),
        };

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => new GitHubPullRequestOpener(client).OpenAsync(
            new PullRequestRequest("owner/repo", "main", "depradar/fix-1", "App.csproj", "<Project />", "Title", "Body"),
            TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("not permitted to create pull requests");
        calls[^1].ShouldBe("DELETE /repos/owner/repo/git/refs/heads/depradar/fix-1");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Json)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, json) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
