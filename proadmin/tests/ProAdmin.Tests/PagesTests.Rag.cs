using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using ProAdmin.Rag;

namespace ProAdmin.Tests;

/// <summary>
/// Раздел «База знаний»: страницы против настоящего HTTP-сервера, который отвечает как EzRag (<see cref="FakeEzRag"/>).
/// Просмотр и поиск доступны всем вошедшим, загрузка, удаление, индексация, ключ и подключение - только администратору.
/// </summary>
public sealed partial class PagesTests
{
    private RagConnectionStore RagStore => _factory.Services.GetRequiredService<RagConnectionStore>();

    /// <summary>Подключает EzRag на время теста и отключает после: хранилище подключения общее для всех тестов фабрики.</summary>
    private sealed class RagFixture(PagesTests tests, FakeEzRag server) : IAsyncDisposable
    {
        public FakeEzRag Server => server;
        public RagConnectionStore Store => tests.RagStore;

        public static async Task<RagFixture> StartAsync(PagesTests tests, string? url = null, string key = FakeEzRag.Key)
        {
            var server = await FakeEzRag.StartAsync();
            tests.RagStore.Save(url ?? server.Url, "", key);
            return new RagFixture(tests, server);
        }

        public async ValueTask DisposeAsync()
        {
            Store.Clear();
            await server.DisposeAsync();
        }
    }

    private HttpClient RagAdmin() => ClientFor(_factory.NewSession(withGitLab: true, prodAdmin: true));

    private HttpClient RagViewer() => ClientFor(_factory.NewSession(withGitLab: true));

    private static HttpRequestMessage RawUpload(string name, string content, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/Rag?handler=Upload")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content)),
        };
        request.Headers.Add("X-File-Name", Uri.EscapeDataString(name));
        request.Headers.Add("RequestVerificationToken", token);
        return request;
    }

    [Fact]
    public async Task KnowledgeBaseIsAbsentFromNavigationUntilConnected()
    {
        var viewer = RagViewer();
        Assert.DoesNotContain("href=\"/Rag\"", await viewer.GetStringAsync("/Settings"));

        var page = await Text(await viewer.GetAsync("/Rag"));
        Assert.Contains("База знаний не подключена", page);

        await using var rag = await RagFixture.StartAsync(this);
        var settings = await Text(await viewer.GetAsync("/Settings"));
        Assert.Contains("href=\"/Rag\"", settings);
        Assert.Contains("id=\"rag\"", settings);
    }

    [Fact]
    public async Task ViewerSeesTheLibraryButNeitherKeyNorControls()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "ГОСТ/21.101-2020.txt", Encoding.UTF8.GetBytes("Основная надпись"), "indexed"));
        rag.Server.Files.Add(new FakeEzRag.File(2, "заметки.md", [1]));

        var response = await RagViewer().GetAsync("/Rag");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await Text(response);
        Assert.Contains("ГОСТ", html);
        Assert.Contains("21.101-2020.txt", html);
        Assert.Contains("заметки.md", html);
        Assert.Contains("Только просмотр", html);
        Assert.DoesNotContain("rag-pick-files", html);
        Assert.DoesNotContain("name=\"ids\"", html);
        Assert.DoesNotContain("handler=Upload", html);
        Assert.DoesNotContain("RotateKey", html);
        Assert.DoesNotContain(FakeEzRag.Key, html);
        // Адрес для ИИ-клиентов виден всем: по нему подключаются, а вот ключ - только администратору.
        Assert.Contains(rag.Server.Url + "/mcp", html);
    }

    [Fact]
    public async Task AdminSeesTheKeyAndControls()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "a.txt", [1]));

        var response = await RagAdmin().GetAsync("/Rag");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var html = await Text(response);
        Assert.Contains("id=\"rag-pick-files\"", html);
        Assert.Contains("name=\"ids\"", html);
        Assert.Contains($"value=\"{FakeEzRag.Key}\"", html);
        Assert.Contains("type=\"password\"", html);
        Assert.DoesNotContain("Только просмотр", html);
    }

    [Fact]
    public async Task AdminUploadsAFileThroughTheAdminWithoutExposingTheKey()
    {
        await using var rag = await RagFixture.StartAsync(this);
        var admin = RagAdmin();
        var token = await AntiforgeryToken(admin, "/Rag");

        using var response = await admin.SendAsync(RawUpload("Регламенты/Приказ 15.txt", "Текст приказа", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"ok\":true", body);
        Assert.DoesNotContain(FakeEzRag.Key, body);

        var file = Assert.Single(rag.Server.Files);
        Assert.Equal("Регламенты/Приказ 15.txt", file.Name);
        Assert.Equal("Текст приказа", Encoding.UTF8.GetString(file.Content));
    }

    [Fact]
    public async Task UploadWithoutFileNameIsRefused()
    {
        await using var rag = await RagFixture.StartAsync(this);
        var admin = RagAdmin();
        var request = new HttpRequestMessage(HttpMethod.Post, "/Rag?handler=Upload") { Content = new ByteArrayContent([1, 2, 3]) };
        request.Headers.Add("RequestVerificationToken", await AntiforgeryToken(admin, "/Rag"));

        using var response = await admin.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(rag.Server.Files);
    }

    [Fact]
    public async Task UploadReportsAnUnavailableService()
    {
        await using var rag = await RagFixture.StartAsync(this, url: "http://127.0.0.1:9");
        var admin = RagAdmin();
        var token = await AntiforgeryToken(admin, "/Jobs");

        using var response = await admin.SendAsync(RawUpload("a.txt", "x", token));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("недоступен", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ViewerCannotUploadChangeOrIndex()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "a.txt", [1]));
        var viewer = RagViewer();
        var token = await AntiforgeryToken(viewer, "/Jobs");

        using var upload = await viewer.SendAsync(RawUpload("evil.txt", "x", token));
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);

        rag.Server.ModesSupported = true;
        foreach (var url in new[] { "/Rag?handler=Index", "/Rag?handler=Delete", "/Rag?handler=Mode", "/Rag?handler=Cancel", "/Rag?handler=RotateKey", "/Rag/Connection", "/Rag/Connection?handler=Reset" })
            Assert.Equal(HttpStatusCode.Forbidden, (await PostForm(viewer, "/Jobs", url, ("ids", "1"), ("mode", "all"))).StatusCode);

        var file = Assert.Single(rag.Server.Files);
        Assert.Equal("uploaded", file.Status);
        Assert.Equal("reference", file.Mode);
        Assert.DoesNotContain(rag.Server.Calls, call => call.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdminIndexesAndDeletes()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "a.txt", [1]));
        rag.Server.Files.Add(new FakeEzRag.File(2, "b.txt", [1]));
        var admin = RagAdmin();

        var index = await PostForm(admin, "/Rag", "/Rag?handler=Index", ("mode", "pending"));
        Assert.Equal(HttpStatusCode.Redirect, index.StatusCode);
        Assert.EndsWith("/Rag#files", index.Headers.Location!.OriginalString);
        Assert.All(rag.Server.Files, f => Assert.Equal("indexed", f.Status));

        var delete = await PostForm(admin, "/Rag", "/Rag?handler=Delete", ("ids", "1"));
        Assert.Equal(HttpStatusCode.Redirect, delete.StatusCode);
        Assert.Equal("b.txt", Assert.Single(rag.Server.Files).Name);

        // Ничего не отмечено: EzRag на удаление не вызывается.
        var deletes = rag.Server.Calls.Count(call => call.Contains("files/delete"));
        await PostForm(admin, "/Rag", "/Rag?handler=Delete");
        Assert.Equal(deletes, rag.Server.Calls.Count(call => call.Contains("files/delete")));
    }

    [Fact]
    public async Task SearchShowsHitsWithSourcesAndPages()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "ГОСТ 21.101.txt", Encoding.UTF8.GetBytes("Основная надпись чертежа"), "indexed"));

        var html = await Text(await RagViewer().GetAsync("/Rag?q=" + Uri.EscapeDataString("основная надпись")));
        Assert.Contains("ГОСТ 21.101.txt", html);
        Assert.Contains("Основная надпись чертежа", html);
        Assert.Contains("handler=Image&chunk=10", html);

        var nothing = await Text(await RagViewer().GetAsync("/Rag?q=" + Uri.EscapeDataString("такого нет нигде")));
        Assert.DoesNotContain("handler=Image", nothing);
    }

    [Fact]
    public async Task FragmentImageGoesThroughTheAdminAndOnlyAsAnImage()
    {
        await using var rag = await RagFixture.StartAsync(this);
        var viewer = RagViewer();

        using var image = await viewer.GetAsync("/Rag?handler=Image&chunk=10");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);

        rag.Server.ImageMime = "text/html";
        using var notImage = await viewer.GetAsync("/Rag?handler=Image&chunk=10");
        Assert.Equal(HttpStatusCode.NotFound, notImage.StatusCode);
    }

    [Fact]
    public async Task LivePartCarriesSummaryLegendAndFilesOnly()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "живой.txt", [1]));

        var html = await Text(await RagViewer().GetAsync("/Rag?handler=Live"));
        Assert.Contains("id=\"rag-summary\"", html);
        Assert.Contains("id=\"rag-legend\"", html);
        Assert.Contains("id=\"rag-files\"", html);
        Assert.Contains("живой.txt", html);
        Assert.DoesNotContain("id=\"main-navigation\"", html);
    }

    [Fact]
    public async Task FilePageShowsFragmentsAndUnknownFileDoesNotCrash()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(5, "приказ.txt", Encoding.UTF8.GetBytes("пункт первый"), "indexed"));
        var viewer = RagViewer();

        var html = await Text(await viewer.GetAsync("/Rag/File/5"));
        Assert.Contains("приказ.txt", html);
        Assert.Contains("пункт первый", html);

        var missing = await viewer.GetAsync("/Rag/File/404");
        Assert.NotEqual(HttpStatusCode.InternalServerError, missing.StatusCode);
    }

    [Fact]
    public async Task UnavailableServiceShowsTheReasonInsteadOfFailing()
    {
        await using var rag = await RagFixture.StartAsync(this, url: "http://127.0.0.1:9");
        var response = await RagAdmin().GetAsync("/Rag");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await Text(response);
        Assert.Contains("недоступен", html);
        Assert.Contains("Проверить подключение", html);
        Assert.DoesNotContain("rag-pick-files", html);
    }

    [Fact]
    public async Task WrongKeyIsNotSaved()
    {
        await using var rag = await RagFixture.StartAsync(this);
        var admin = RagAdmin();

        var response = await PostForm(admin, "/Rag/Connection", "/Rag/Connection",
            ("Address", rag.Server.Url), ("PublicUrl", ""), ("ApiKey", "wrong-key"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await Text(response);
        Assert.Contains("отклонил ключ", html);
        Assert.Contains("Подключение не сохранено", html);
        Assert.DoesNotContain("wrong-key", html);
        Assert.Equal(FakeEzRag.Key, rag.Store.Current!.ApiKey);
    }

    [Fact]
    public async Task ConnectionIsSavedOnlyAfterTheServiceAnswers()
    {
        var server = await FakeEzRag.StartAsync();
        try
        {
            Assert.Null(RagStore.Current);
            var admin = RagAdmin();

            // Адрес, где отвечает не EzRag, и закрытый порт не сохраняются.
            foreach (var address in new[] { server.Url + "/nothing", "http://127.0.0.1:9", "ftp://ezrag", "http://user:pw@ezrag:8765" })
            {
                var failed = await PostForm(admin, "/Rag/Connection", "/Rag/Connection", ("Address", address), ("ApiKey", FakeEzRag.Key));
                Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
                Assert.Contains("alert-error", await failed.Content.ReadAsStringAsync());
                Assert.Null(RagStore.Current);
            }

            var saved = await PostForm(admin, "/Rag/Connection", "/Rag/Connection",
                ("Address", server.Url + "/"), ("PublicUrl", "https://rag.example.com/"), ("ApiKey", FakeEzRag.Key));
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            var current = RagStore.Current!;
            Assert.Equal(server.Url, current.Url);
            Assert.Equal("https://rag.example.com", current.PublicUrl);
            Assert.Equal(FakeEzRag.Key, current.ApiKey);
            Assert.Equal(RagSource.Saved, current.Source);

            // Пустой ключ при прежнем адресе оставляет прежний ключ, при другом адресе - не переносится.
            var same = await PostForm(admin, "/Rag/Connection", "/Rag/Connection", ("Address", server.Url), ("ApiKey", ""));
            Assert.Equal(HttpStatusCode.Redirect, same.StatusCode);
            var other = await PostForm(admin, "/Rag/Connection", "/Rag/Connection", ("Address", "http://127.0.0.1:9"), ("ApiKey", ""));
            Assert.Contains("Введите ключ доступа", await Text(other));
            Assert.Equal(server.Url, RagStore.Current!.Url);

            var reset = await PostForm(admin, "/Rag/Connection", "/Rag/Connection?handler=Reset");
            Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
            Assert.Null(RagStore.Current);
        }
        finally
        {
            RagStore.Clear();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectionPageIsReadOnlyForViewersAndNeverPrintsTheKey()
    {
        await using var rag = await RagFixture.StartAsync(this);

        var viewer = await Text(await RagViewer().GetAsync("/Rag/Connection"));
        Assert.Contains("Только просмотр", viewer);
        Assert.DoesNotContain("name=\"ApiKey\"", viewer);
        Assert.DoesNotContain(FakeEzRag.Key, viewer);

        var admin = await Text(await RagAdmin().GetAsync("/Rag/Connection"));
        Assert.Contains("name=\"ApiKey\"", admin);
        Assert.DoesNotContain(FakeEzRag.Key, admin);
    }

    [Fact]
    public async Task RotatingTheKeyKeepsTheAdminConnectedUnlessItIsFixedByTheService()
    {
        await using var rag = await RagFixture.StartAsync(this);
        var admin = RagAdmin();

        // Ключ из EZRAG_TOKEN сервису не сменить: страница объясняет, что делать, а сохранённый ключ остаётся.
        rag.Server.KeyFromEnvironment = true;
        var locked = await PostForm(admin, "/Rag", "/Rag?handler=RotateKey");
        Assert.Equal(HttpStatusCode.Redirect, locked.StatusCode);
        Assert.Equal(FakeEzRag.Key, rag.Store.Current!.ApiKey);
        Assert.DoesNotContain(rag.Server.Calls, call => call.Contains("key/rotate"));

        rag.Server.KeyFromEnvironment = false;
        var rotated = await PostForm(admin, "/Rag", "/Rag?handler=RotateKey");
        Assert.Equal(HttpStatusCode.Redirect, rotated.StatusCode);
        var key = rag.Store.Current!.ApiKey;
        Assert.StartsWith("rotated-", key);
        Assert.Equal(key, rag.Server.CurrentKey);

        // Админка продолжает работать с новым ключом.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Rag")).StatusCode);
        Assert.DoesNotContain("отклонил", await Text(await admin.GetAsync("/Rag")));
    }

    [Fact]
    public async Task FilesAreGroupedByFolderLikeTheModuleCatalog()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "Регламенты/Охрана труда/приказ.txt", [1], "indexed"));
        rag.Server.Files.Add(new FakeEzRag.File(2, "Регламенты/график.md", [1]));
        rag.Server.Files.Add(new FakeEzRag.File(3, "заметки.md", [1]));

        var html = await Text(await RagAdmin().GetAsync("/Rag"));
        Assert.Contains("class=\"folder-row\"", html);
        Assert.Contains("Файлы вне папок", html);
        // Файл в подпапке показывает путь внутри папки, а не всё имя.
        Assert.Contains("Охрана труда/", html);
        Assert.Contains("приказ.txt", html);
        Assert.Contains("Переиндексировать папку", html);
        Assert.Contains("Удалить папку", html);
        Assert.Contains("id=\"filter\"", html);
        // Прежнего оформления «библиотеки» (перетаскивание в рамку, флажки) нет.
        Assert.DoesNotContain("rag-drop\" tabindex", html);
        Assert.DoesNotContain("data-rag-all", html);
    }

    [Fact]
    public async Task OlderServiceWithoutModesShowsNoModeColumn()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.Files.Add(new FakeEzRag.File(1, "a.txt", [1], "indexed"));

        var html = await Text(await RagAdmin().GetAsync("/Rag"));
        Assert.DoesNotContain("Сделать правилом", html);
        Assert.DoesNotContain("<th title=\"Правило модель", html);
        Assert.Contains("a.txt", html);
    }

    [Fact]
    public async Task DocumentModeIsShownAndAdminSwitchesIt()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.ModesSupported = true;
        rag.Server.Files.Add(new FakeEzRag.File(1, "Политика/замечания.txt", Encoding.UTF8.GetBytes("Жёлтые замечания не ставить"), "indexed", "rule"));
        rag.Server.Files.Add(new FakeEzRag.File(2, "Политика/справка.txt", [1], "indexed"));
        var admin = RagAdmin();

        var html = await Text(await admin.GetAsync("/Rag"));
        Assert.Contains(">правило</span>", html);
        Assert.Contains(">справочный</span>", html);
        Assert.Contains("правил: 1", html);
        Assert.Contains("Сделать справочным", html);
        Assert.Contains("Сделать правилом", html);

        var viewer = await Text(await RagViewer().GetAsync("/Rag"));
        Assert.Contains(">правило</span>", viewer);
        Assert.DoesNotContain("Сделать правилом", viewer);

        var changed = await PostForm(admin, "/Rag", "/Rag?handler=Mode", ("ids", "2"), ("mode", "rule"));
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.All(rag.Server.Files, f => Assert.Equal("rule", f.Mode));

        // Неизвестный режим до EzRag не доходит.
        var calls = rag.Server.Calls.Count(call => call.Contains("files/mode"));
        await PostForm(admin, "/Rag", "/Rag?handler=Mode", ("ids", "1"), ("mode", "secret"));
        Assert.Equal(calls, rag.Server.Calls.Count(call => call.Contains("files/mode")));
    }

    [Fact]
    public async Task RulesThatDoNotFitAreCalledOut()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.ModesSupported = true;
        rag.Server.RulesNotShown = 2;
        rag.Server.Files.Add(new FakeEzRag.File(1, "правило.txt", [1], "indexed", "rule"));

        var html = await Text(await RagAdmin().GetAsync("/Rag"));
        Assert.Contains("Не все правила попадают к модели", html);
        Assert.Contains("не поместилось 2 документа", html);
        Assert.Contains("не-поместилось-1.md, не-поместилось-2.md", html);
    }

    [Fact]
    public async Task RulesThatAreNotIndexedYetAreCalledOutForAdminsAndViewers()
    {
        await using var rag = await RagFixture.StartAsync(this);
        rag.Server.ModesSupported = true;
        rag.Server.Files.Add(new FakeEzRag.File(1, "Регламенты/<правило>.txt", [1], "uploaded", "rule"));

        var admin = await Text(await RagAdmin().GetAsync("/Rag"));
        Assert.Contains("не проиндексированы: 1 документ (Регламенты/<правило>.txt)", admin);
        Assert.DoesNotContain("<правило>", await (await RagAdmin().GetAsync("/Rag")).Content.ReadAsStringAsync());
        Assert.Contains("Запустите индексацию", admin);
        var viewer = await Text(await RagViewer().GetAsync("/Rag"));
        Assert.Contains("не проиндексированы: 1 документ", viewer);
        Assert.DoesNotContain("Запустите индексацию", viewer);
    }

    [Fact]
    public async Task EmptyKnowledgeBaseExplainsHowToFillIt()
    {
        await using var rag = await RagFixture.StartAsync(this);

        var admin = await Text(await RagAdmin().GetAsync("/Rag"));
        Assert.Contains("class=\"empty\"", admin);
        Assert.Contains("Загрузить файлы", admin);
        var viewer = await Text(await RagViewer().GetAsync("/Rag"));
        Assert.Contains("пока нет файлов", viewer);
        Assert.DoesNotContain("Загрузить файлы", viewer);
    }
}
