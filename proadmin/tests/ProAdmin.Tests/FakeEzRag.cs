using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ProAdmin.Tests;

/// <summary>
/// Настоящий HTTP-сервер с тем, что EzRag отвечает на /api/* (по его документации и коду): ключ в Authorization: Bearer,
/// snake_case в JSON, загрузка multipart с полем paths. Нужен тестам клиента и страниц «База знаний».
/// </summary>
public sealed class FakeEzRag : IAsyncDisposable
{
    public const string Key = "fake-ezrag-key";

    public sealed record File(long Id, string Name, byte[] Content, string Status = "uploaded");

    private readonly WebApplication _app;
    private long _nextId = 1;

    public string Url { get; private set; } = "";
    public ConcurrentQueue<string> Calls { get; } = new();
    public List<File> Files { get; } = [];
    public string CurrentKey { get; private set; } = Key;
    public bool KeyFromEnvironment { get; set; }

    /// <summary>Тип, который сервер вернёт для /api/chunks/{id}/image.</summary>
    public string ImageMime { get; set; } = "image/png";

    private FakeEzRag()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        Map(_app);
    }

    public static async Task<FakeEzRag> StartAsync()
    {
        var fake = new FakeEzRag();
        await fake._app.StartAsync();
        fake.Url = fake._app.Urls.First();
        return fake;
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/healthz", () => new { ok = true, version = "0.1.0" });
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                Calls.Enqueue($"{ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString}");
                var header = ctx.Request.Headers.Authorization.ToString();
                var given = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(CurrentKey)))
                {
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized", detail = "Access key required" });
                    return;
                }
            }
            await next();
        });

        app.MapGet("/api/status", () =>
        {
            var files = Files;
            return new
            {
                version = "0.1.0",
                counts = new { files = files.Count, indexed = files.Count(f => f.Status == "indexed"), pending = files.Count(f => f.Status == "uploaded"), running = 0, failed = 0, chunks = files.Count(f => f.Status == "indexed") },
                pending = files.Count(f => f.Status == "uploaded"),
                busy = false,
                working = Array.Empty<object>(),
                semantic = false,
                embedding_model = "",
                vision = false,
                capabilities = new { docling = false, libreoffice = true, tesseract = true, dwg_converter = false },
                auto_index = false,
                max_upload_mb = 600,
            };
        });
        app.MapGet("/api/files", () => Files.Select(Dto));
        app.MapGet("/api/settings", () => new
        {
            auto_index = false,
            embeddings = new { enabled = false, base_url = "", model = "", api_key_set = false },
            vision = new { enabled = false, base_url = "", model = "", api_key_set = false },
            ocr = new { engine = "auto", languages = "rus,eng" },
            locked = KeyFromEnvironment ? new[] { "access_key" } : Array.Empty<string>(),
        });
        app.MapPost("/api/files", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var results = new List<object>();
            var paths = form["paths"];
            for (var i = 0; i < form.Files.Count; i++)
            {
                var name = i < paths.Count && !string.IsNullOrEmpty(paths[i]) ? paths[i]! : form.Files[i].FileName;
                await using var stream = form.Files[i].OpenReadStream();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                var existing = Files.FindIndex(f => f.Name == name);
                var file = new File(existing >= 0 ? Files[existing].Id : _nextId++, name, copy.ToArray());
                if (existing >= 0) Files[existing] = file; else Files.Add(file);
                results.Add(new { ok = true, id = file.Id, name, replaced = existing >= 0 });
            }
            return new { results, pending = Files.Count };
        }).DisableAntiforgery();
        app.MapPost("/api/files/delete", (JsonElement body) =>
        {
            var ids = body.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToList();
            Files.RemoveAll(f => ids.Contains(f.Id));
            return new { ok = true, deleted = ids.Count };
        });
        app.MapPost("/api/index", (JsonElement body) =>
        {
            var reread = body.TryGetProperty("reread", out var r) && r.ValueKind == JsonValueKind.True;
            var ids = body.TryGetProperty("ids", out var i) && i.ValueKind == JsonValueKind.Array ? i.EnumerateArray().Select(x => x.GetInt64()).ToHashSet() : null;
            var queued = 0;
            for (var n = 0; n < Files.Count; n++)
            {
                var f = Files[n];
                if (ids is not null && !ids.Contains(f.Id)) continue;
                if (ids is null && f.Status != "uploaded") continue;
                if (f.Status == "indexed" && !reread) continue;
                Files[n] = f with { Status = "indexed" };
                queued++;
            }
            return new { queued };
        });
        app.MapPost("/api/index/cancel", () => new { ok = true });
        app.MapPost("/api/key/rotate", () => new { key = CurrentKey = "rotated-" + Guid.NewGuid().ToString("N")[..8] });
        app.MapPost("/api/search", (JsonElement body) =>
        {
            var query = body.GetProperty("query").GetString() ?? "";
            var hits = Files.Where(f => f.Status == "indexed" && Encoding.UTF8.GetString(f.Content).Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(f => new
                {
                    chunk_id = f.Id * 10, file_id = f.Id, file = f.Name, kind = "text", heading = "1 Область применения", page_from = 2, page_to = 3,
                    has_image = true, score = 0.0328, matched_by = new[] { "keywords", "meaning" }, text = Encoding.UTF8.GetString(f.Content),
                });
            return new { hits };
        });
        app.MapGet("/api/files/{id:long}/chunks", (long id) =>
            Files.FirstOrDefault(f => f.Id == id) is { } f
                ? Results.Json(new { total = 1, items = new[] { new { id = f.Id * 10, kind = "text", page_from = 1, page_to = 1, heading = "", has_image = false, text = Encoding.UTF8.GetString(f.Content), truncated = false } }, file = Dto(f) })
                : Results.Json(new { detail = "No such file" }, statusCode: 404));
        app.MapGet("/api/chunks/{id:long}/image", (long id) => Results.Bytes([0x89, 0x50, 0x4E, 0x47], ImageMime));
    }

    private static object Dto(File f) => new
    {
        id = f.Id, name = f.Name, ext = Path.GetExtension(f.Name), kind = "text", size = f.Content.Length, status = f.Status, stage = "", error = "",
        warnings = f.Status == "indexed" ? new object[] { new { code = "no_embeddings", text = "x", args = new { } }, new { code = "simple_pdf", text = "x", args = new { } } } : [],
        parser = "plain", pages = 0, chunks = f.Status == "indexed" ? 1 : 0, figures = 0, added_at = 1_800_000_000.0, indexed_at = (double?)null,
    };

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
