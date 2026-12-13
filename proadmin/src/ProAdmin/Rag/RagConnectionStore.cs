using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ProAdmin.Infrastructure;

namespace ProAdmin.Rag;

/// <summary>Откуда взято подключение к EzRag.</summary>
public enum RagSource
{
    /// <summary>Сохранено в «Настройках» (data/rag.json), ключ зашифрован.</summary>
    Saved,

    /// <summary>Задано при установке: <c>App__Rag__Url</c>, <c>App__Rag__ApiKey</c> (.env).</summary>
    Environment,
}

/// <summary>Подключение к сервису EzRag: адрес для админки, адрес для людей и ИИ-клиентов, ключ доступа.</summary>
public sealed record RagConnection(string Url, string PublicUrl, string ApiKey, RagSource Source)
{
    /// <summary>Адрес, который открывают в браузере и вписывают в ИИ-клиенты: внешний, если задан, иначе тот же, что у админки.</summary>
    public string BrowserUrl => PublicUrl.Length > 0 ? PublicUrl : Url;

    public string McpUrl => BrowserUrl + "/mcp";
}

/// <summary>
/// Подключение к EzRag. Сохранённое в «Настройках» важнее заданного при установке: администратор может подключить
/// другой сервер, не трогая .env. Ключ хранится зашифрованным (DataProtection, как пароли служебных учётных записей).
/// </summary>
public sealed class RagConnectionStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Stored(string Url, string PublicUrl, string ProtectedKey);

    private readonly string _path;
    private readonly RagServiceOptions _environment;
    private readonly IDataProtector _protector;
    private readonly ILogger<RagConnectionStore> _logger;
    private readonly object _lock = new();
    private RagConnection? _current;

    public RagConnectionStore(IOptions<AppOptions> options, IDataProtectionProvider protection, ILogger<RagConnectionStore> logger)
    {
        _environment = options.Value.Rag;
        _protector = protection.CreateProtector("ProAdmin.Rag.Key");
        _logger = logger;
        _path = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "rag.json");
        _current = Load();
    }

    /// <summary>Действующее подключение; null - EzRag не подключён, раздела «База знаний» нет.</summary>
    public RagConnection? Current
    {
        get { lock (_lock) return _current; }
    }

    public bool IsConfigured => Current is not null;

    /// <summary>Подключение, заданное при установке (.env), - то, к чему вернёт «Сбросить».</summary>
    public RagConnection? FromEnvironment() => FromEnvironment(_environment);

    /// <summary>Сохраняет подключение (адреса уже проверены <see cref="TryNormalize"/>).</summary>
    public RagConnection Save(string url, string publicUrl, string apiKey)
    {
        var connection = new RagConnection(url, publicUrl, apiKey, RagSource.Saved);
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Stored(url, publicUrl, _protector.Protect(apiKey)), Json));
            File.Move(tmp, _path, overwrite: true);
            _current = connection;
        }
        return connection;
    }

    /// <summary>Убирает сохранённое подключение: остаётся заданное при установке, а если его нет - EzRag отключён.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            File.Delete(_path);
            _current = FromEnvironment(_environment);
        }
    }

    /// <summary>Адрес сервиса: http или https, без логина, параметров и якоря; завершающий «/» убирается.</summary>
    public static bool TryNormalize(string? input, out string url, out string error)
    {
        url = "";
        error = "";
        var text = input?.Trim() ?? "";
        if (text.Length == 0)
        {
            error = "Укажите адрес.";
            return false;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            error = "Адрес должен начинаться с http:// или https://, например http://ezrag:8765.";
            return false;
        }
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "В адресе не должно быть логина, параметров и якоря: ключ вводится отдельно.";
            return false;
        }
        url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    private RagConnection? Load()
    {
        if (File.Exists(_path))
        {
            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path), Json);
                if (stored is { Url.Length: > 0, ProtectedKey.Length: > 0 })
                    return new RagConnection(stored.Url, stored.PublicUrl ?? "", _protector.Unprotect(stored.ProtectedKey), RagSource.Saved);
            }
            catch (Exception ex) when (ex is JsonException or IOException or CryptographicException or FormatException)
            {
                // Ключи шифрования заменены или файл повреждён: подключение придётся ввести заново, остальная админка работает.
                _logger.LogError(ex, "Не удалось прочитать подключение к EzRag из {Path}", _path);
            }
        }
        return FromEnvironment(_environment);
    }

    private static RagConnection? FromEnvironment(RagServiceOptions options)
    {
        if (!options.IsConfigured || !TryNormalize(options.Url, out var url, out _))
            return null;
        var publicUrl = TryNormalize(options.PublicUrl, out var normalized, out _) ? normalized : "";
        return new RagConnection(url, publicUrl, options.ApiKey!.Trim(), RagSource.Environment);
    }
}
