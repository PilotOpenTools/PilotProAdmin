using System.Text.Json;

namespace ProAdmin.Rag;

// Ответы EzRag: JSON в snake_case. Поля, которых нет в более старой версии сервиса, остаются пустыми.

/// <summary>Режимы документа в EzRag: правило (всегда у модели) и справочник (находится поиском).</summary>
public static class RagModes
{
    public const string Rule = "rule";
    public const string Reference = "reference";

    public static bool IsKnown(string? mode) => mode is Rule or Reference;
}

public sealed record RagCounts(int Files, int Indexed, int Pending, int Running, int Failed, int Chunks);

public sealed record RagCapabilities(bool Docling, bool Libreoffice, bool Tesseract, bool DwgConverter);

public sealed record RagWorking(long Id, string Name, string Stage);

public sealed class RagStatus
{
    public string Version { get; set; } = "";
    public RagCounts Counts { get; set; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>Файлов ждёт индексации (загружены, но ещё не обработаны).</summary>
    public int Pending { get; set; }

    /// <summary>Идёт индексация.</summary>
    public bool Busy { get; set; }

    public List<RagWorking> Working { get; set; } = [];

    /// <summary>Поиск по смыслу включён: задана модель эмбеддингов.</summary>
    public bool Semantic { get; set; }

    public string EmbeddingModel { get; set; } = "";

    /// <summary>Модель зрения подключена: картинки и сканы описываются.</summary>
    public bool Vision { get; set; }

    public RagCapabilities Capabilities { get; set; } = new(false, false, false, false);
    public bool AutoIndex { get; set; }
    public int MaxUploadMb { get; set; }
}

public sealed class RagWarning
{
    public string Code { get; set; } = "";
    public string Text { get; set; } = "";
    public Dictionary<string, string> Args { get; set; } = [];
}

public sealed class RagFile
{
    public long Id { get; set; }

    /// <summary>Имя вместе с папками: <c>ГОСТ/21.101.pdf</c>.</summary>
    public string Name { get; set; } = "";

    public string Ext { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Size { get; set; }

    /// <summary>uploaded, queued, working, indexed, error, unsupported.</summary>
    public string Status { get; set; } = "";

    public string Stage { get; set; } = "";
    public string Error { get; set; } = "";
    public List<RagWarning> Warnings { get; set; } = [];
    public string Parser { get; set; } = "";
    public int Pages { get; set; }
    public int Chunks { get; set; }
    public int Figures { get; set; }
    public double AddedAt { get; set; }
    public double? IndexedAt { get; set; }

    /// <summary>
    /// <c>rule</c> - правило: EzRag отдаёт его модели в каждой сессии без поиска; <c>reference</c> - справочный документ, его находит поиск.
    /// Пусто у EzRag, который режимов ещё не знает.
    /// </summary>
    public string Mode { get; set; } = "";

    public bool IsRule => Mode == RagModes.Rule;

    public bool IsBusy => Status is "queued" or "working";

    /// <summary>
    /// Примечания для списка файлов. «Поиск по смыслу выключен» у каждого файла только шумит: об этом говорит блок
    /// «Состояние», а на странице самого файла примечание остаётся.
    /// </summary>
    public IEnumerable<RagWarning> ListWarnings => Warnings.Where(w => w.Code != "no_embeddings");
}

public sealed class RagHit
{
    public long ChunkId { get; set; }
    public long FileId { get; set; }
    public string File { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Heading { get; set; } = "";
    public int? PageFrom { get; set; }
    public int? PageTo { get; set; }
    public bool HasImage { get; set; }
    public double Score { get; set; }
    public List<string> MatchedBy { get; set; } = [];
    public string Text { get; set; } = "";
}

public sealed class RagChunk
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public int? PageFrom { get; set; }
    public int? PageTo { get; set; }
    public string Heading { get; set; } = "";
    public bool HasImage { get; set; }
    public string Text { get; set; } = "";
    public bool Truncated { get; set; }
}

public sealed class RagChunkPage
{
    public int Total { get; set; }
    public List<RagChunk> Items { get; set; } = [];
    public RagFile File { get; set; } = new();
}

/// <summary>Что EzRag настроено на модели; ключи сервис не отдаёт.</summary>
public sealed record RagSettingsView(
    bool EmbeddingsEnabled, string EmbeddingsModel, bool VisionEnabled, string VisionModel,
    string OcrEngine, string OcrLanguages, bool AutoIndex, IReadOnlyList<string> Locked)
{
    public static RagSettingsView From(JsonElement root)
    {
        static string Text(JsonElement e, string section, string name) =>
            e.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
        static bool Flag(JsonElement e, string section, string name) =>
            e.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        var locked = root.TryGetProperty("locked", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
        return new RagSettingsView(
            Flag(root, "embeddings", "enabled"), Text(root, "embeddings", "model"),
            Flag(root, "vision", "enabled"), Text(root, "vision", "model"),
            Text(root, "ocr", "engine"), Text(root, "ocr", "languages"),
            root.TryGetProperty("auto_index", out var a) && a.ValueKind == JsonValueKind.True, locked);
    }

    /// <summary>Ключ доступа задан переменной окружения сервиса: «новый ключ» вернулся бы к прежнему при перезапуске.</summary>
    public bool KeyLocked => Locked.Contains("access_key");
}

/// <summary>Итог загрузки одного файла.</summary>
public sealed record RagUploadResult(long Id, string Name, bool Replaced);

/// <summary>
/// Что EzRag отдаёт моделям как правила (GET /api/rules): число правил, их объём, что не поместилось и что ещё не проиндексировано.
/// Поля читаются мягко: чего нет, то остаётся нулём. Списки <c>not_shown</c> и <c>not_indexed</c> приходят именами файлов,
/// число вместо списка тоже понимается (тогда имён нет).
/// </summary>
public sealed record RagRulesView(
    int Count, int Chars, bool Truncated,
    int NotShown, IReadOnlyList<string> NotShownNames,
    int NotIndexed, IReadOnlyList<string> NotIndexedNames)
{
    public static RagRulesView From(JsonElement root)
    {
        static int Number(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

        static (int Count, IReadOnlyList<string> Names) Listed(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var v)) return (0, []);
            return v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt32(out var n) => (n, []),
                JsonValueKind.Array => (v.GetArrayLength(),
                    v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()),
                _ => (0, []),
            };
        }

        var notShown = Listed(root, "not_shown");
        var notIndexed = Listed(root, "not_indexed");
        var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
        return new RagRulesView(Number(root, "count"), Number(root, "chars"), truncated,
            notShown.Count, notShown.Names, notIndexed.Count, notIndexed.Names);
    }

    /// <summary>Часть правил модель не получит: они не поместились в отведённый объём.</summary>
    public bool HasLoss => Truncated || NotShown > 0;
}
