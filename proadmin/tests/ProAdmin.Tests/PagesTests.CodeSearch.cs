using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ProAdmin.Infrastructure;

namespace ProAdmin.Tests;

public sealed partial class PagesTests
{
    [Fact]
    public async Task CodeSearchLinksAllMatchesToTheProjectSearchOfGitLab()
    {
        // Полная страница совпадений (100) - в репозитории может быть ещё, и нужна ссылка на остальные.
        var hits = JsonSerializer.Serialize(Enumerable.Range(1, 100).Select(i => new { path = "a.cs", data = "needle", startline = i, @ref = "release/1.2" }));
        var project = "[{\"id\":42,\"name\":\"otchet\",\"path_with_namespace\":\"reports/otchet\",\"web_url\":\"http://host/gitlab/reports/otchet\"}]";
        var dataSubdirectory = $"code-search-{Guid.NewGuid():N}";
        using var app = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AppOptions>(options =>
                options.DataDirectory = Path.Combine(options.DataDirectory, dataSubdirectory));
            services.AddHttpClient("gitlab").ConfigurePrimaryHttpMessageHandler(() => new EditorGitLabHandler(request =>
            {
                var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
                return Task.FromResult(path.EndsWith("/groups/reports/projects") ? GitLabAnswer(project)
                    : path.EndsWith("/projects/reports/otchet/search") ? GitLabAnswer(hits)
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }));
        }));
        using var client = ClientFor(app, _factory.NewSession(withGitLab: true, services: app.Services));

        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/CodeSearch?area=reports&q=needle&ref=release%2F1.2"));

        // GitLab может стоять не в корне сайта: адрес берётся из web_url проекта без его пути.
        Assert.Contains("href=\"http://host/gitlab/search?project_id=42&scope=blobs&search=needle&repository_ref=release%2F1.2\"", html);
    }
}
