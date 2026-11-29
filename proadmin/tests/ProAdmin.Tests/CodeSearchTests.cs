using Microsoft.AspNetCore.Html;
using ProAdmin.CodeSearch;
using ProAdmin.GitLab;

namespace ProAdmin.Tests;

/// <summary>Поиск по коду: разбор ответа GitLab (scope=blobs), ссылки на строки и безопасная подсветка.</summary>
public class CodeSearchTests
{
    [Fact]
    public void Hits_are_grouped_by_file_and_point_to_the_matching_line()
    {
        var files = CodeSearchService.ToFiles(new List<GitLabBlobHit>
        {
            new() { Path = "b/Rule.cs", Startline = 40, Data = "var a = 1;\r\nvar x = GetObjects();\r\n" },
            new() { Path = "a.json", Startline = 1, Data = "{\n  \"when\": \"getobjects\"\n}\n" },
            new() { Path = "b/Rule.cs", Startline = 10, Data = "GetObjects();\n" },
        }, "GetObjects");

        Assert.Equal(new[] { "a.json", "b/Rule.cs" }, files.Select(f => f.Path));
        Assert.Equal(2, files[0].Hits[0].MatchLine); // регистр не учитывается
        var rule = files[1];
        Assert.Equal(new[] { 10, 40 }, rule.Hits.Select(h => h.StartLine));
        Assert.Equal(41, rule.Hits[1].MatchLine);
        Assert.Equal(new[] { "var a = 1;", "var x = GetObjects();" }, rule.Hits[1].Lines);
    }

    [Fact]
    public void Snippet_encodes_code_highlights_query_and_links_lines()
    {
        var repo = new CodeSearchRepo
        {
            Project = new GitLabProject { Name = "Отчёт", WebUrl = "http://gitlab/reports/otchet" },
            Scope = new CodeSearchScope("reports", "Отчёты", "reports", null),
            Folder = "",
            Ref = "release/1.2",
            Files = new(),
        };
        var hit = new CodeSearchHit { StartLine = 7, MatchLine = 7, Lines = new() { "<b>Имя</b> имя" } };
        var model = new ProAdmin.Pages.CodeSearch.IndexModel(new CodeSearchService()) { Q = "ИМЯ" };

        var html = ((HtmlString)model.Snippet(repo, "Папка/Файл 1.cs", hit)).Value!;

        Assert.Contains("&lt;b&gt;<mark>Имя</mark>&lt;/b&gt; <mark>имя</mark>", html);
        Assert.DoesNotContain("<b>", html);
        Assert.Contains("href=\"http://gitlab/reports/otchet/-/blob/release/1.2/" + Uri.EscapeDataString("Папка") + "/" +
                        Uri.EscapeDataString("Файл 1.cs") + "#L7\"", html);
    }
}
