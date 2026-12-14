using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ProAdmin.Infrastructure;

namespace ProAdmin.Rag;

/// <summary>EzRag недоступен, отклонил ключ или ответил ошибкой. Текст понятен пользователю.</summary>
public sealed class RagServiceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// HTTP-клиент EzRag (REST /api/*). Файлы и индекс хранит сам EzRag; админка - интерфейс управления.
/// Ключ доступа остаётся на стороне сервера админки и в браузер не отдаётся (кроме администратору на странице подключения).
/// </summary>
public sealed class RagClient(IHttpClientFactory factory, RagConnectionStore store, NetworkAddressMapper network)
{
    public const string ClientName = "rag";
    public const string UploadClientName = "rag-upload";

    /// <summary>Не больше стольки байт картинки пересылаем в браузер: миниатюра фрагмента, а не вложение.</summary>
    public const int MaxImageBytes = 20 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public bool IsConfigured => store.IsConfigured;

    public RagConnection? Connection => store.Current;

    public Task<RagStatus> GetStatusAsync(CancellationToken ct) => GetAsync<RagStatus>("api/status", ct);

    public Task<List<RagFile>> ListFilesAsync(CancellationToken ct) => GetAsync<List<RagFile>>("api/files", ct);

    /// <summary>Правила, которые EzRag отдаёт моделям; null - сервис старой версии режимов документов не знает.</summary>
    public async Task<RagRulesView?> GetRulesAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "api/rules", null, ClientName, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return null;
        await EnsureOk(response, ct);
        return RagRulesView.From(await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct));
    }

    /// <summary>Переводит файлы в режим <c>rule</c> или <c>reference</c>; возвращает, у скольких режим изменился.</summary>
    public async Task<int> SetModeAsync(IReadOnlyCollection<long> ids, string mode, CancellationToken ct) =>
        (await SendJsonAsync<ModeAnswer>(HttpMethod.Post, "api/files/mode", new { ids, mode }, ct)).Changed;

    public async Task<RagSettingsView> GetSettingsAsync(CancellationToken ct) =>
        RagSettingsView.From(await GetAsync<JsonElement>("api/settings", ct));

    public Task<RagChunkPage> GetChunksAsync(long fileId, int offset, int limit, CancellationToken ct) =>
        GetAsync<RagChunkPage>($"api/files/{fileId}/chunks?offset={offset}&limit={limit}", ct);

    public async Task<List<RagHit>> SearchAsync(string query, int limit, string? kind, CancellationToken ct)
    {
        var result = await SendJsonAsync<SearchAnswer>(HttpMethod.Post, "api/search",
            new { query, limit, kind = string.IsNullOrEmpty(kind) ? null : kind }, ct);
        return result.Hits;
    }

    public async Task<int> IndexAsync(IReadOnlyCollection<long>? ids, bool reread, CancellationToken ct)
    {
        var result = await SendJsonAsync<QueuedAnswer>(HttpMethod.Post, "api/index",
            new { reread, ids = ids is { Count: > 0 } ? ids : null }, ct);
        return result.Queued;
    }

    public async Task CancelIndexAsync(CancellationToken ct) =>
        await SendJsonAsync<JsonElement>(HttpMethod.Post, "api/index/cancel", new { }, ct);

    public async Task<int> DeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        (await SendJsonAsync<DeletedAnswer>(HttpMethod.Post, "api/files/delete", new { ids }, ct)).Deleted;

    /// <summary>Выпускает новый ключ доступа EzRag; прежний перестаёт работать сразу, в том числе у ИИ-клиентов.</summary>
    public async Task<string> RotateKeyAsync(CancellationToken ct) =>
        (await SendJsonAsync<KeyAnswer>(HttpMethod.Post, "api/key/rotate", new { }, ct)).Key;

    /// <summary>
    /// Передаёт файл EzRag потоком, не складывая его в память и на диск админки. <paramref name="name"/> - имя вместе с папками
    /// (<c>ГОСТ/21.101.pdf</c>): так файл появится в базе знаний.
    /// </summary>
    public async Task<RagUploadResult> UploadAsync(string name, Stream body, long? length, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(body);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (length is { } size)
            file.Headers.ContentLength = size;
        form.Add(file, "files", "file");
        form.Add(new StringContent(name), "paths");
        using var response = await SendAsync(HttpMethod.Post, "api/files", form, UploadClientName, ct);
        await EnsureOk(response, ct);
        var answer = await response.Content.ReadFromJsonAsync<UploadAnswer>(Json, ct)
                     ?? throw new RagServiceException("EzRag вернул пустой ответ на загрузку.");
        var result = answer.Results.FirstOrDefault() ?? throw new RagServiceException("EzRag не подтвердил загрузку файла.");
        if (!result.Ok)
            throw new RagServiceException(string.IsNullOrEmpty(result.Error) ? $"EzRag не принял файл «{name}»." : result.Error);
        return new RagUploadResult(result.Id, result.Name ?? name, result.Replaced);
    }

    /// <summary>Картинка фрагмента (кадр из документа, страница, чертёж); null - у фрагмента её нет.</summary>
    public async Task<(byte[] Data, string Mime)?> GetImageAsync(long chunkId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"api/chunks/{chunkId}/image", null, ClientName, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureOk(response, ct);
        var mime = response.Content.Headers.ContentType?.MediaType ?? "";
        // Отдаём в браузер только картинки: чужой ответ не должен выполниться как страница.
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || response.Content.Headers.ContentLength > MaxImageBytes)
            return null;
        return (await response.Content.ReadAsByteArrayAsync(ct), mime.ToLowerInvariant());
    }

    /// <summary>
    /// Проверка подключения до сохранения: сначала сервис отвечает на /healthz (без ключа), потом принимает ключ.
    /// Возвращает состояние сервиса.
    /// </summary>
    public async Task<RagStatus> TestAsync(RagConnection candidate, CancellationToken ct)
    {
        using (var health = await SendAsync(candidate, HttpMethod.Get, "healthz", null, ClientName, ct))
        {
            if (!health.IsSuccessStatusCode)
                throw new RagServiceException($"По адресу {candidate.Url} отвечает не EzRag (/healthz вернул {(int)health.StatusCode}).");
        }
        using var response = await SendAsync(candidate, HttpMethod.Get, "api/status", null, ClientName, ct);
        await EnsureOk(response, ct);
        return await response.Content.ReadFromJsonAsync<RagStatus>(Json, ct) ?? throw new RagServiceException("EzRag вернул пустой ответ.");
    }

    // -------------------------------------------------------------------------------------------------

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ClientName, ct);
        await EnsureOk(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new RagServiceException("EzRag вернул пустой ответ.");
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, JsonContent.Create(body, body.GetType(), options: Json), ClientName, ct);
        await EnsureOk(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new RagServiceException("EzRag вернул пустой ответ.");
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, string client, CancellationToken ct)
    {
        var connection = store.Current ?? throw new RagServiceException("База знаний не подключена: задайте адрес и ключ EzRag в «Настройках».");
        return SendAsync(connection, method, path, content, client, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(RagConnection connection, HttpMethod method, string path, HttpContent? content, string client, CancellationToken ct)
    {
        // Слэш в конце нужен, чтобы путь после адреса (EzRag за обратным прокси: http://host/rag) не терялся.
        var baseUrl = network.ToInternal(connection.Url) + "/";
        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
        try
        {
            // Ответ нужен целиком только для небольших JSON и картинок; ResponseHeadersRead не нужен.
            return await factory.CreateClient(client).SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new RagServiceException($"EzRag {connection.Url} недоступен: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RagServiceException($"EzRag {connection.Url} не ответил вовремя.", ex);
        }
    }

    private static async Task EnsureOk(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RagServiceException("EzRag отклонил ключ доступа. Проверьте ключ в «Настройках» (EZRAG_TOKEN у сервиса).");
        var detail = await DetailOf(response, ct);
        throw new RagServiceException($"EzRag: {detail ?? response.StatusCode.ToString()}");
    }

    private static async Task<string?> DetailOf(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var doc = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            foreach (var name in new[] { "detail", "error" })
                if (doc.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
        }
        return null;
    }

    private sealed class SearchAnswer { public List<RagHit> Hits { get; set; } = []; }
    private sealed class QueuedAnswer { public int Queued { get; set; } }
    private sealed class DeletedAnswer { public int Deleted { get; set; } }
    private sealed class ModeAnswer { public int Changed { get; set; } }
    private sealed class KeyAnswer { public string Key { get; set; } = ""; }
    private sealed class UploadAnswer { public List<UploadItem> Results { get; set; } = []; }

    private sealed class UploadItem
    {
        public bool Ok { get; set; }
        public long Id { get; set; }
        public string? Name { get; set; }
        public bool Replaced { get; set; }
        public string? Error { get; set; }
    }
}
