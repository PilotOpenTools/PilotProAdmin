using System.Globalization;
using System.Text.RegularExpressions;

namespace ProAdmin.Rag;

/// <summary>Русские подписи к данным EzRag: сервис отдаёт коды (статусы, этапы, предупреждения), а не фразы.</summary>
public static partial class RagTexts
{
    /// <summary>Подпись статуса файла и класс значка (<c>badge-*</c>).</summary>
    public static (string Label, string Css) Status(string status) => status switch
    {
        "indexed" => ("Готов", "badge-active"),
        "working" => ("Индексируется", "badge-running"),
        "queued" => ("В очереди", "badge-running"),
        "error" => ("Ошибка", "badge-failed"),
        "unsupported" => ("Не поддерживается", "badge-differs"),
        _ => ("Ждёт индексации", ""),
    };

    public static string Kind(string kind) => kind switch
    {
        "text" => "Текст",
        "table" => "Таблица",
        "figure" => "Рисунок",
        "code" => "Код",
        "page" => "Страница",
        "pdf" => "PDF",
        "document" => "Документ",
        "image" => "Изображение",
        "drawing" => "Чертёж",
        "other" => "Файл",
        _ => kind,
    };

    /// <summary>«Эмбеддинги 3/10»: этап индексации по коду сервиса (<c>embedding 3/10</c>).</summary>
    public static string Stage(string stage)
    {
        var m = StageCode().Match(stage ?? "");
        if (!m.Success)
            return stage ?? "";
        var progress = m.Groups[2].Success ? $" {m.Groups[2].Value} из {m.Groups[3].Value}" : "";
        return m.Groups[1].Value switch
        {
            "queued" => "В очереди",
            "reading" => "Чтение файла",
            "embedding" => "Эмбеддинги" + progress,
            "describing" => "Описание рисунков" + progress,
            _ => stage ?? "",
        };
    }

    /// <summary>Примечание к файлу: по коду - русская фраза, неизвестный код - английский текст сервиса.</summary>
    public static string Warning(RagWarning warning)
    {
        string Arg(string name) => warning.Args.TryGetValue(name, out var v) ? v : "";
        return warning.Code switch
        {
            "simple_pdf" => "PDF прочитан только по текстовому слою: без разбора вёрстки, таблиц и распознавания.",
            "docling_failed" => $"Полный разбор не удался ({Arg("e")}), использован текстовый слой.",
            "legacy_converted" => $"Старый формат {Arg("ext")} сначала преобразован через LibreOffice.",
            "ocr_failed" => $"Распознавание текста не удалось: {Arg("e")}",
            "ocr_missing" => "Распознавание текста недоступно.",
            "dxf_no_text" => "В чертеже не найден текст.",
            "dxf_big" => $"В «{Arg("sheet")}» {Arg("n")} объектов: картинка не строилась.",
            "dxf_render_failed" => $"Чертёж не удалось нарисовать картинкой: {Arg("e")}",
            "poor_pages_no_vision" => $"На {Arg("n")} стр. нет читаемого текста (скан или чертёж). Подключите модель зрения в EzRag.",
            "poor_pages_capped" => $"Обработаны только первые 200 из {Arg("n")} нечитаемых страниц.",
            "page_render_failed" => $"Страницу {Arg("p")} не удалось отрисовать: {Arg("e")}",
            "figures_not_described" => $"{Arg("n")} рис. не описаны: модель зрения не подключена.",
            "ocr_supplemented" => "Разбор вёрстки нашёл на картинке мало текста: добавлен текст, прочитанный обычным Tesseract.",
            "tesseract_fallback" => "Текст прочитан обычным Tesseract, без разбора вёрстки.",
            "tesseract_pages" => $"{Arg("n")} стр. без текстового слоя прочитаны обычным Tesseract.",
            "tiff_pages" => $"Многостраничный TIFF: {Arg("n")} стр. прочитаны как скан.",
            "tiff_truncated" => $"Прочитаны только первые {Arg("n")} из {Arg("total")} страниц.",
            "vision_problem" => $"Проблема модели зрения: {Arg("msg")}",
            "no_embeddings" => "Поиск по смыслу выключен: модель эмбеддингов не задана (поиск по словам работает).",
            _ => warning.Text,
        };
    }

    /// <summary>Типичные ошибки индексации по-русски; остальные - как прислал сервис.</summary>
    public static string Error(string error)
    {
        if (string.IsNullOrEmpty(error)) return "";
        bool Starts(string text) => error.StartsWith(text, StringComparison.OrdinalIgnoreCase);
        if (Starts("The file is empty")) return "Файл пустой.";
        if (Starts("The file name is empty")) return "У файла нет имени.";
        if (Starts("Binary file")) return "Двоичный файл: текста в нём нет.";
        if (Starts("File is too large to read as text")) return "Файл слишком велик, чтобы читать его как текст.";
        if (Starts("Unsupported file type")) return "Этот тип файлов не поддерживается.";
        if (Starts("This format is read by the Docling service") || Starts("Docling is not configured"))
            return "Этот формат читает сервис Docling, а он не подключён к EzRag (переменная EZRAG_DOCLING_URL).";
        if (Starts("Docling is not reachable")) return "Сервис Docling недоступен: " + error[(error.IndexOf(':') + 1)..].Trim();
        if (Starts("LibreOffice is needed")) return "Для этого формата нужен LibreOffice (в Docker-образе EzRag он есть).";
        if (Starts("Tesseract is not installed")) return "Tesseract не установлен: сканы и картинки не распознать.";
        if (Starts("Nothing could be read from the drawing")) return "Из чертежа ничего не удалось прочитать.";
        if (Starts("The PDF has no pages")) return "В PDF нет страниц.";
        if (Starts("No readable text"))
            return "Читаемого текста нет. Похоже на скан или картинку: подключите модель зрения в EzRag или установите распознавание текста (Tesseract).";
        if (Starts("No text, tables or pictures")) return "В файле не нашлось ни текста, ни таблиц, ни рисунков.";
        if (LargerThan().Match(error) is { Success: true } large) return $"Файл больше {large.Groups[1].Value} МБ: EzRag такой не принимает.";
        return error;
    }

    /// <summary>Откуда найден фрагмент: <c>keywords</c> - по словам, <c>meaning</c> - по смыслу.</summary>
    public static string MatchedBy(string source) => source switch
    {
        "keywords" => "по словам",
        "meaning" => "по смыслу",
        _ => source,
    };

    /// <summary>«12 МБ»: размер файла для таблицы.</summary>
    public static string Size(long bytes)
    {
        var ci = CultureInfo.GetCultureInfo("ru-RU");
        return bytes switch
        {
            < 1024 => $"{bytes} Б",
            < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", ci) + " КБ",
            < 1024L * 1024 * 1024 => (bytes / 1048576.0).ToString("0.#", ci) + " МБ",
            _ => (bytes / 1073741824.0).ToString("0.##", ci) + " ГБ",
        };
    }

    /// <summary>«стр. 3» или «стр. 3-5»; пусто, если страниц у фрагмента нет.</summary>
    public static string Pages(int? from, int? to) =>
        from is > 0 ? (to is { } t && t != from ? $"стр. {from}-{t}" : $"стр. {from}") : "";

    /// <summary>Время из секунд Unix (так отдаёт EzRag).</summary>
    public static string Time(double? unixSeconds) =>
        unixSeconds is > 0
            ? DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds.Value).ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)
            : "";

    /// <summary>«1 файл, 2 файла, 5 файлов».</summary>
    /// <summary>Имена файлов для предупреждения: « (a, b, c и ещё 2)», пустая строка, если имён нет.</summary>
    public static string NameList(IReadOnlyList<string> names, int total, int show = 3)
    {
        if (names.Count == 0) return "";
        var shown = string.Join(", ", names.Take(show));
        var more = total - Math.Min(show, names.Count);
        return more > 0 ? $" ({shown} и ещё {more})" : $" ({shown})";
    }

    public static string Plural(long n, string one, string few, string many)
    {
        var mod100 = n % 100;
        var mod10 = n % 10;
        var word = mod100 is >= 11 and <= 14 ? many : mod10 == 1 ? one : mod10 is >= 2 and <= 4 ? few : many;
        return $"{n} {word}";
    }

    [GeneratedRegex(@"^The file is larger than (\d+) MB")]
    private static partial Regex LargerThan();

    [GeneratedRegex(@"^(\w+)(?: (\d+)/(\d+))?$")]
    private static partial Regex StageCode();
}
