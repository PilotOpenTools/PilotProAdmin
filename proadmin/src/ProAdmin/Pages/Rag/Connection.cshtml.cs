using ProAdmin.Rag;
using Microsoft.AspNetCore.Mvc;

namespace ProAdmin.Pages.Rag;

/// <summary>
/// Подключение к EzRag: адрес для админки, внешний адрес для ИИ-ассистентов и ключ доступа. Сохранённое здесь важнее
/// заданного при установке (<c>App__Rag__*</c>). Менять может только администратор админки (<see cref="ProdAdminOnlyFilter"/>).
/// </summary>
public class ConnectionModel(RagClient rag, RagConnectionStore store) : AppPageModel
{
    [BindProperty] public string? Address { get; set; }
    [BindProperty] public string? PublicUrl { get; set; }

    /// <summary>Ключ не показывается: пустое поле оставляет прежний ключ, пока адрес сервера не менялся.</summary>
    [BindProperty] public string? ApiKey { get; set; }

    public RagConnection? Current => store.Current;

    /// <summary>Подключение, к которому вернёт «Сбросить»: то, что задал установщик.</summary>
    public RagConnection? FromEnvironment => store.FromEnvironment();

    public string? Error { get; private set; }
    public RagStatus? Checked { get; private set; }

    public void OnGet()
    {
        ViewData["Section"] = "rag";
        Address = Current?.Url;
        PublicUrl = Current?.PublicUrl;
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        ViewData["Section"] = "rag";
        if (!RagConnectionStore.TryNormalize(Address, out var url, out var error))
        {
            Error = $"Адрес EzRag: {error}";
            return Page();
        }
        var publicUrl = "";
        if (!string.IsNullOrWhiteSpace(PublicUrl) && !RagConnectionStore.TryNormalize(PublicUrl, out publicUrl, out error))
        {
            Error = $"Внешний адрес: {error}";
            return Page();
        }

        // Прежний ключ остаётся, только если адрес сервера прежний: иначе ключ одного сервера ушёл бы на другой.
        var key = ApiKey?.Trim() ?? "";
        if (key.Length == 0 && Current is { } now && string.Equals(now.Url, url, StringComparison.OrdinalIgnoreCase))
            key = now.ApiKey;
        if (key.Length == 0)
        {
            Error = "Введите ключ доступа EzRag: он есть в журнале сервиса (docker compose logs ezrag) или в переменной EZRAG_TOKEN.";
            return Page();
        }

        var candidate = new RagConnection(url, publicUrl, key, RagSource.Saved);
        try
        {
            Checked = await rag.TestAsync(candidate, ct);
        }
        catch (RagServiceException ex)
        {
            Error = ex.Message + " Подключение не сохранено.";
            return Page();
        }
        store.Save(url, publicUrl, key);
        TempData["Flash"] = $"EzRag подключён (версия {Checked.Version}). Раздел «База знаний» появился в меню.";
        return RedirectToPage("/Rag/Index");
    }

    /// <summary>Убирает сохранённое подключение: остаётся заданное установщиком, а без него раздел «База знаний» пропадает.</summary>
    public IActionResult OnPostReset()
    {
        store.Clear();
        TempData["Flash"] = store.Current is null
            ? "EzRag отключён: раздел «База знаний» убран из меню."
            : "Сохранённое подключение убрано, действует заданное при установке.";
        return RedirectToPage("/Rag/Connection");
    }
}
