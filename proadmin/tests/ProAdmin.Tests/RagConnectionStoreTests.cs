using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProAdmin.Infrastructure;
using ProAdmin.Rag;

namespace ProAdmin.Tests;

/// <summary>Подключение к EzRag: что считается адресом, где хранится ключ и что важнее - сохранённое или заданное при установке.</summary>
public sealed class RagConnectionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pwa-rag-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* временная папка */ }
    }

    private RagConnectionStore Create(RagServiceOptions? environment = null, IDataProtectionProvider? protection = null) =>
        new(Options.Create(new AppOptions { DataDirectory = _dir, Rag = environment ?? new RagServiceOptions() }),
            protection ?? _protection, NullLogger<RagConnectionStore>.Instance);

    [Theory]
    [InlineData("http://ezrag:8765", "http://ezrag:8765")]
    [InlineData("  http://ezrag:8765/  ", "http://ezrag:8765")]
    [InlineData("https://rag.example.com/", "https://rag.example.com")]
    [InlineData("https://example.com/rag/", "https://example.com/rag")]
    [InlineData("HTTP://EZRAG:8765", "http://ezrag:8765")]
    public void NormalizesTheAddress(string input, string expected)
    {
        Assert.True(RagConnectionStore.TryNormalize(input, out var url, out var error), error);
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ezrag:8765")]
    [InlineData("ftp://ezrag")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://user:pass@ezrag:8765")]
    [InlineData("http://ezrag:8765/?key=abc")]
    [InlineData("http://ezrag:8765/#frag")]
    public void RefusesWhatIsNotAServiceAddress(string? input)
    {
        Assert.False(RagConnectionStore.TryNormalize(input, out var url, out var error));
        Assert.Equal("", url);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void IsNotConfiguredUntilSomethingIsSetUp()
    {
        var store = Create();
        Assert.False(store.IsConfigured);
        Assert.Null(store.Current);
        Assert.Null(store.FromEnvironment());
    }

    [Fact]
    public void TakesTheConnectionFromTheEnvironment()
    {
        var store = Create(new RagServiceOptions { Url = "http://ezrag:8765/", PublicUrl = "https://rag.example.com/", ApiKey = " key-1 " });
        var current = store.Current!;
        Assert.Equal(RagSource.Environment, current.Source);
        Assert.Equal("http://ezrag:8765", current.Url);
        Assert.Equal("https://rag.example.com", current.BrowserUrl);
        Assert.Equal("https://rag.example.com/mcp", current.McpUrl);
        Assert.Equal("key-1", current.ApiKey);
    }

    [Fact]
    public void PublicAddressFallsBackToTheInternalOne()
    {
        var current = Create(new RagServiceOptions { Url = "http://ezrag:8765", ApiKey = "k" }).Current!;
        Assert.Equal("", current.PublicUrl);
        Assert.Equal("http://ezrag:8765", current.BrowserUrl);
        Assert.Equal("http://ezrag:8765/mcp", current.McpUrl);
    }

    [Theory]
    [InlineData(null, "k")]
    [InlineData("http://ezrag:8765", null)]
    [InlineData("http://ezrag:8765", "  ")]
    [InlineData("not a url", "k")]
    public void IncompleteEnvironmentMeansNotConnected(string? url, string? key)
    {
        Assert.Null(Create(new RagServiceOptions { Url = url, ApiKey = key }).Current);
    }

    [Fact]
    public void SavedConnectionSurvivesRestartAndKeepsTheKeyEncrypted()
    {
        Create().Save("http://rag.local:8765", "", "super-secret-key");

        var raw = File.ReadAllText(Path.Combine(_dir, "rag.json"));
        Assert.Contains("http://rag.local:8765", raw);
        Assert.DoesNotContain("super-secret-key", raw);

        var reloaded = Create().Current!;
        Assert.Equal(RagSource.Saved, reloaded.Source);
        Assert.Equal("http://rag.local:8765", reloaded.Url);
        Assert.Equal("super-secret-key", reloaded.ApiKey);
    }

    [Fact]
    public void SavedConnectionWinsOverTheEnvironmentAndClearGoesBack()
    {
        var environment = new RagServiceOptions { Url = "http://ezrag:8765", ApiKey = "env-key" };
        var store = Create(environment);
        store.Save("http://other:1", "", "saved-key");
        Assert.Equal("saved-key", store.Current!.ApiKey);
        Assert.Equal("env-key", store.FromEnvironment()!.ApiKey);

        store.Clear();
        Assert.Equal(RagSource.Environment, store.Current!.Source);
        Assert.Equal("http://ezrag:8765", store.Current.Url);
        Assert.False(File.Exists(Path.Combine(_dir, "rag.json")));
    }

    [Fact]
    public void ClearWithoutEnvironmentDisconnects()
    {
        var store = Create();
        store.Save("http://rag.local:8765", "", "k");
        store.Clear();
        Assert.False(store.IsConfigured);
        store.Clear(); // повторный сброс ничего не ломает
    }

    [Fact]
    public void UnreadableFileFallsBackToTheEnvironmentInsteadOfFailingTheStartup()
    {
        Create().Save("http://rag.local:8765", "", "k");

        // Другие ключи шифрования (например, потеряна папка keys): расшифровать нечем.
        var other = Create(new RagServiceOptions { Url = "http://ezrag:8765", ApiKey = "env-key" }, new EphemeralDataProtectionProvider());
        Assert.Equal(RagSource.Environment, other.Current!.Source);
        Assert.Equal("env-key", other.Current.ApiKey);

        File.WriteAllText(Path.Combine(_dir, "rag.json"), "{ это не json");
        Assert.Null(Create().Current);
    }
}
