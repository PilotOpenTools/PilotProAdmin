using ProAdmin.Rag;
using Microsoft.AspNetCore.Mvc;

namespace ProAdmin.Pages.Rag;

/// <summary>
/// База знаний: файлы, индексация и проверка поиска в EzRag. Сами файлы и индекс хранит EzRag, админка передаёт ему
/// команды и показывает состояние. Просмотр доступен всем вошедшим; загрузка, удаление и индексация - администратору админки
/// (<see cref="ProdAdminOnlyFilter"/> на папке /Rag), поиск ничего не меняет.
/// </summary>
// Размер файла ограничивает сам EzRag (max_upload_mb): админка пересылает тело запроса потоком, не складывая его у себя.
[DisableRequestSizeLimit]
// На странице ключ доступа (администратору): в кэше браузера ему делать нечего.
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class IndexModel(RagClient rag) : AppPageModel
{
    public const int SearchLimit = 8;
    private const int MaxNameLength = 1000;

    public RagConnection? Connection => rag.Connection;
    public bool Configured => Connection is not null;

    /// <summary>EzRag не ответил или отклонил ключ: страница показывает причину вместо данных.</summary>
    public string? ServiceError { get; private set; }

    public RagStatus? Status { get; private set; }
    public List<RagFile> Files { get; private set; } = [];

    /// <summary>Правила, которые EzRag отдаёт моделям; null - сервис старой версии режимов документов не знает.</summary>
    public RagRulesView? Rules { get; private set; }

    public bool ModesSupported => Rules is not null;

    /// <summary>Файлы по папкам первого уровня: так таблица читается как каталог модулей. Файлы без папки идут первой группой.</summary>
    public IEnumerable<IGrouping<string, RagFile>> Folders =>
        Files.GroupBy(f => f.Name.Contains('/') ? f.Name[..f.Name.IndexOf('/')] : "").OrderBy(g => g.Key.Length > 0).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Настройки моделей EzRag; null - сервис старой версии их не отдаёт.</summary>
    public RagSettingsView? Settings { get; private set; }

    public string Query { get; private set; } = "";
    public string? KindFilter { get; private set; }
    public List<RagHit>? Hits { get; private set; }
    public string? SearchError { get; private set; }

    public async Task OnGetAsync(string? q, string? kind, CancellationToken ct)
    {
        ViewData["Section"] = "rag";
        if (!Configured)
            return;
        Query = (q ?? "").Trim();
        KindFilter = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
        if (!await LoadAsync(ct))
            return;
        try
        {
            Settings = await rag.GetSettingsAsync(ct);
        }
        catch (RagServiceException)
        {
            // Модели - справка: страница работает и без неё.
        }
        if (Query.Length == 0)
            return;
        try
        {
            Hits = await rag.SearchAsync(Query, SearchLimit, KindFilter, ct);
        }
        catch (RagServiceException ex)
        {
            SearchError = ex.Message;
        }
    }

    /// <summary>Часть страницы, которая меняется во время индексации (состояние и файлы): её обновляет скрипт.</summary>
    public async Task<IActionResult> OnGetLiveAsync(CancellationToken ct)
    {
        ViewData["Section"] = "rag";
        if (!Configured)
            return NotFound();
        await LoadAsync(ct);
        return Partial("_RagLive", this);
    }

    /// <summary>Картинка фрагмента (кадр документа, страница, чертёж) - через админку, чтобы ключ EzRag не попадал в браузер.</summary>
    public async Task<IActionResult> OnGetImageAsync(long chunk, CancellationToken ct)
    {
        if (!Configured)
            return NotFound();
        try
        {
            if (await rag.GetImageAsync(chunk, ct) is not { } image)
                return NotFound();
            Response.Headers.CacheControl = "private, max-age=600";
            return File(image.Data, image.Mime);
        }
        catch (RagServiceException)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    // ---------------------------------------------------------------- действия администратора

    /// <summary>Загрузка одного файла: тело запроса - сам файл, имя с папками - в X-File-Name (URL-кодирование).</summary>
    public async Task<IActionResult> OnPostUploadAsync(CancellationToken ct)
    {
        if (!Configured)
            return NotFound();
        string name;
        try
        {
            name = Uri.UnescapeDataString(Request.Headers["X-File-Name"].ToString()).Replace('\\', '/').Trim('/');
        }
        catch (UriFormatException)
        {
            name = "";
        }
        if (name.Length == 0 || name.Length > MaxNameLength || name.Any(char.IsControl))
            return new JsonResult(new { ok = false, error = "Не удалось определить имя файла." }) { StatusCode = StatusCodes.Status400BadRequest };
        try
        {
            var result = await rag.UploadAsync(name, Request.Body, Request.ContentLength, ct);
            return new JsonResult(new { ok = true, id = result.Id, name = result.Name, replaced = result.Replaced });
        }
        catch (RagServiceException ex)
        {
            return new JsonResult(new { ok = false, error = ex.Message }) { StatusCode = StatusCodes.Status502BadGateway };
        }
    }

    /// <summary>Индексация: <c>pending</c> - только новые, <c>selected</c> - отмеченные заново, <c>all</c> - вся библиотека заново.</summary>
    public async Task<IActionResult> OnPostIndexAsync(string? mode, List<long>? ids, CancellationToken ct)
    {
        try
        {
            int queued;
            switch (mode)
            {
                case "selected":
                    if (ids is not { Count: > 0 })
                        return Fail("Отметьте файлы в таблице.");
                    queued = await rag.IndexAsync(ids, reread: true, ct);
                    break;
                case "all":
                    var all = (await rag.ListFilesAsync(ct)).Select(f => f.Id).ToList();
                    queued = all.Count == 0 ? 0 : await rag.IndexAsync(all, reread: true, ct);
                    break;
                default:
                    queued = await rag.IndexAsync(null, reread: false, ct);
                    break;
            }
            TempData["Flash"] = queued == 0
                ? "Индексировать нечего: все файлы уже обработаны."
                : $"В очередь поставлено: {RagTexts.Plural(queued, "файл", "файла", "файлов")}.";
        }
        catch (RagServiceException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage(null, null, null, "files");
    }

    /// <summary>Режим документов: <c>rule</c> - правило для модели в каждой сессии, <c>reference</c> - справочник для поиска.</summary>
    public async Task<IActionResult> OnPostModeAsync(string? mode, List<long>? ids, CancellationToken ct)
    {
        if (!RagModes.IsKnown(mode))
            return Fail("Неизвестный режим документа.");
        if (ids is not { Count: > 0 })
            return Fail("Не выбраны файлы.");
        try
        {
            var changed = await rag.SetModeAsync(ids, mode!, ct);
            TempData["Flash"] = changed == 0
                ? "Режим не изменился."
                : mode == RagModes.Rule
                    ? $"Правилами стали: {RagTexts.Plural(changed, "файл", "файла", "файлов")}. Модель получает их в каждой сессии."
                    : $"Справочными стали: {RagTexts.Plural(changed, "файл", "файла", "файлов")}. Их находит поиск.";
        }
        catch (RagServiceException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage(null, null, null, "files");
    }

    public async Task<IActionResult> OnPostCancelAsync(CancellationToken ct)
    {
        try
        {
            await rag.CancelIndexAsync(ct);
            TempData["Flash"] = "Индексация остановлена. Недообработанные файлы останутся ждать индексации.";
        }
        catch (RagServiceException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage(null, null, null, "files");
    }

    public async Task<IActionResult> OnPostDeleteAsync(List<long>? ids, CancellationToken ct)
    {
        if (ids is not { Count: > 0 })
            return Fail("Отметьте файлы в таблице.");
        try
        {
            var deleted = await rag.DeleteAsync(ids, ct);
            TempData["Flash"] = $"Удалено из базы знаний: {RagTexts.Plural(deleted, "файл", "файла", "файлов")}.";
        }
        catch (RagServiceException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage(null, null, null, "files");
    }

    /// <summary>Новый ключ доступа EzRag; админка запоминает его сама, ИИ-клиентам он нужен новый.</summary>
    public async Task<IActionResult> OnPostRotateKeyAsync([FromServices] RagConnectionStore store, CancellationToken ct)
    {
        if (Connection is not { } connection)
            return NotFound();
        try
        {
            // Ключ из EZRAG_TOKEN при перезапуске сервиса вернулся бы к прежнему: менять его нужно там.
            if ((await rag.GetSettingsAsync(ct)).KeyLocked)
            {
                TempData["FlashError"] = "Ключ задан переменной EZRAG_TOKEN у сервиса: чтобы сменить его, измените переменную (.env) и перезапустите EzRag.";
                return RedirectToPage(null, null, null, "connect");
            }
            var key = await rag.RotateKeyAsync(ct);
            store.Save(connection.Url, connection.PublicUrl, key);
            TempData["Flash"] = "Выпущен новый ключ. ИИ-клиентам со старым ключом нужно вписать новый.";
        }
        catch (RagServiceException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage(null, null, null, "connect");
    }

    private IActionResult Fail(string message)
    {
        TempData["FlashError"] = message;
        return RedirectToPage(null, null, null, "files");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        try
        {
            Status = await rag.GetStatusAsync(ct);
            Files = (await rag.ListFilesAsync(ct)).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            try
            {
                Rules = await rag.GetRulesAsync(ct);
            }
            catch (RagServiceException)
            {
                // Правила - дополнение: без них страница показывает файлы без режимов.
            }
            return true;
        }
        catch (RagServiceException ex)
        {
            ServiceError = ex.Message;
            return false;
        }
    }
}
