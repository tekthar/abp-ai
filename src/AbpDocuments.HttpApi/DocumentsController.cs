using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using AbpCluster.Storage;
using AbpDocuments.Reading;
using Volo.Abp;
using Volo.Abp.AspNetCore.Mvc;
using Volo.Abp.Uow;

namespace AbpDocuments.HttpApi;

/// <summary>A change of a document's name.</summary>
public sealed record RenameDocumentInput(string Name);

/// <summary>A change of a document's class.</summary>
public sealed record ClassifyDocumentInput(string DataClass);

/// <summary>A note to add: where it is (its page, a range of the page's text with its boxes, or a figure), the words it's about, and the note.</summary>
public sealed record AddNoteInput
{
    public int Page { get; init; }

    public int? Start { get; init; }

    public int? Length { get; init; }

    public List<DocumentBox>? Boxes { get; init; }

    public Guid? FigureId { get; init; }

    public string? Quote { get; init; }

    public string Text { get; init; } = "";
}

/// <summary>A note's new words.</summary>
public sealed record EditNoteInput(string Text);

/// <summary>A search, as the API takes it.</summary>
public sealed record SearchDocumentsInput
{
    public string Query { get; init; } = "";

    public List<Guid>? ScopeIds { get; init; }

    public bool IncludeSite { get; init; }

    public List<Guid>? DocumentIds { get; init; }

    public int Take { get; init; } = 8;
}

/// <summary>
/// The documents a caller may read, as the host's rights and filter decide: listing them, adding a file, a document's
/// pages (with where each passage is, and its figures), its file and its figures' images, renaming it, changing its
/// class, reading it again, deleting it, people's notes on it, and searching. A document the caller may not read is one
/// there isn't (404). No transaction is held around a request: the package's work brings its own.
/// </summary>
[Route("")]
[UnitOfWork(IsDisabled = true)]
public class DocumentsController(DocumentsService documents, DocumentsSearch search, IDocumentsCurrentActor actor) : AbpControllerBase
{
    /// <summary>What the library takes: kinds, extensions, the most bytes and pages, the classes and the default one.</summary>
    [HttpGet("settings")]
    public DocumentsSettings Settings() => documents.Settings();

    /// <summary>A scope's documents (<c>scopeId</c>; none: the site's own), or every one the caller may read (<c>all</c>), newest first.</summary>
    [HttpGet]
    public Task<DocumentsList> List([FromQuery] Guid? scopeId, [FromQuery] bool all = false, [FromQuery] string? search = null, [FromQuery] string? status = null,
        [FromQuery] int skip = 0, [FromQuery] int take = 50, CancellationToken ct = default) =>
        documents.ListAsync(actor.Get(), new DocumentsQuery { ScopeId = scopeId, AllScopes = all, Search = search, Status = status, Skip = skip, Take = take }, ct);

    /// <summary>Adds a file to a scope's library (multipart: <c>file</c>, <c>scopeId</c>, <c>dataClass</c>). It's read in the background.</summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(64L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 64L * 1024 * 1024)]
    public async Task<DocumentInfo> Add(IFormFile file, [FromForm] Guid? scopeId, [FromForm] string? dataClass, CancellationToken ct)
    {
        if (file is null)
        {
            throw new UserFriendlyException("Choose a file.", DocumentsErrorCodes.Invalid);
        }

        await using Stream content = file.OpenReadStream();
        return await documents.AddAsync(actor.Get(), scopeId, file.FileName, dataClass, content, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<DocumentInfo> Get(Guid id, CancellationToken ct) =>
        await documents.GetAsync(actor.Get(), id, ct) ?? throw Missing();

    /// <summary>
    /// The text of pages <c>from</c> to <c>to</c> (20 at most), each kept within the document's pages: each with its size
    /// (a PDF page's), where each passage is (its range of the text, its boxes on the page), and its figures.
    /// </summary>
    [HttpGet("{id:guid}/pages")]
    public async Task<DocumentPages> Pages(Guid id, [FromQuery] int from = 1, [FromQuery] int to = 0, CancellationToken ct = default) =>
        await documents.PagesAsync(actor.Get(), id, from, to, ct) ?? throw Missing();

    /// <summary>The file: a PDF or a picture inline (for the viewer), anything else, or with <c>download</c>, as a download.</summary>
    [HttpGet("{id:guid}/file")]
    public async Task<IActionResult> File(Guid id, [FromQuery] bool download = false, CancellationToken ct = default)
    {
        DocumentFile file = await documents.FileAsync(actor.Get(), id, ct) ?? throw Missing();
        bool inline = !download && (file.Kind.Image || file.Kind == DocumentKinds.Pdf);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        if (inline)
        {
            // Shown in the browser's own viewer: the type its bytes say, nothing of the page runs, and it frames only on this site.
            Response.Headers.ContentSecurityPolicy = file.Kind.Image ? "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox" : "default-src 'none'; frame-ancestors 'self'";
            Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = Ascii(file.Name), Inline = true }.ToString()
                + "; filename*=UTF-8''" + Uri.EscapeDataString(file.Name);
            return File(file.Bytes, file.ContentType);
        }

        FileKinds.ServeSafely(Response);
        return File(file.Bytes, file.ContentType, file.Name);
    }

    /// <summary>A figure's image, shown inline as the picture it is; nothing of a page runs in it.</summary>
    [HttpGet("{id:guid}/figures/{figureId:guid}/image")]
    public async Task<IActionResult> FigureImage(Guid id, Guid figureId, CancellationToken ct = default)
    {
        DocumentFigureImage image = await documents.FigureImageAsync(actor.Get(), id, figureId, ct)
            ?? throw new UserFriendlyException("There's no such figure.", DocumentsErrorCodes.NotFound);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = Ascii(image.Name), Inline = true }.ToString()
            + "; filename*=UTF-8''" + Uri.EscapeDataString(image.Name);
        return File(image.Bytes, image.ContentType);
    }

    /// <summary>A document's notes (of a <c>page</c>, or all), oldest first, and whether the caller may add one.</summary>
    [HttpGet("{id:guid}/notes")]
    public async Task<DocumentNotes> Notes(Guid id, [FromQuery] int? page = null, CancellationToken ct = default) =>
        await documents.NotesAsync(actor.Get(), id, page, ct) ?? throw Missing();

    /// <summary>Adds a note on a page, on a range of its text or on a figure.</summary>
    [HttpPost("{id:guid}/notes")]
    public Task<DocumentNoteInfo> AddNote(Guid id, [FromBody] AddNoteInput input, CancellationToken ct) =>
        documents.AddNoteAsync(actor.Get(), id, new DocumentNoteAnchor(input.Page, input.Start, input.Length, input.Boxes, input.FigureId, input.Quote), input.Text, ct);

    /// <summary>Changes a note's words: its author's, or the scope's managers'.</summary>
    [HttpPut("{id:guid}/notes/{noteId:guid}")]
    public Task<DocumentNoteInfo> EditNote(Guid id, Guid noteId, [FromBody] EditNoteInput input, CancellationToken ct) =>
        documents.EditNoteAsync(actor.Get(), id, noteId, input.Text, ct);

    [HttpDelete("{id:guid}/notes/{noteId:guid}")]
    public async Task<NoContentResult> DeleteNote(Guid id, Guid noteId, CancellationToken ct)
    {
        await documents.DeleteNoteAsync(actor.Get(), id, noteId, ct);
        return NoContent();
    }

    /// <summary>Renames a document.</summary>
    [HttpPut("{id:guid}")]
    public Task<DocumentInfo> Rename(Guid id, [FromBody] RenameDocumentInput input, CancellationToken ct) =>
        documents.UpdateAsync(actor.Get(), id, new DocumentChange(Name: input.Name), ct);

    /// <summary>Changes a document's class, which decides which models may receive its text; its passages are embedded again.</summary>
    [HttpPut("{id:guid}/class"), DocumentsSensitive]
    public Task<DocumentInfo> Classify(Guid id, [FromBody] ClassifyDocumentInput input, CancellationToken ct) =>
        documents.UpdateAsync(actor.Get(), id, new DocumentChange(DataClass: input.DataClass), ct);

    /// <summary>Reads a document again from its file.</summary>
    [HttpPost("{id:guid}/reindex")]
    public Task<DocumentInfo> Reindex(Guid id, CancellationToken ct) => documents.ReindexAsync(actor.Get(), id, ct);

    [HttpDelete("{id:guid}")]
    public async Task<NoContentResult> Delete(Guid id, CancellationToken ct)
    {
        await documents.DeleteAsync(actor.Get(), id, ct);
        return NoContent();
    }

    /// <summary>The passages that best answer the words, by meaning and by words, among the documents the caller may read.</summary>
    [HttpPost("search")]
    public Task<SearchResult> Search([FromBody] SearchDocumentsInput input, CancellationToken ct) =>
        search.SearchAsync(actor.Get(), new SearchInput(input.Query)
        {
            ScopeIds = input.ScopeIds, IncludeSite = input.IncludeSite, DocumentIds = input.DocumentIds, Take = input.Take,
        }, ct);

    private static UserFriendlyException Missing() => new("There's no such document.", DocumentsErrorCodes.NotFound);

    private static string Ascii(string name) => new([.. name.Select(c => c is >= ' ' and <= '~' and not '"' ? c : '_')]);
}
