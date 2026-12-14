using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProAdmin.Infrastructure;
using ProAdmin.Rag;

namespace ProAdmin.Tests;

/// <summary>Клиент EzRag против настоящего HTTP-сервера, который отвечает так же, как EzRag (ключ в Bearer, snake_case, multipart).</summary>
public sealed class RagClientTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pwa-ragclient-" + Guid.NewGuid().ToString("N"));
    private FakeEzRag _server = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await FakeEzRag.StartAsync();
        _services = new ServiceCollection()
            .AddHttpClient(RagClient.ClientName).Services
            .AddHttpClient(RagClient.UploadClientName).Services
            .BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _services.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { /* временная папка */ }
    }

    private RagClient Client(string? key = null, string? url = null)
    {
        var store = new RagConnectionStore(
            Options.Create(new AppOptions { DataDirectory = _dir, Rag = new RagServiceOptions { Url = url ?? _server.Url, ApiKey = key ?? FakeEzRag.Key } }),
            new EphemeralDataProtectionProvider(), NullLogger<RagConnectionStore>.Instance);
        return new RagClient(_services.GetRequiredService<IHttpClientFactory>(), store, new NetworkAddressMapper(null));
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task ReadsStatusAndFilesWithTheKey()
    {
        _server.Files.Add(new FakeEzRag.File(1, "ГОСТ/21.101.txt", Encoding.UTF8.GetBytes("основная надпись"), "indexed"));
        _server.Files.Add(new FakeEzRag.File(2, "заметки.md", Encoding.UTF8.GetBytes("x")));
        var client = Client();

        var status = await client.GetStatusAsync(default);
        Assert.Equal("0.1.0", status.Version);
        Assert.Equal(2, status.Counts.Files);
        Assert.Equal(1, status.Counts.Indexed);
        Assert.Equal(600, status.MaxUploadMb);
        Assert.True(status.Capabilities.Tesseract);

        var files = await client.ListFilesAsync(default);
        Assert.Equal(["ГОСТ/21.101.txt", "заметки.md"], files.Select(f => f.Name));
        Assert.Equal("indexed", files[0].Status);
        Assert.Equal("uploaded", files[1].Status);
        Assert.Equal(".txt", files[0].Ext);
    }

    [Fact]
    public async Task HidesNoEmbeddingsNoticeFromTheFileList()
    {
        _server.Files.Add(new FakeEzRag.File(1, "a.txt", [1], "indexed"));
        var file = (await Client().ListFilesAsync(default)).Single();
        Assert.Contains(file.Warnings, w => w.Code == "no_embeddings");
        Assert.DoesNotContain(file.ListWarnings, w => w.Code == "no_embeddings");
        Assert.Contains(file.ListWarnings, w => w.Code == "simple_pdf");
    }

    [Fact]
    public async Task WrongKeyIsReportedWithoutEchoingIt()
    {
        var ex = await Assert.ThrowsAsync<RagServiceException>(() => Client(key: "wrong-key-123").GetStatusAsync(default));
        Assert.Contains("отклонил ключ", ex.Message);
        Assert.DoesNotContain("wrong-key-123", ex.Message);
    }

    [Fact]
    public async Task UnreachableServiceGivesAReadableError()
    {
        var ex = await Assert.ThrowsAsync<RagServiceException>(() => Client(url: "http://127.0.0.1:9").GetStatusAsync(default));
        Assert.Contains("http://127.0.0.1:9", ex.Message);
        Assert.Contains("недоступен", ex.Message);
    }

    [Fact]
    public async Task NotConnectedClientSaysSo()
    {
        var store = new RagConnectionStore(Options.Create(new AppOptions { DataDirectory = _dir }), new EphemeralDataProtectionProvider(), NullLogger<RagConnectionStore>.Instance);
        var client = new RagClient(_services.GetRequiredService<IHttpClientFactory>(), store, new NetworkAddressMapper(null));
        Assert.False(client.IsConfigured);
        await Assert.ThrowsAsync<RagServiceException>(() => client.GetStatusAsync(default));
    }

    [Fact]
    public async Task UploadsAStreamWithTheFolderNameAndReplacesOnRepeat()
    {
        var client = Client();
        var content = "Текст регламента\nвторая строка";

        // Тело - поток без Seek, как у запроса браузера: клиент не должен требовать длину или позицию.
        var first = await client.UploadAsync("Регламенты/ГОСТ/21.101.txt", new NonSeekableStream(Bytes(content)), Encoding.UTF8.GetByteCount(content), default);
        Assert.False(first.Replaced);
        Assert.Equal("Регламенты/ГОСТ/21.101.txt", first.Name);
        var stored = Assert.Single(_server.Files);
        Assert.Equal("Регламенты/ГОСТ/21.101.txt", stored.Name);
        Assert.Equal(content, Encoding.UTF8.GetString(stored.Content));

        var second = await client.UploadAsync("Регламенты/ГОСТ/21.101.txt", Bytes("новая версия"), null, default);
        Assert.True(second.Replaced);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("новая версия", Encoding.UTF8.GetString(Assert.Single(_server.Files).Content));
    }

    [Fact]
    public async Task IndexesDeletesAndCancels()
    {
        _server.Files.Add(new FakeEzRag.File(1, "a.txt", [1]));
        _server.Files.Add(new FakeEzRag.File(2, "b.txt", [1]));
        var client = Client();

        Assert.Equal(2, await client.IndexAsync(null, reread: false, default));
        Assert.All(_server.Files, f => Assert.Equal("indexed", f.Status));
        Assert.Equal(1, await client.IndexAsync([2], reread: true, default));

        await client.CancelIndexAsync(default);
        Assert.Equal(1, await client.DeleteAsync([1], default));
        Assert.Equal("b.txt", Assert.Single(_server.Files).Name);
    }

    [Fact]
    public async Task SearchReturnsHitsWithPagesAndSources()
    {
        _server.Files.Add(new FakeEzRag.File(1, "ГОСТ 21.101.txt", Encoding.UTF8.GetBytes("Основная надпись чертежа"), "indexed"));
        var hits = await Client().SearchAsync("основная надпись", 8, null, default);
        var hit = Assert.Single(hits);
        Assert.Equal("ГОСТ 21.101.txt", hit.File);
        Assert.Equal(2, hit.PageFrom);
        Assert.Equal(3, hit.PageTo);
        Assert.Equal(["keywords", "meaning"], hit.MatchedBy);
        Assert.True(hit.HasImage);

        Assert.Empty(await Client().SearchAsync("такого нет нигде", 8, "text", default));
    }

    [Fact]
    public async Task ReadsChunksOfAFile()
    {
        _server.Files.Add(new FakeEzRag.File(7, "a.txt", Encoding.UTF8.GetBytes("фрагмент"), "indexed"));
        var page = await Client().GetChunksAsync(7, 0, 25, default);
        Assert.Equal(1, page.Total);
        Assert.Equal("фрагмент", page.Items.Single().Text);
        Assert.Equal("a.txt", page.File.Name);
        Assert.Contains("/api/files/7/chunks", _server.Calls.Last());
    }

    [Fact]
    public async Task ImageIsPassedOnOnlyWhenItIsAnImage()
    {
        var client = Client();
        var image = await client.GetImageAsync(10, default);
        Assert.NotNull(image);
        Assert.Equal("image/png", image.Value.Mime);

        // Чужой ответ (страница, скрипт) в браузер как картинка не уходит.
        _server.ImageMime = "text/html";
        Assert.Null(await client.GetImageAsync(10, default));
    }

    [Fact]
    public async Task RotatesTheKey()
    {
        var client = Client();
        var key = await client.RotateKeyAsync(default);
        Assert.StartsWith("rotated-", key);
        // Прежний ключ перестал действовать: об этом и предупреждает страница.
        await Assert.ThrowsAsync<RagServiceException>(() => client.GetStatusAsync(default));
        Assert.Equal("0.1.0", (await Client(key).GetStatusAsync(default)).Version);
    }

    [Fact]
    public async Task ReadsModelSettingsAndKeyLock()
    {
        var open = await Client().GetSettingsAsync(default);
        Assert.False(open.KeyLocked);
        Assert.False(open.EmbeddingsEnabled);
        Assert.Equal("rus,eng", open.OcrLanguages);

        _server.KeyFromEnvironment = true;
        Assert.True((await Client().GetSettingsAsync(default)).KeyLocked);
    }

    [Fact]
    public async Task TestChecksAddressThenKey()
    {
        var status = await Client().TestAsync(new RagConnection(_server.Url, "", FakeEzRag.Key, RagSource.Saved), default);
        Assert.Equal("0.1.0", status.Version);

        var wrongKey = await Assert.ThrowsAsync<RagServiceException>(() =>
            Client().TestAsync(new RagConnection(_server.Url, "", "nope", RagSource.Saved), default));
        Assert.Contains("отклонил ключ", wrongKey.Message);

        // По адресу отвечает не EzRag (нет /healthz): ключ туда не отправляется вовсе.
        var notEzRag = await Assert.ThrowsAsync<RagServiceException>(() =>
            Client().TestAsync(new RagConnection(_server.Url + "/nothing", "", FakeEzRag.Key, RagSource.Saved), default));
        Assert.Contains("не EzRag", notEzRag.Message);
        Assert.DoesNotContain(_server.Calls, call => call.Contains("/nothing/"));
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OlderServiceWithoutModesGivesNoRulesAndNoMode()
    {
        _server.Files.Add(new FakeEzRag.File(1, "a.txt", [1], "indexed"));
        var client = Client();

        Assert.Null(await client.GetRulesAsync(default));
        Assert.Equal("", (await client.ListFilesAsync(default)).Single().Mode);
    }

    [Fact]
    public async Task ReadsRulesAndSwitchesDocumentMode()
    {
        _server.ModesSupported = true;
        _server.RulesNotShown = 1;
        _server.Files.Add(new FakeEzRag.File(1, "правило.txt", Encoding.UTF8.GetBytes("не ставить жёлтые"), "indexed", "rule"));
        _server.Files.Add(new FakeEzRag.File(2, "справка.txt", [1], "indexed"));
        var client = Client();

        var rules = await client.GetRulesAsync(default);
        Assert.NotNull(rules);
        Assert.Equal(1, rules.Count);
        Assert.True(rules.HasLoss);
        Assert.Equal(1, rules.NotShown);
        Assert.Equal(["rule", "reference"], (await client.ListFilesAsync(default)).Select(f => f.Mode));

        Assert.Equal(1, await client.SetModeAsync([2], RagModes.Rule, default));
        Assert.Equal(0, await client.SetModeAsync([2], RagModes.Rule, default));
        Assert.All(await client.ListFilesAsync(default), f => Assert.True(f.IsRule));
    }

    [Fact]
    public void RulesViewReadsNotShownAsNumberOrList()
    {
        using var number = System.Text.Json.JsonDocument.Parse("{\"count\":2,\"chars\":900,\"truncated\":false,\"not_shown\":3}");
        using var list = System.Text.Json.JsonDocument.Parse("{\"count\":2,\"not_shown\":[\"a.md\",\"b.md\"]}");
        using var none = System.Text.Json.JsonDocument.Parse("{}");

        var counted = RagRulesView.From(number.RootElement);
        Assert.Equal((2, 900, false, 3), (counted.Count, counted.Chars, counted.Truncated, counted.NotShown));
        Assert.Empty(counted.NotShownNames);
        var named = RagRulesView.From(list.RootElement);
        Assert.Equal(2, named.NotShown);
        Assert.Equal(["a.md", "b.md"], named.NotShownNames);
        Assert.Equal(0, named.NotIndexed);
        Assert.False(RagRulesView.From(none.RootElement).HasLoss);
    }

    [Fact]
    public void RulesViewReadsFilesThatAreNotIndexedYet()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{\"count\":0,\"not_indexed\":[\"Регламенты/правило.txt\"],\"not_shown\":[]}");

        var rules = RagRulesView.From(doc.RootElement);

        Assert.Equal(1, rules.NotIndexed);
        Assert.Equal(["Регламенты/правило.txt"], rules.NotIndexedNames);
        Assert.False(rules.HasLoss);
    }
}
