using ProAdmin.Rag;
using Microsoft.AspNetCore.Mvc;

namespace ProAdmin.Pages.Rag;

/// <summary>Что EzRag проиндексировал из файла: фрагменты в том виде, в каком их находит поиск и читает ассистент.</summary>
public class FileModel(RagClient rag) : AppPageModel
{
    public const int PageSize = 25;

    public bool Configured => rag.IsConfigured;
    public string? ServiceError { get; private set; }
    public RagChunkPage? Chunks { get; private set; }
    public RagFile? Listing => Chunks?.File;
    public int Offset { get; private set; }

    public async Task<IActionResult> OnGetAsync(long id, int? offset, CancellationToken ct)
    {
        ViewData["Section"] = "rag";
        if (!Configured)
            return RedirectToPage("/Rag/Index");
        Offset = Math.Max(0, offset ?? 0);
        try
        {
            Chunks = await rag.GetChunksAsync(id, Offset, PageSize, ct);
        }
        catch (RagServiceException ex)
        {
            ServiceError = ex.Message;
        }
        return Page();
    }
}
