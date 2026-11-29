using System.Text;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using ProAdmin.CodeSearch;

namespace ProAdmin.Pages.CodeSearch;

/// <summary>
/// Поиск по коду: в каких репозиториях раздела (или всех разделов) и в каких строках встречается текст.
/// Вкладки подгружают результат фрагментом (fragment=true); без него - отдельная страница с формой.
/// </summary>
public class IndexModel : AppPageModel
{
    private readonly CodeSearchService _service;

    public IndexModel(CodeSearchService service) => _service = service;

    /// <summary>automations | reports | modules | servermodules | types | all.</summary>
    [BindProperty(SupportsGet = true)] public string? Area { get; set; }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    /// <summary>Ветка: пусто - по умолчанию у каждого репозитория, иначе dev / main / любая указанная.</summary>
    [BindProperty(SupportsGet = true)] public string? Ref { get; set; }

    [BindProperty(SupportsGet = true)] public bool Fragment { get; set; }
    [BindProperty(SupportsGet = true)] public bool Fresh { get; set; }

    public static readonly (string Key, string Title)[] Areas =
    {
        ("all", "Все разделы"),
        ("automations", "Автоматизации"),
        ("reports", "Отчёты"),
        ("modules", "Модули"),
        ("servermodules", "Серверные модули"),
        ("types", "Типы"),
    };

    public string AreaTitle { get; private set; } = "";
    public List<CodeSearchScope> Scopes { get; private set; } = new();
    public string? Problem { get; private set; }
    public CodeSearchResult? Result { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        Area = string.IsNullOrWhiteSpace(Area) ? "all" : Area.Trim().ToLowerInvariant();
        var title = Areas.FirstOrDefault(a => a.Key == Area).Title;
        if (title is null)
            return NotFound();
        AreaTitle = title;
        ViewData["Section"] = Area == "all" ? null : Area;

        var all = new List<CodeSearchScope>
        {
            new("automations", "Автоматизации", AppSettings.GitLabGroupPath, null),
            new("reports", "Отчёты", AppSettings.ReportsGroupPath, null),
            new("modules", "Модули", AppSettings.ModulesGroupPath, null),
            new("servermodules", "Серверные модули", AppSettings.ServerModulesGroupPath, null),
            new("types", "Типы", null, AppSettings.TypesProjectPath),
        };
        Scopes = all.Where(s => (Area == "all" || s.Area == Area) && (s.GroupPath ?? s.ProjectPath) is not null).ToList();

        Q = Q?.Trim();
        Ref = string.IsNullOrWhiteSpace(Ref) ? null : Ref.Trim();
        if (Scopes.Count == 0)
            Problem = Area == "all"
                ? "Ни одна группа GitLab не задана в настройках."
                : "Группа (репозиторий) GitLab этого раздела не задана в настройках.";
        else if (!GitLabConnected)
            Problem = GitHubTypesMode ? "Поиск по коду работает только с GitLab." : "GitLab не подключён.";
        else if (string.IsNullOrEmpty(Q))
            Problem = Fragment ? "Введите текст для поиска." : null;
        else if (Q.Length < CodeSearchService.MinQueryLength)
            Problem = $"Слишком короткий запрос: нужно хотя бы {CodeSearchService.MinQueryLength} символа.";
        else if (Q.Length > CodeSearchService.MaxQueryLength)
            Problem = $"Слишком длинный запрос: не больше {CodeSearchService.MaxQueryLength} символов.";
        else
            Result = await _service.SearchAsync(CreateGitLabClient(), CurrentSession.GitLabUser?.Id ?? 0, Scopes, Q, Ref, Fresh, ct);

        return Page();
    }

    /// <summary>Ссылка на строку файла в GitLab.</summary>
    public static string LineUrl(CodeSearchRepo repo, string path, int line) =>
        $"{repo.Project.WebUrl}/-/blob/{Segments(repo.Ref)}/{Segments(path)}#L{line}";

    /// <summary>Все совпадения репозитория в вебе GitLab: поиск по проекту - это /search с project_id.</summary>
    public static string SearchUrl(CodeSearchRepo repo, string query)
    {
        // web_url - адрес GitLab (не обязательно корень сайта) и путь проекта.
        var web = repo.Project.WebUrl;
        var suffix = "/" + repo.Project.PathWithNamespace;
        var gitlab = web.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? web[..^suffix.Length] : web;
        return $"{gitlab}/search?project_id={repo.Project.Id}&scope=blobs&search={Uri.EscapeDataString(query)}&repository_ref={Uri.EscapeDataString(repo.Ref)}";
    }

    private static string Segments(string value) =>
        string.Join("/", value.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Кусок файла: номер строки - ссылка в GitLab, вхождения запроса подсвечены.</summary>
    public IHtmlContent Snippet(CodeSearchRepo repo, string path, CodeSearchHit hit)
    {
        var html = new StringBuilder();
        for (var i = 0; i < hit.Lines.Count; i++)
        {
            var n = hit.StartLine + i;
            html.Append("<a class=\"cs-ln\" target=\"_blank\" rel=\"noopener\" href=\"")
                .Append(System.Net.WebUtility.HtmlEncode(LineUrl(repo, path, n))).Append("\">").Append(n).Append("</a>");
            Highlight(html, hit.Lines[i]);
            html.Append('\n');
        }
        return new HtmlString(html.ToString());
    }

    /// <summary>Строка кода с подсвеченными вхождениями запроса (без учёта регистра).</summary>
    private void Highlight(StringBuilder html, string line)
    {
        var query = Q ?? "";
        var pos = 0;
        while (query.Length > 0 && pos < line.Length)
        {
            var at = line.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                break;
            html.Append(System.Net.WebUtility.HtmlEncode(line[pos..at]));
            html.Append("<mark>").Append(System.Net.WebUtility.HtmlEncode(line.Substring(at, query.Length))).Append("</mark>");
            pos = at + query.Length;
        }
        html.Append(System.Net.WebUtility.HtmlEncode(line[pos..]));
    }
}
