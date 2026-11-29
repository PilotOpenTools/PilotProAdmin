using System.Collections.Concurrent;
using System.Text.Json;
using ProAdmin.GitLab;

namespace ProAdmin.CodeSearch;

/// <summary>Где искать: группа GitLab раздела (со всеми подгруппами) или отдельный репозиторий (типы).</summary>
public sealed record CodeSearchScope(string Area, string Title, string? GroupPath, string? ProjectPath);

/// <summary>Кусок файла с совпадением: строки начиная с StartLine; MatchLine - первая строка, где встретился текст.</summary>
public sealed class CodeSearchHit
{
    public required int StartLine { get; init; }
    public required int MatchLine { get; init; }
    public required List<string> Lines { get; init; }
}

public sealed class CodeSearchFile
{
    public required string Path { get; init; }
    public List<CodeSearchHit> Hits { get; } = new();
}

public sealed class CodeSearchRepo
{
    public required GitLabProject Project { get; init; }
    public required CodeSearchScope Scope { get; init; }

    /// <summary>Подгруппа относительно корневой группы раздела ("" - сама группа).</summary>
    public required string Folder { get; init; }

    /// <summary>Ветка, в которой искали (ветка по умолчанию, если не выбрана).</summary>
    public required string Ref { get; init; }

    public required List<CodeSearchFile> Files { get; init; }
    public int HitCount => Files.Sum(f => f.Hits.Count);

    /// <summary>GitLab вернул полную страницу (100) - совпадений может быть больше.</summary>
    public bool More { get; init; }
}

public sealed class CodeSearchResult
{
    public required string Query { get; init; }
    public List<CodeSearchRepo> Repos { get; init; } = new();
    public int ProjectsScanned { get; init; }
    public List<string> Warnings { get; init; } = new();
    public DateTimeOffset LoadedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Поиск по коду в репозиториях разделов: базовый поиск GitLab по каждому проекту группы (поиск по группе сразу
/// в GitLab CE для кода недоступен - он требует Advanced Search). Результат кэшируется на 2 минуты.
/// </summary>
public sealed class CodeSearchService
{
    public const int MinQueryLength = 2;
    public const int MaxQueryLength = 200;
    private const int PageSize = 100;
    private const int Parallelism = 6;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, CodeSearchResult> _cache = new();

    public async Task<CodeSearchResult> SearchAsync(GitLabClient git, long userId, IReadOnlyList<CodeSearchScope> scopes, string query,
        string? reference, bool fresh, CancellationToken ct)
    {
        var key = $"{userId}|{string.Join(",", scopes.Select(s => s.GroupPath ?? s.ProjectPath))}|{reference}|{query}";
        if (!fresh && _cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.LoadedAt < CacheTtl)
            return cached;

        var result = await SearchCoreAsync(git, scopes, query, reference, ct);
        foreach (var old in _cache.Where(p => DateTimeOffset.UtcNow - p.Value.LoadedAt > CacheTtl).Select(p => p.Key).ToList())
            _cache.TryRemove(old, out _);
        if (result.Warnings.Count == 0)
            _cache[key] = result;
        return result;
    }

    private static async Task<CodeSearchResult> SearchCoreAsync(GitLabClient git, IReadOnlyList<CodeSearchScope> scopes, string query,
        string? reference, CancellationToken ct)
    {
        var warnings = new ConcurrentBag<string>();
        var targets = new List<(GitLabProject Project, CodeSearchScope Scope)>();
        var seen = new HashSet<long>();
        foreach (var scope in scopes)
        {
            try
            {
                if (scope.GroupPath is { } group)
                {
                    var projects = await git.ListGroupProjectsAsync(group, null, ct);
                    if (projects is null)
                        warnings.Add($"{scope.Title}: группа «{group}» не найдена в GitLab или нет доступа.");
                    else
                        targets.AddRange(projects.Where(p => seen.Add(p.Id)).Select(p => (p, scope)));
                }
                else if (scope.ProjectPath is { } path)
                {
                    var project = await git.FindProjectAsync(path, ct);
                    if (project is null)
                        warnings.Add($"{scope.Title}: репозиторий «{path}» не найден в GitLab или нет доступа.");
                    else if (seen.Add(project.Id))
                        targets.Add((project, scope));
                }
            }
            catch (Exception ex) when (Failure(ex, ct) is { } reason)
            {
                warnings.Add($"{scope.Title}: {reason}");
            }
        }

        var repos = new ConcurrentBag<CodeSearchRepo>();
        var rateLimited = false;
        var skipped = 0;
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (target, token) =>
        {
            // GitLab уже ответил 429: остальные запросы он тоже отклонит.
            if (Volatile.Read(ref rateLimited))
            {
                Interlocked.Increment(ref skipped);
                return;
            }

            var (project, scope) = target;
            try
            {
                var hits = await git.SearchBlobsAsync(project.PathWithNamespace, query, reference, token);
                if (hits is null || hits.Count == 0)
                    return;
                repos.Add(new CodeSearchRepo
                {
                    Project = project,
                    Scope = scope,
                    Folder = Folder(project, scope.GroupPath),
                    Ref = string.IsNullOrEmpty(reference) ? hits[0].Ref ?? project.DefaultBranch ?? "main" : reference,
                    Files = ToFiles(hits, query),
                    More = hits.Count >= PageSize,
                });
            }
            catch (GitLabApiException ex) when (ex.StatusCode is 400 or 404)
            {
                // Пустой репозиторий или нет выбранной ветки - искать негде.
            }
            catch (GitLabApiException ex) when (ex.StatusCode == 429)
            {
                Volatile.Write(ref rateLimited, true);
                Interlocked.Increment(ref skipped);
            }
            catch (Exception ex) when (Failure(ex, ct) is { } reason)
            {
                warnings.Add($"{project.PathWithNamespace}: {reason}");
            }
        });
        if (skipped > 0)
            warnings.Add($"GitLab ограничил частоту поиска: проверено репозиториев {targets.Count - skipped} из {targets.Count}. " +
                         "Повторите через минуту или ищите в одном разделе. Если репозиториев больше лимита GitLab, " +
                         "повтор не поможет: администратору GitLab нужно поднять search_rate_limit.");

        return new CodeSearchResult
        {
            Query = query,
            ProjectsScanned = targets.Count - skipped,
            Repos = repos
                .OrderBy(r => r.Scope.Title)
                .ThenBy(r => r.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Project.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Warnings = warnings.OrderBy(w => w).ToList(),
        };
    }

    /// <summary>
    /// Почему не получен ответ GitLab: ошибка API, таймаут HttpClient или не JSON. null - это не сбой GitLab
    /// (в том числе отмена самим пользователем): исключение идёт дальше.
    /// </summary>
    private static string? Failure(Exception ex, CancellationToken ct) => ex switch
    {
        GitLabApiException => ex.Message,
        OperationCanceledException when !ct.IsCancellationRequested => "GitLab не ответил вовремя.",
        JsonException => "ответ GitLab не удалось разобрать.",
        _ => null,
    };

    internal static List<CodeSearchFile> ToFiles(List<GitLabBlobHit> hits, string query)
    {
        var files = new List<CodeSearchFile>();
        foreach (var group in hits.GroupBy(h => string.IsNullOrEmpty(h.Path) ? h.Filename : h.Path))
        {
            var file = new CodeSearchFile { Path = group.Key };
            foreach (var hit in group.OrderBy(h => h.Startline))
            {
                var lines = (hit.Data ?? "").Replace("\r\n", "\n").Split('\n').ToList();
                if (lines.Count > 0 && lines[^1].Length == 0)
                    lines.RemoveAt(lines.Count - 1);
                var start = Math.Max(hit.Startline, 1);
                var index = lines.FindIndex(l => l.Contains(query, StringComparison.OrdinalIgnoreCase));
                file.Hits.Add(new CodeSearchHit { StartLine = start, MatchLine = start + Math.Max(index, 0), Lines = lines });
            }
            files.Add(file);
        }
        return files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Folder(GitLabProject project, string? groupPath)
    {
        if (groupPath is null)
            return "";
        var ns = project.Namespace?.FullPath ?? "";
        return ns.Length > groupPath.Length && ns.StartsWith(groupPath + "/", StringComparison.OrdinalIgnoreCase)
            ? ns[(groupPath.Length + 1)..]
            : "";
    }
}
