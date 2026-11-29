using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using ProAdmin.CodeSearch;
using ProAdmin.GitLab;
using ProAdmin.Infrastructure;

namespace ProAdmin.Tests;

/// <summary>Поиск по коду, когда GitLab отвечает не так, как обычно: один репозиторий не должен ронять весь поиск.</summary>
public class CodeSearchFailureTests
{
    private static readonly CodeSearchScope Modules = new("modules", "Модули", "g", null);

    [Theory]
    [InlineData("timeout", "не ответил вовремя")]
    [InlineData("not-json", "не удалось разобрать")]
    public async Task One_broken_repository_does_not_break_the_search(string failure, string reason)
    {
        var gitlab = new FakeSearchGitLab(3, async (project, ct) =>
        {
            if (project != 2)
                return Hit();
            if (failure == "not-json")
                return Answer("<html>login</html>");
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Hit();
        });

        var result = await new CodeSearchService().SearchAsync(Client(gitlab, TimeSpan.FromSeconds(2)), 1, new[] { Modules }, "needle", null, false, default);

        Assert.Equal(new[] { "p1", "p3" }, result.Repos.Select(r => r.Project.Name));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("g/p2: ", warning);
        Assert.Contains(reason, warning);
    }

    [Fact]
    public async Task One_broken_section_does_not_break_the_others()
    {
        var gitlab = new FakeSearchGitLab(1, (_, _) => Task.FromResult(Hit())) { BrokenGroup = "broken" };
        var scopes = new[] { new CodeSearchScope("reports", "Отчёты", "broken", null), Modules };

        var result = await new CodeSearchService().SearchAsync(Client(gitlab), 1, scopes, "needle", null, false, default);

        Assert.Single(result.Repos);
        Assert.StartsWith("Отчёты: ", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task Rate_limit_stops_the_search_with_one_warning()
    {
        var served = 0;
        var gitlab = new FakeSearchGitLab(50, (_, _) => Task.FromResult(Interlocked.Increment(ref served) <= 30
            ? Hit()
            : Answer("""{"message":{"error":"This endpoint has been requested too many times."}}""", HttpStatusCode.TooManyRequests)));

        var result = await new CodeSearchService().SearchAsync(Client(gitlab), 1, new[] { Modules }, "needle", null, false, default);

        Assert.Equal(30, result.Repos.Count);
        Assert.Equal(30, result.ProjectsScanned);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("проверено репозиториев 30 из 50", warning);
        // После первого отказа новые запросы не уходят - только те, что уже выполнялись параллельно.
        Assert.InRange(gitlab.SearchRequests, 31, 36);
    }

    [Fact]
    public async Task Cancelled_search_is_not_reported_as_a_broken_repository()
    {
        using var cancel = new CancellationTokenSource();
        var gitlab = new FakeSearchGitLab(3, async (_, ct) =>
        {
            cancel.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Hit();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CodeSearchService().SearchAsync(Client(gitlab), 1, new[] { Modules }, "needle", null, false, cancel.Token));
    }

    private static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Hit() => Answer("""[{"path":"a.cs","data":"needle","startline":1,"ref":"main"}]""");

    private static GitLabClient Client(HttpMessageHandler gitlab, TimeSpan? timeout = null)
    {
        var network = new NetworkAddressMapper(null);
        var auth = new GitLabAuthService(new NoFactory(), network, Options.Create(new AppOptions()));
        return new GitLabClient(new HttpClient(gitlab) { Timeout = timeout ?? TimeSpan.FromSeconds(60) }, auth, network,
            new GitLabToken { AccessToken = "pat", BaseUrl = "http://gitlab.test" });
    }

    private sealed class NoFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("не нужен для PAT");
    }

    /// <summary>Группа «g» с репозиториями p1..pN; ответ поиска по репозиторию задаёт тест.</summary>
    private sealed class FakeSearchGitLab(int projects, Func<int, CancellationToken, Task<HttpResponseMessage>> search) : HttpMessageHandler
    {
        private int _searchRequests;

        public int SearchRequests => _searchRequests;
        public string? BrokenGroup { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (BrokenGroup is not null && path.EndsWith($"/groups/{BrokenGroup}/projects"))
                return Answer("<html>login</html>");
            if (path.EndsWith("/projects"))
                return Answer("[" + string.Join(",", Enumerable.Range(1, projects)
                    .Select(i => $$"""{"id":{{i}},"name":"p{{i}}","path_with_namespace":"g/p{{i}}"}""")) + "]");
            Interlocked.Increment(ref _searchRequests);
            return await search(int.Parse(path.Split("/projects/g/p")[1].Split('/')[0]), ct);
        }
    }
}
