using System.Security.Cryptography;
using AbpAi;
using AbpDocuments.Reading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.BlobStoring;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Uow;

namespace AbpDocuments;

/// <summary>A document as people see it in a list.</summary>
public sealed record DocumentInfo(
    Guid Id,
    Guid? ScopeId,
    string Name,
    string Kind,
    string ContentType,
    long Size,
    string DataClass,
    string Status,
    string? Problem,
    DateTime? RetryAt,
    int Pages,
    int Passages,
    int PagesFromImages,
    int Figures,
    Guid? AddedBy,
    DateTime AddedAt,
    DateTime? ReadAt,
    string Source,
    string? OwnerKind,
    string? OwnerId,
    bool Hidden)
{
    internal static DocumentInfo Of(Document d) => new(d.Id, d.ScopeId, d.Name, d.Kind, DocumentKinds.Named(d.Kind)?.ContentType ?? "application/octet-stream",
        d.Size, d.DataClass, d.Status, d.Problem, d.RetryAt, d.Pages, d.Passages, d.PagesFromImages, d.Figures, d.AddedBy, d.AddedAt, d.ReadAt, d.Source,
        d.OwnerKind, d.OwnerId, d.Hidden);
}

/// <summary>Which documents to list: a scope's (or every one the caller may read), their names' words, a status.</summary>
public sealed record DocumentsQuery
{
    /// <summary>One scope's documents; with <see cref="AllScopes"/> false, null is the site's own.</summary>
    public Guid? ScopeId { get; init; }

    /// <summary>Every document the caller may read, whatever its scope.</summary>
    public bool AllScopes { get; init; }

    /// <summary>Words of the name.</summary>
    public string? Search { get; init; }

    /// <summary>Only documents in this status.</summary>
    public string? Status { get; init; }

    public int Skip { get; init; }

    public int Take { get; init; } = 50;
}

/// <summary>A page of documents and how many there are in all.</summary>
public sealed record DocumentsList(IReadOnlyList<DocumentInfo> Items, int Total);

/// <summary>
/// A page's text as read, its size as it's shown (a PDF page's, in points), where each of its passages is (what an
/// answer cites: its range of the text and its boxes on the page) and its figures.
/// </summary>
public sealed record DocumentPageText(int Number, string Text, bool FromImage, float? Width, float? Height, IReadOnlyList<DocumentPassagePlace> Passages,
    IReadOnlyList<DocumentFigureInfo> Figures);

/// <summary>Where a passage is: its range of the page's text (null for a figure's), its boxes on a PDF page, and the figure it describes.</summary>
public sealed record DocumentPassagePlace(Guid Id, int Ordinal, int? Start, int? Length, IReadOnlyList<DocumentBox> Boxes, Guid? FigureId);

/// <summary>
/// A figure as people see it: its page and number, its label, its box on a PDF page (null for Word's), the document's
/// caption, and what a model said of it (its kind, what it shows, the text inside), which model and when; or why not.
/// </summary>
public sealed record DocumentFigureInfo(Guid Id, int Page, int Number, string Label, DocumentBox? Box, string? Caption, string ContentType,
    string? Kind, string? Description, string? TextInside, string? DescribedBy, DateTime? DescribedAt, string? Problem)
{
    internal static DocumentFigureInfo Of(DocumentFigure f) => new(f.Id, f.Page, f.Number, f.Label, DocumentBox.One(f.Box), f.Caption, f.ContentType,
        f.Kind, f.Description, f.TextInside, f.DescribedBy, f.DescribedAt, f.Problem);
}

/// <summary>A figure's image to send.</summary>
public sealed record DocumentFigureImage(byte[] Bytes, string ContentType, string Name);

/// <summary>
/// Where a note is: its page, and within it a range of the page's text (with the boxes it covers on a PDF page) or a
/// figure, with the words it's about.
/// </summary>
public sealed record DocumentNoteAnchor(int Page, int? Start = null, int? Length = null, IReadOnlyList<DocumentBox>? Boxes = null, Guid? FigureId = null,
    string? Quote = null);

/// <summary>A note as its readers see it: its anchor, its words, who wrote it and when, and whether the reader may change it.</summary>
public sealed record DocumentNoteInfo(Guid Id, Guid DocumentId, int Page, int? Start, int? Length, IReadOnlyList<DocumentBox> Boxes, Guid? FigureId,
    string? Quote, string Text, Guid? AuthorId, string? AuthorName, DateTime CreatedAt, DateTime? EditedAt, bool MayChange);

/// <summary>A document's notes (of a page, or all), oldest first, and whether the reader may add one.</summary>
public sealed record DocumentNotes(IReadOnlyList<DocumentNoteInfo> Items, bool MayNote);

/// <summary>A document's pages from <c>From</c> to <c>To</c>, of all it has.</summary>
public sealed record DocumentPages(DocumentInfo Document, int From, int To, IReadOnlyList<DocumentPageText> Pages);

/// <summary>A file to send: its bytes, true type and name.</summary>
public sealed record DocumentFile(byte[] Bytes, string ContentType, string Name, DocumentKind Kind);

/// <summary>A change to a document: its name, its data class, or both.</summary>
public sealed record DocumentChange(string? Name = null, string? DataClass = null);

/// <summary>A host's own file to read in place: its source and key, its version, where it belongs and what it is.</summary>
public sealed record SourceDocument(string Source, string Key, string? Version, Guid? ScopeId, string Name, string? DataClass = null)
{
    public string? OwnerKind { get; init; }

    public string? OwnerId { get; init; }

    public Guid? AddedBy { get; init; }
}

/// <summary>What the library takes: the kinds, the limits and the classes, for an upload's form.</summary>
public sealed record DocumentsSettings(long MaxBytes, int MaxPages, IReadOnlyList<string> Kinds, IReadOnlyList<string> Extensions,
    IReadOnlyList<string> DataClasses, string DefaultDataClass);

/// <summary>Where uploads are kept: AbpCluster.Storage's store <c>documents</c>, under each document's id.</summary>
[BlobContainerName(Name)]
public sealed class DocumentsStore
{
    public const string Name = "documents";

    public static string BlobOf(Guid id) => id.ToString("N");
}

/// <summary>
/// Documents for people and for the host: adding a file (checked by its bytes), listing what someone may read, a
/// document's pages, figures and file, changing its name or class, reading it again, deleting it, people's notes on it;
/// and for the host, its own files
/// read in place, hiding them, and forgetting a scope or an account. Every call for a person names the account it acts
/// for and goes through the host's rights and filter.
/// </summary>
public class DocumentsService(
    DocumentsDb documentsDb,
    IDocumentsRights rights,
    IDocumentsFilter filter,
    IDocumentsEvents events,
    IDocumentsPeople people,
    IBlobContainer<DocumentsStore> blobs,
    IEnumerable<IDocumentSource> sources,
    DocumentsSignal signal,
    AiDataRules dataRules,
    IUnitOfWorkManager units,
    IOptions<DocumentsOptions> options) : ITransientDependency
{
    private DocumentsOptions O => options.Value;

    // ---- What the library takes.

    /// <summary>The classes a document may have, lowest to highest: the options', else the site's without aggregates and rows.</summary>
    public IReadOnlyList<string> DataClasses => O.DataClasses is { Count: > 0 } own
        ? own
        : [.. dataRules.Classes.Where(c => c is not (AiDataClasses.Aggregates or AiDataClasses.Rows))];

    public DocumentsSettings Settings() => new(O.MaxBytes, O.MaxPages, [.. DocumentKinds.All.Select(k => k.Name)], DocumentKinds.Extensions, DataClasses,
        ClassOf(null));

    /// <summary>A class as the site names it; the default for none; refused when it isn't one a document may have.</summary>
    public string ClassOf(string? dataClass)
    {
        string wanted = string.IsNullOrWhiteSpace(dataClass) ? O.DefaultDataClass : dataClass.Trim();
        return DataClasses.FirstOrDefault(c => string.Equals(c, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new UserFriendlyException($"\"{wanted}\" isn't a class a document may have ({string.Join(", ", DataClasses)}).", DocumentsErrorCodes.Invalid);
    }

    private bool Below(string cls, string than)
    {
        List<string> order = [.. DataClasses];
        return order.IndexOf(cls) < order.IndexOf(than);
    }

    // ---- For people.

    /// <summary>Adds an uploaded file to a scope's library, once it's known by its bytes and within the limits. It's read in the background.</summary>
    public async Task<DocumentInfo> AddAsync(Guid accountId, Guid? scopeId, string fileName, string? dataClass, Stream content, CancellationToken cancellationToken)
    {
        if (!await InUnitAsync(() => rights.MayAddAsync(accountId, scopeId, cancellationToken)))
        {
            throw new UserFriendlyException("You may not add documents here.", DocumentsErrorCodes.Forbidden);
        }

        string cls = ClassOf(dataClass);
        // An adder files a document at the default class or a stricter one; a less strict class (its text going to more
        // models) is the scope's managers' to give.
        if (Below(cls, ClassOf(null)) && !await InUnitAsync(() => rights.MayManageAsync(accountId, scopeId, cancellationToken)))
        {
            throw new UserFriendlyException($"Only those who manage this place may file a document as {cls}: choose {ClassOf(null)} or stricter.",
                DocumentsErrorCodes.Forbidden);
        }

        byte[] bytes = await ReadAllAsync(content, O.MaxBytes, cancellationToken);
        if (bytes.Length == 0)
        {
            throw new UserFriendlyException("The file is empty.", DocumentsErrorCodes.Unsupported);
        }

        DocumentKind kind = DocumentKinds.Sniff(bytes, fileName)
            ?? throw new UserFriendlyException("A document is a PDF, a Word file (.docx), text or Markdown, or a PNG, JPEG or WebP picture.", DocumentsErrorCodes.Unsupported);
        Guid id = Guid.NewGuid();
        Document document = new(id, DocumentSources.Library, DocumentsStore.BlobOf(id), scopeId, NameOf(fileName, kind), kind.Name, cls)
        {
            Size = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            AddedBy = accountId,
        };
        await blobs.SaveAsync(DocumentsStore.BlobOf(id), bytes, overrideExisting: true, cancellationToken);
        try
        {
            await documentsDb.RunAsync(async db =>
            {
                db.Documents.Add(document);
                await db.SaveChangesAsync(cancellationToken);
            }, cancellationToken: cancellationToken);
        }
        catch
        {
            await blobs.DeleteAsync(DocumentsStore.BlobOf(id), CancellationToken.None);
            throw;
        }

        await events.OnAsync(new DocumentEvent(DocumentActions.Added, id, scopeId, document.Name, accountId), cancellationToken);
        signal.Notify();
        return DocumentInfo.Of(document);
    }

    /// <summary>The documents the account may read: one scope's, or all, newest first.</summary>
    public async Task<DocumentsList> ListAsync(Guid accountId, DocumentsQuery query, CancellationToken cancellationToken)
    {
        int take = Math.Clamp(query.Take, 1, 200);
        int skip = Math.Max(0, query.Skip);
        return await documentsDb.RunAsync(async db =>
        {
            IQueryable<Document> docs = await ReadableAsync(db, accountId, cancellationToken);
            if (!query.AllScopes)
            {
                docs = query.ScopeId is { } scope ? docs.Where(d => d.ScopeId == scope) : docs.Where(d => d.ScopeId == null);
            }

            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                foreach (string word in query.Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5))
                {
                    string like = "%" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                    docs = docs.Where(d => EF.Functions.ILike(d.Name, like, "\\"));
                }
            }

            if (!string.IsNullOrWhiteSpace(query.Status))
            {
                docs = docs.Where(d => d.Status == query.Status);
            }

            int total = await docs.CountAsync(cancellationToken);
            List<Document> page = await docs.OrderByDescending(d => d.AddedAt).ThenBy(d => d.Id).Skip(skip).Take(take).AsNoTracking().ToListAsync(cancellationToken);
            return new DocumentsList([.. page.Select(DocumentInfo.Of)], total);
        }, cancellationToken: cancellationToken);
    }

    /// <summary>A document the account may read; null when there's none (or they may not read it).</summary>
    public Task<DocumentInfo?> GetAsync(Guid accountId, Guid id, CancellationToken cancellationToken) =>
        documentsDb.RunAsync(async db => await FindReadableAsync(db, accountId, id, cancellationToken) is { } d ? DocumentInfo.Of(d) : null,
            cancellationToken: cancellationToken);

    /// <summary>
    /// A document's pages' text, <paramref name="from"/> to <paramref name="to"/> (each kept within its pages, 20 at
    /// most); null when the account may not read it.
    /// </summary>
    public Task<DocumentPages?> PagesAsync(Guid accountId, Guid id, int from, int to, CancellationToken cancellationToken) =>
        documentsDb.RunAsync<DocumentPages?>(async db =>
        {
            if (await FindReadableAsync(db, accountId, id, cancellationToken) is not { } d)
            {
                return null;
            }

            int last = Math.Max(1, d.Pages);
            int first = Math.Clamp(from, 1, last);
            int end = Math.Clamp(to < first ? first : to, first, Math.Min(last, first + DocumentsLimits.MaxPagesAtOnce - 1));
            List<DocumentPage> rows = await db.DocumentPages.AsNoTracking()
                .Where(p => p.DocumentId == id && p.Number >= first && p.Number <= end)
                .OrderBy(p => p.Number)
                .ToListAsync(cancellationToken);
            ILookup<int, DocumentPassagePlace> places = (await db.DocumentPassages.AsNoTracking()
                    .Where(p => p.DocumentId == id && p.Page >= first && p.Page <= end)
                    .OrderBy(p => p.Ordinal)
                    .Select(p => new { p.Page, p.Id, p.Ordinal, p.Start, p.Length, p.Boxes, p.FigureId })
                    .ToListAsync(cancellationToken))
                .ToLookup(p => p.Page, p => new DocumentPassagePlace(p.Id, p.Ordinal, p.Start, p.Length, DocumentBox.Of(p.Boxes), p.FigureId));
            ILookup<int, DocumentFigureInfo> figures = (await db.DocumentFigures.AsNoTracking()
                    .Where(f => f.DocumentId == id && f.Page >= first && f.Page <= end)
                    .OrderBy(f => f.Number)
                    .ToListAsync(cancellationToken))
                .ToLookup(f => f.Page, DocumentFigureInfo.Of);
            List<DocumentPageText> pages = [.. rows.Select(p => new DocumentPageText(p.Number, p.Text, p.FromImage, p.Width, p.Height,
                [.. places[p.Number]], [.. figures[p.Number]]))];
            return new DocumentPages(DocumentInfo.Of(d), first, end, pages);
        }, cancellationToken: cancellationToken);

    /// <summary>A document's file, its type by its bytes; null when the account may not read it, or it's gone.</summary>
    public async Task<DocumentFile?> FileAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        Document? d = await documentsDb.RunAsync(db => FindReadableAsync(db, accountId, id, cancellationToken), cancellationToken: cancellationToken);
        if (d is null || await BytesAsync(d, cancellationToken) is not { } read)
        {
            return null;
        }

        DocumentKind? kind = DocumentKinds.Sniff(read.Bytes, d.Name);
        return kind is null ? null : new DocumentFile(read.Bytes, kind.ContentType, d.Name, kind);
    }

    /// <summary>A figure's image, of a document the account may read; null when there's none, or it's gone.</summary>
    public async Task<DocumentFigureImage?> FigureImageAsync(Guid accountId, Guid id, Guid figureId, CancellationToken cancellationToken)
    {
        DocumentFigure? figure = await documentsDb.RunAsync(async db => await FindReadableAsync(db, accountId, id, cancellationToken) is null
            ? null
            : await db.DocumentFigures.AsNoTracking().FirstOrDefaultAsync(f => f.DocumentId == id && f.Id == figureId, cancellationToken),
            cancellationToken: cancellationToken);
        if (figure is null || await blobs.GetAllBytesOrNullAsync(DocumentFigure.BlobOf(id, figureId), cancellationToken) is not { } bytes)
        {
            return null;
        }

        string extension = figure.ContentType switch { "image/jpeg" => "jpg", "image/gif" => "gif", "image/webp" => "webp", _ => "png" };
        return new DocumentFigureImage(bytes, figure.ContentType, $"{figure.Label}.{extension}");
    }

    // ---- Notes.

    /// <summary>A document's notes, of one page or all, oldest first; null when the account may not read the document.</summary>
    public async Task<DocumentNotes?> NotesAsync(Guid accountId, Guid id, int? page, CancellationToken cancellationToken)
    {
        (Document? d, List<DocumentNote> notes) = await documentsDb.RunAsync(async db =>
        {
            Document? found = await FindReadableAsync(db, accountId, id, cancellationToken);
            return found is null ? (null, new List<DocumentNote>())
                : (found, await db.DocumentNotes.AsNoTracking().Where(n => n.DocumentId == id && (page == null || n.Page == page))
                    .OrderBy(n => n.Page).ThenBy(n => n.CreatedAt).ThenBy(n => n.Id).ToListAsync(cancellationToken));
        }, cancellationToken: cancellationToken);
        if (d is null)
        {
            return null;
        }

        bool manages = await InUnitAsync(() => rights.MayManageAsync(accountId, d.ScopeId, cancellationToken));
        bool mayNote = await InUnitAsync(() => rights.MayNoteAsync(accountId, d.ScopeId, cancellationToken));
        IReadOnlyDictionary<Guid, string> names = await NamesAsync(notes.Select(n => n.AuthorId), cancellationToken);
        return new DocumentNotes([.. notes.Select(n => NoteInfo(n, names, manages || (n.AuthorId == accountId && mayNote)))], mayNote);
    }

    /// <summary>Adds a note to a document the account may read and note, anchored to its page, a range of its text or a figure.</summary>
    public async Task<DocumentNoteInfo> AddNoteAsync(Guid accountId, Guid id, DocumentNoteAnchor anchor, string text, CancellationToken cancellationToken)
    {
        string words = NoteText(text);
        Document d = await documentsDb.RunAsync(db => FindReadableAsync(db, accountId, id, cancellationToken), cancellationToken: cancellationToken)
            ?? throw new UserFriendlyException("There's no such document.", DocumentsErrorCodes.NotFound);
        if (!await InUnitAsync(() => rights.MayNoteAsync(accountId, d.ScopeId, cancellationToken)))
        {
            throw new UserFriendlyException("You may not add notes to this document.", DocumentsErrorCodes.Forbidden);
        }

        DocumentNote note = await documentsDb.RunAsync(async db =>
        {
            DocumentNote made = await AnchoredAsync(db, d, anchor, words, accountId, cancellationToken);
            db.DocumentNotes.Add(made);
            await db.SaveChangesAsync(cancellationToken);
            return made;
        }, cancellationToken: cancellationToken);
        await events.OnAsync(new DocumentEvent(DocumentActions.Noted, id, d.ScopeId, d.Name, accountId) { NoteId = note.Id }, cancellationToken);
        return NoteInfo(note, await NamesAsync([accountId], cancellationToken), true);
    }

    /// <summary>Changes a note's words: its author (who may still note) or the scope's managers.</summary>
    public async Task<DocumentNoteInfo> EditNoteAsync(Guid accountId, Guid id, Guid noteId, string text, CancellationToken cancellationToken)
    {
        string words = NoteText(text);
        Document d = await ChangeableNoteAsync(accountId, id, noteId, cancellationToken);
        DocumentNote saved = await documentsDb.RunAsync(async db =>
        {
            DocumentNote row = await db.DocumentNotes.FirstAsync(n => n.Id == noteId, cancellationToken);
            row.Text = words;
            row.EditedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return row;
        }, cancellationToken: cancellationToken);
        await events.OnAsync(new DocumentEvent(DocumentActions.NoteChanged, id, d.ScopeId, d.Name, accountId) { NoteId = noteId }, cancellationToken);
        return NoteInfo(saved, await NamesAsync([saved.AuthorId], cancellationToken), true);
    }

    /// <summary>Deletes a note: its author (who may still note) or the scope's managers.</summary>
    public async Task DeleteNoteAsync(Guid accountId, Guid id, Guid noteId, CancellationToken cancellationToken)
    {
        Document d = await ChangeableNoteAsync(accountId, id, noteId, cancellationToken);
        await documentsDb.RunAsync(db => db.DocumentNotes.Where(n => n.Id == noteId).ExecuteDeleteAsync(cancellationToken), cancellationToken: cancellationToken);
        await events.OnAsync(new DocumentEvent(DocumentActions.NoteDeleted, id, d.ScopeId, d.Name, accountId) { NoteId = noteId }, cancellationToken);
    }

    /// <summary>The note's document, when the account may change the note: its author who may still note, or the scope's managers.</summary>
    private async Task<Document> ChangeableNoteAsync(Guid accountId, Guid id, Guid noteId, CancellationToken ct)
    {
        (Document? d, DocumentNote? note) = await documentsDb.RunAsync(async db =>
        {
            Document? found = await FindReadableAsync(db, accountId, id, ct);
            return found is null ? (null, null) : (found, await db.DocumentNotes.AsNoTracking().FirstOrDefaultAsync(n => n.Id == noteId && n.DocumentId == id, ct));
        }, cancellationToken: ct);
        if (d is null || note is null)
        {
            throw new UserFriendlyException("There's no such note.", DocumentsErrorCodes.NotFound);
        }

        bool mine = note.AuthorId == accountId && await InUnitAsync(() => rights.MayNoteAsync(accountId, d.ScopeId, ct));
        if (!mine && !await InUnitAsync(() => rights.MayManageAsync(accountId, d.ScopeId, ct)))
        {
            throw new UserFriendlyException("Only its author or those who manage this place may change this note.", DocumentsErrorCodes.Forbidden);
        }

        return d;
    }

    /// <summary>A note anchored where it says, its anchor checked against the document: its page, its range within the page's text, its figure on that page.</summary>
    private static async Task<DocumentNote> AnchoredAsync(IDocumentsDbContext db, Document d, DocumentNoteAnchor anchor, string text, Guid author, CancellationToken ct)
    {
        int page = anchor.Page;
        string? pageText = await db.DocumentPages.AsNoTracking().Where(p => p.DocumentId == d.Id && p.Number == page).Select(p => p.Text).FirstOrDefaultAsync(ct);
        if (pageText is null)
        {
            throw new UserFriendlyException($"The document has no page {page}.", DocumentsErrorCodes.Invalid);
        }

        DocumentNote note = new(Guid.NewGuid(), d.Id, page, text, author);
        if (anchor.FigureId is { } figure)
        {
            if (!await db.DocumentFigures.AnyAsync(f => f.Id == figure && f.DocumentId == d.Id && f.Page == page, ct))
            {
                throw new UserFriendlyException("The document has no such figure on that page.", DocumentsErrorCodes.Invalid);
            }

            note.FigureId = figure;
        }

        if (anchor.Start is { } start && anchor.Length is { } length)
        {
            if (start < 0 || start > pageText.Length || length <= 0 || length > pageText.Length - start)
            {
                throw new UserFriendlyException("The note's words aren't within the page's text.", DocumentsErrorCodes.Invalid);
            }

            note.Start = start;
            note.Length = length;
        }

        note.Boxes = DocumentBox.Flat(anchor.Boxes);
        string? quote = anchor.Quote?.Trim() is { Length: > 0 } q ? q
            : note.Start is { } s && note.Length is { } l ? pageText.Substring(s, l) : null;
        note.Quote = quote is null ? null : quote.Length <= DocumentsLimits.QuoteLength ? quote : quote[..DocumentsLimits.QuoteLength];
        return note;
    }

    private static string NoteText(string? text)
    {
        string words = (text ?? "").Trim();
        if (words.Length == 0)
        {
            throw new UserFriendlyException("Write the note.", DocumentsErrorCodes.Invalid);
        }

        return words.Length <= DocumentsLimits.NoteLength
            ? words
            : throw new UserFriendlyException($"A note is at most {DocumentsLimits.NoteLength:N0} characters.", DocumentsErrorCodes.Invalid);
    }

    private static DocumentNoteInfo NoteInfo(DocumentNote n, IReadOnlyDictionary<Guid, string> names, bool mayChange) =>
        new(n.Id, n.DocumentId, n.Page, n.Start, n.Length, DocumentBox.Of(n.Boxes), n.FigureId, n.Quote, n.Text, n.AuthorId,
            n.AuthorId is { } a && names.TryGetValue(a, out string? name) ? name : null, n.CreatedAt, n.EditedAt, mayChange);

    private async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IEnumerable<Guid?> ids, CancellationToken ct)
    {
        Guid[] wanted = [.. ids.OfType<Guid>().Distinct()];
        return wanted.Length == 0 ? new Dictionary<Guid, string>() : await InUnitAsync(() => people.NamesAsync(wanted, ct));
    }

    /// <summary>Renames a document or changes its class; a new class embeds its passages again, through a model allowed it.</summary>
    public async Task<DocumentInfo> UpdateAsync(Guid accountId, Guid id, DocumentChange change, CancellationToken cancellationToken)
    {
        Document d = await ManagedAsync(accountId, id, allowAdder: false, cancellationToken);
        string? name = change.Name is { } n ? NameOf(n, null) : null;
        string? cls = change.DataClass is { } c ? ClassOf(c) : null;
        Dictionary<string, string?> changes = [];
        Document saved = await documentsDb.RunAsync(async db =>
        {
            Document row = await db.Documents.FirstAsync(x => x.Id == id, cancellationToken);
            if (name is not null && name != row.Name)
            {
                changes["name"] = name;
                row.Name = name;
            }

            if (cls is not null && cls != row.DataClass)
            {
                changes["dataClass"] = cls;
                row.DataClass = cls;
                if (row.Status is DocumentStatuses.Ready)
                {
                    row.Status = DocumentStatuses.Queued;
                    row.Work = DocumentWork.Embed;
                }
            }

            row.Stamp = Guid.NewGuid();
            await db.SaveChangesAsync(cancellationToken);
            return row;
        }, cancellationToken: cancellationToken);
        if (changes.Count > 0)
        {
            await events.OnAsync(new DocumentEvent(DocumentActions.Changed, id, d.ScopeId, saved.Name, accountId) { Changes = changes }, cancellationToken);
            signal.Notify();
        }

        return DocumentInfo.Of(saved);
    }

    /// <summary>Reads a document again from its file: after a failure, or to take a better model's reading.</summary>
    public async Task<DocumentInfo> ReindexAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        Document d = await ManagedAsync(accountId, id, allowAdder: false, cancellationToken);
        Document saved = await RequeueAsync(id, DocumentWork.Read, cancellationToken);
        await events.OnAsync(new DocumentEvent(DocumentActions.Reindexed, id, d.ScopeId, d.Name, accountId), cancellationToken);
        signal.Notify();
        return DocumentInfo.Of(saved);
    }

    /// <summary>Deletes a document: its passages and pages with it, then its file. The scope's managers may, and whoever added it.</summary>
    public async Task DeleteAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        Document d = await ManagedAsync(accountId, id, allowAdder: true, cancellationToken);
        await RemoveAsync([d], cancellationToken);
        await events.OnAsync(new DocumentEvent(DocumentActions.Deleted, id, d.ScopeId, d.Name, accountId), cancellationToken);
    }

    // ---- For the host.

    /// <summary>
    /// Names one of the host's own files to be read in place, or brings it up to date: a new version is read again and
    /// its passages replace the old; a new name, scope, owner or class is kept as is. Unchecked: the host decides.
    /// </summary>
    public async Task<DocumentInfo> PutFromSourceAsync(SourceDocument file, CancellationToken cancellationToken)
    {
        if (file.Source == DocumentSources.Library || !sources.Any(s => s.Name == file.Source))
        {
            throw new UserFriendlyException($"There's no document source \"{file.Source}\".", DocumentsErrorCodes.Invalid);
        }

        string cls = ClassOf(file.DataClass);
        string name = NameOf(file.Name, null);
        (Document saved, bool added) = await documentsDb.RunAsync(async db =>
        {
            Document? row = await db.Documents.FirstOrDefaultAsync(d => d.Source == file.Source && d.SourceKey == file.Key, cancellationToken);
            bool isNew = row is null;
            if (row is null)
            {
                row = new Document(Guid.NewGuid(), file.Source, file.Key, file.ScopeId, name, DocumentKinds.Text.Name, cls) { AddedBy = file.AddedBy, SourceVersion = file.Version };
                db.Documents.Add(row);
            }
            else
            {
                bool newVersion = row.SourceVersion != file.Version;
                bool newClass = row.DataClass != cls;
                row.ScopeId = file.ScopeId;
                row.Name = name;
                row.DataClass = cls;
                row.SourceVersion = file.Version;
                if (newVersion)
                {
                    Queue(row, DocumentWork.Read);
                }
                else if (newClass && row.Status == DocumentStatuses.Ready)
                {
                    Queue(row, DocumentWork.Embed);
                }

                row.Stamp = Guid.NewGuid();
            }

            row.OwnerKind = file.OwnerKind;
            row.OwnerId = file.OwnerId;
            await db.SaveChangesAsync(cancellationToken);
            return (row, isNew);
        }, cancellationToken: cancellationToken);
        if (added)
        {
            await events.OnAsync(new DocumentEvent(DocumentActions.Added, saved.Id, saved.ScopeId, saved.Name, file.AddedBy), cancellationToken);
        }

        signal.Notify();
        return DocumentInfo.Of(saved);
    }

    /// <summary>Takes a host's file out of search and lists, or puts it back, its passages kept. False when there's none.</summary>
    public Task<bool> SetHiddenAsync(string source, string key, bool hidden, CancellationToken cancellationToken) =>
        documentsDb.RunAsync(async db => await db.Documents.Where(d => d.Source == source && d.SourceKey == key)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Hidden, hidden).SetProperty(d => d.Stamp, Guid.NewGuid()), cancellationToken) > 0,
            cancellationToken: cancellationToken);

    /// <summary>Forgets a host's file: its passages and pages go. False when there's none.</summary>
    public async Task<bool> RemoveFromSourceAsync(string source, string key, CancellationToken cancellationToken)
    {
        List<Document> found = await documentsDb.RunAsync(db => db.Documents.AsNoTracking().Where(d => d.Source == source && d.SourceKey == key).ToListAsync(cancellationToken),
            cancellationToken: cancellationToken);
        await RemoveAsync(found, cancellationToken);
        return found.Count > 0;
    }

    /// <summary>For a scope the host purged: every document in it, its passages, pages and files. How many went.</summary>
    public async Task<int> ForgetScopeAsync(Guid scopeId, CancellationToken cancellationToken)
    {
        List<Document> found = await documentsDb.RunAsync(db => db.Documents.AsNoTracking().Where(d => d.ScopeId == scopeId).ToListAsync(cancellationToken),
            cancellationToken: cancellationToken);
        await RemoveAsync(found, cancellationToken);
        return found.Count;
    }

    /// <summary>Whether any document or note names the account as the one who added or wrote it (an identity package's "account in use").</summary>
    public Task<bool> NamesAccountAsync(Guid accountId, CancellationToken cancellationToken) =>
        documentsDb.RunAsync(async db => await db.Documents.AnyAsync(d => d.AddedBy == accountId, cancellationToken)
            || await db.DocumentNotes.AnyAsync(n => n.AuthorId == accountId, cancellationToken), cancellationToken: cancellationToken);

    /// <summary>
    /// For erasure: the account's name goes from what it added and the notes it wrote (they stay, by no one). How many
    /// documents and notes.
    /// </summary>
    public Task<int> ForgetAccountAsync(Guid accountId, CancellationToken cancellationToken) =>
        documentsDb.RunAsync(async db => await db.Documents.Where(d => d.AddedBy == accountId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.AddedBy, (Guid?)null), cancellationToken)
            + await db.DocumentNotes.Where(n => n.AuthorId == accountId)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.AuthorId, (Guid?)null), cancellationToken), cancellationToken: cancellationToken);

    // ---- Shared.

    /// <summary>
    /// The documents the account may read, not hidden: the host's scopes for them, then its own filter, as one query a
    /// caller adds to. Nothing is ranked or read outside it.
    /// </summary>
    internal async Task<IQueryable<Document>> ReadableAsync(IDocumentsDbContext db, Guid accountId, CancellationToken ct)
    {
        DocumentsReach reach = await rights.ReadableAsync(accountId, ct);
        IQueryable<Document> docs = db.Documents.Where(d => !d.Hidden);
        if (reach.IsNone)
        {
            return docs.Where(d => false);
        }

        if (!reach.AllScopes)
        {
            Guid[] scopes = [.. reach.Scopes.Distinct()];
            bool site = reach.Site;
            docs = docs.Where(d => (site && d.ScopeId == null) || (d.ScopeId != null && scopes.Contains(d.ScopeId.Value)));
        }
        else if (!reach.Site)
        {
            docs = docs.Where(d => d.ScopeId != null);
        }

        return await filter.FilterAsync(docs, db, accountId, ct);
    }

    private async Task<Document?> FindReadableAsync(IDocumentsDbContext db, Guid accountId, Guid id, CancellationToken ct) =>
        await (await ReadableAsync(db, accountId, ct)).AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);

    /// <summary>A document the account may read and manage (the adder too, when <paramref name="allowAdder"/>); refused otherwise.</summary>
    private async Task<Document> ManagedAsync(Guid accountId, Guid id, bool allowAdder, CancellationToken ct)
    {
        Document d = await documentsDb.RunAsync(db => FindReadableAsync(db, accountId, id, ct), cancellationToken: ct)
            ?? throw new UserFriendlyException("There's no such document.", DocumentsErrorCodes.NotFound);
        if ((allowAdder && d.AddedBy == accountId) || await InUnitAsync(() => rights.MayManageAsync(accountId, d.ScopeId, ct)))
        {
            return d;
        }

        throw new UserFriendlyException("You may not change this document.", DocumentsErrorCodes.Forbidden);
    }

    /// <summary>
    /// A host's seam, inside a unit of work: its rights may read its own tables, and a caller (an API action, an agent's
    /// tool) needn't have one. One already there is joined.
    /// </summary>
    private async Task<T> InUnitAsync<T>(Func<Task<T>> work)
    {
        using IUnitOfWork uow = units.Begin(new AbpUnitOfWorkOptions { IsTransactional = false });
        T result = await work();
        await uow.CompleteAsync();
        return result;
    }

    internal Task<Document> RequeueAsync(Guid id, string work, CancellationToken ct) =>
        documentsDb.RunAsync(async db =>
        {
            Document row = await db.Documents.FirstAsync(d => d.Id == id, ct);
            Queue(row, work);
            row.Stamp = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            return row;
        }, cancellationToken: ct);

    private static void Queue(Document row, string work)
    {
        row.Status = DocumentStatuses.Queued;
        row.Work = work;
        row.Problem = null;
        row.RetryAt = null;
        row.Attempts = 0;
    }

    private async Task RemoveAsync(IReadOnlyCollection<Document> documents, CancellationToken ct)
    {
        if (documents.Count == 0)
        {
            return;
        }

        Guid[] ids = [.. documents.Select(d => d.Id)];
        List<(Guid Document, Guid Figure)> figures = await documentsDb.RunAsync(async db =>
        {
            List<(Guid, Guid)> images = await db.DocumentFigures.Where(f => ids.Contains(f.DocumentId))
                .Select(f => new ValueTuple<Guid, Guid>(f.DocumentId, f.Id)).ToListAsync(ct);
            await db.DocumentNotes.Where(n => ids.Contains(n.DocumentId)).ExecuteDeleteAsync(ct);
            await db.DocumentPassages.Where(p => ids.Contains(p.DocumentId)).ExecuteDeleteAsync(ct);
            await db.DocumentFigures.Where(f => ids.Contains(f.DocumentId)).ExecuteDeleteAsync(ct);
            await db.DocumentPages.Where(p => ids.Contains(p.DocumentId)).ExecuteDeleteAsync(ct);
            await db.Documents.Where(d => ids.Contains(d.Id)).ExecuteDeleteAsync(ct);
            return images;
        }, isTransactional: true, ct);
        foreach (Document d in documents.Where(d => d.Source == DocumentSources.Library))
        {
            await blobs.DeleteAsync(DocumentsStore.BlobOf(d.Id), ct);
        }

        foreach ((Guid document, Guid figure) in figures)
        {
            await blobs.DeleteAsync(DocumentFigure.BlobOf(document, figure), ct);
        }
    }

    /// <summary>A document's bytes, from the library or its host's source, with the version the source gave.</summary>
    internal async Task<(byte[] Bytes, string? Version)?> BytesAsync(Document d, CancellationToken ct)
    {
        if (d.Source == DocumentSources.Library)
        {
            return await blobs.GetAllBytesOrNullAsync(DocumentsStore.BlobOf(d.Id), ct) is { } bytes ? (bytes, null) : null;
        }

        IDocumentSource? source = sources.LastOrDefault(s => s.Name == d.Source);
        if (source is null || await source.OpenAsync(d.SourceKey, ct) is not { } file)
        {
            return null;
        }

        await using (file.Content)
        {
            return (await ReadAllAsync(file.Content, O.MaxBytes, ct), file.Version);
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream content, long max, CancellationToken ct)
    {
        using MemoryStream read = new();
        byte[] buffer = new byte[81920];
        int got;
        while ((got = await content.ReadAsync(buffer, ct)) > 0)
        {
            if (read.Length + got > max)
            {
                throw new UserFriendlyException($"A document is at most {max / (1024 * 1024)} MB.", DocumentsErrorCodes.Unsupported);
            }

            read.Write(buffer, 0, got);
        }

        return read.ToArray();
    }

    /// <summary>A file's name as people see it: no folders or control characters, at most 255 characters, with its kind's extension when it had none.</summary>
    internal static string NameOf(string fileName, DocumentKind? kind)
    {
        string name = new([.. Path.GetFileName((fileName ?? "").Replace('\\', '/')).Where(c => !char.IsControl(c))]);
        name = name.Trim();
        if (name.Length == 0)
        {
            name = "document" + (kind is null ? "" : "." + kind.Extension);
        }
        else if (kind is not null && Path.GetExtension(name).Length == 0)
        {
            name += "." + kind.Extension;
        }

        return name.Length <= DocumentsLimits.NameLength ? name : name[..DocumentsLimits.NameLength];
    }
}
