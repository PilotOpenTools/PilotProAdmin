using System.Text;

namespace ProAdmin.Types;

/// <summary>
/// Иконки типов и состояний: в репозитории - base64 байтов, которые Pilot хранит в MType.Icon / MUserState.Icon
/// (обычно SVG, бывает PNG). Здесь - показ в браузере и проверка загруженной с диска иконки.
/// </summary>
public static class TypeIcons
{
    /// <summary>Предел размера иконки: Pilot передаёт метаданные целиком каждому клиенту.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>data: URI для &lt;img&gt;; null - иконки нет или формат не распознан.</summary>
    public static string? DataUri(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
            return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
        return Mime(bytes) is { } mime ? $"data:{mime};base64,{base64}" : null;
    }

    public static string? Mime(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G')
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && bytes[3] == 0)
            return "image/x-icon";
        // Ищем по всему файлу: перед корнем бывают длинные комментарии и DOCTYPE графических редакторов.
        return Encoding.UTF8.GetString(bytes).Contains("<svg", StringComparison.OrdinalIgnoreCase) ? "image/svg+xml" : null;
    }

    /// <summary>Нормализовать иконку из формы: пусто - null; иначе проверить base64, размер и формат.</summary>
    public static string? Normalize(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;
        base64 = base64.Trim();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { throw new TypesFormatException("Иконка повреждена (не base64)."); }
        if (bytes.Length > MaxBytes)
            throw new TypesFormatException($"Иконка больше {MaxBytes / 1024} КБ.");
        if (Mime(bytes) is not ("image/svg+xml" or "image/png"))
            throw new TypesFormatException("Иконка - SVG или PNG.");
        return base64;
    }
}
