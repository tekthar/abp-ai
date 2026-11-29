using System.Security.Cryptography;
using AbpAi;
using AbpDocuments.Reading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.BlobStoring;
using Volo.Abp.DependencyInjection;

namespace AbpDocuments;

/// <summary>Wakes a server's worker at once, after this server took an upload or a change.</summary>
public sealed class DocumentsSignal : ISingletonDependency
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Notify()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already woken.
            }
        }
    }

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _wake.WaitAsync(timeout, ct);
}

/// <summary>
/// Reads one document, under its cluster lock (the worker takes it), in three steps. Reading: its file's pages (a model
/// reads its scanned pages; a picture added on its own is described, its text with it), where each passage is in its
/// page's text and on a PDF page, and its figures, their images kept. Describing: each figure not yet described, by a
/// model that reads images, saved as it's done. Embedding: the passages and a passage for each figure, through AbpAi.
/// A model that's busy or a limit reached leaves it waiting, to go on from where it was; a file that can't be read, or
/// a model that may not have it, ends it failed with the reason. No embedding model allowed its class leaves it
/// searchable by its words alone, and no model to describe its figures leaves them to their captions.
/// </summary>
public class DocumentsIndexer(
    DocumentsDb documentsDb,
    DocumentsService documents,
    ImageText images,
    FigureText figureText,
    IAi ai,
    IBlobContainer<DocumentsStore> blobs,
    IDocumentsEvents events,
    IOptions<DocumentsOptions> options,
    ILogger<DocumentsIndexer> logger) : ITransientDependency
{
    private DocumentsOptions O => options.Value;

    /// <summary>Whether a refusal is a wait (a limit, a busy or slow provider) rather than a failure.</summary>
    internal static bool IsWait(AiRefusedException e) =>
        e.Code is AiRefusalCodes.OverLimit or AiRefusalCodes.Provider or AiRefusalCodes.Timeout;

    /// <summary>Whether a refusal means no model may have it: the step is left out, not tried again.</summary>
    internal static bool IsNotAllowed(AiRefusedException e) => e.Code is AiRefusalCodes.NoModel or AiRefusalCodes.DataNotAllowed;

    /// <summary>Reads the document if it's still one to read: true when it ran, whatever came of it.</summary>
    public async Task<bool> RunAsync(Guid id, CancellationToken cancellationToken)
    {
        Document? doc = await documentsDb.RunAsync(db => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken),
            cancellationToken: cancellationToken);
        DateTime now = DateTime.UtcNow;
        if (doc is null || !(DocumentStatuses.Open.Contains(doc.Status) || (doc.Status == DocumentStatuses.Waiting && doc.RetryAt <= now)))
        {
            return false;
        }

        Guid stamp = doc.Stamp;
        bool embedOnly = doc.Work == DocumentWork.Embed && doc.Pages > 0;
        if (await MarkAsync(id, stamp, embedOnly ? DocumentStatuses.Indexing : DocumentStatuses.Reading, cancellationToken) is not { } marked)
        {
            return false;
        }

        stamp = marked;
        // A file that takes too long (a hostile PDF) fails rather than holding its lock: past ReadTimeout, the reading is
        // left (its thread finishes on its own) and the document ends failed.
        using CancellationTokenSource reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reading.CancelAfter(O.ReadTimeout);
        try
        {
            if (!embedOnly)
            {
                stamp = await ReadAsync(doc, stamp, reading.Token);
            }

            // Describing has a run's time of its own: past it, what's described is kept and the next round goes on.
            (bool described, string? figuresProblem) = await DescribeAsync(doc, DateTime.UtcNow + O.ReadTimeout, cancellationToken);
            if (!described)
            {
                return true;
            }

            await EmbedAsync(doc, stamp, figuresProblem, cancellationToken);
            await events.OnAsync(new DocumentEvent(DocumentActions.Ready, id, doc.ScopeId, doc.Name, null), cancellationToken);
        }
        catch (AiRefusedException e) when (IsWait(e))
        {
            TimeSpan wait = TimeSpan.FromTicks(Math.Min(O.MaxRetryWait.Ticks, O.RetryWait.Ticks * (1L << Math.Min(doc.Attempts, 20))));
            logger.LogInformation("Document {Id} waits {Wait} to be read again: {Reason}", id, wait, e.Message);
            await EndAsync(id, null, DocumentStatuses.Waiting, e.Message, DateTime.UtcNow + wait, doc.Attempts + 1, cancellationToken);
        }
        catch (AiRefusedException e)
        {
            await FailAsync(doc, e.Message, cancellationToken);
        }
        catch (DocumentUnreadableException e)
        {
            await FailAsync(doc, e.Message, cancellationToken);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await FailAsync(doc, $"Reading it took longer than {O.ReadTimeout.TotalMinutes:0.#} minutes.", cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Changed or deleted while it was read: the change wins, and the next round reads it again if it must.
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (e is DbUpdateException && !await ExistsAsync(id, cancellationToken))
            {
                return true; // Deleted while it was read.
            }

            logger.LogWarning(e, "Document {Id} couldn't be read.", id);
            await FailAsync(doc, "It couldn't be read: " + e.Message, cancellationToken);
        }

        return true;
    }

    // ---- Reading.

    /// <summary>
    /// The file's pages, figures and passages, kept in one change: the figures' images first (a figure read again keeps
    /// its id, so notes on it stay on it), then the rows. It's then to be described and embedded.
    /// </summary>
    private async Task<Guid> ReadAsync(Document doc, Guid stamp, CancellationToken ct)
    {
        if (await documents.BytesAsync(doc, ct) is not { } read)
        {
            throw new DocumentUnreadableException("Its file is gone.");
        }

        DocumentKind kind = DocumentKinds.Sniff(read.Bytes, doc.Name)
            ?? throw new DocumentUnreadableException("Its file isn't a kind that's read: a PDF, a Word file, text or Markdown, or a PNG, JPEG or WebP picture.");
        // On a thread of its own, so the time limit holds even while a parser doesn't look at the token.
        IReadOnlyList<SourcePage> source = await Task.Run(() => PageReaders.Read(kind, read.Bytes, ReadLimits.Of(O), ct), ct).WaitAsync(ct);
        int imagePages = source.Count(p => p.NeedsModel && !kind.Image);
        if (imagePages > O.MaxImagePages)
        {
            throw new DocumentUnreadableException($"It has {imagePages} scanned pages; at most {O.MaxImagePages} are read.");
        }

        string? version = read.Version ?? doc.SourceVersion;
        Dictionary<(int, int), Guid> kept = await documentsDb.RunAsync(db => db.DocumentFigures.AsNoTracking().Where(f => f.DocumentId == doc.Id)
            .ToDictionaryAsync(f => (f.Page, f.Number), f => f.Id, ct), cancellationToken: ct);
        List<DocumentPage> pages = [];
        List<DocumentFigure> figures = [];
        List<(DocumentFigure Figure, byte[] Image)> pictures = [];
        Dictionary<int, IReadOnlyList<SourceWord>> words = [];
        foreach (SourcePage page in source)
        {
            string text;
            if (page.NeedsModel && kind.Image)
            {
                // A picture added on its own is its figure: one call says what it is and the text in it, which is its page.
                SourceFigure own = page.Figures[0];
                DocumentFigure figure = NewFigure(doc, page.Number, own, figures.Count + 1, kept);
                FigureDescription d = await figureText.DescribeAsync(doc, own.Image, own.ContentType, null, ct);
                Described(figure, d);
                figures.Add(figure);
                pictures.Add((figure, own.Image));
                text = d.Text;
            }
            else
            {
                text = page.NeedsModel ? await images.ReadAsync(doc, page.Image!, page.ImageType!, page.Number, ct) : page.Text;
                foreach (SourceFigure f in page.Figures)
                {
                    DocumentFigure figure = NewFigure(doc, page.Number, f, figures.Count + 1, kept);
                    figures.Add(figure);
                    pictures.Add((figure, f.Image));
                }
            }

            pages.Add(new DocumentPage(doc.Id, page.Number, text.Replace("\r\n", "\n", StringComparison.Ordinal), page.NeedsModel)
            {
                Width = page.Width,
                Height = page.Height,
            });
            words[page.Number] = page.NeedsModel ? [] : page.Words;
        }

        List<DocumentPassage> passages = [.. Passages.Cut(pages.Select(p => (p.Number, p.Text)), O.PassageLength, O.PassageOverlap)
            .Select(c => new DocumentPassage(Guid.NewGuid(), doc.Id, c.Page, c.Ordinal, c.Heading, c.Text)
            {
                Start = c.Start,
                Length = c.Length,
                Boxes = Places.BoxesOf(words[c.Page], c.Start, c.Length),
                SourceVersion = version,
            })];

        foreach ((DocumentFigure figure, byte[] image) in pictures)
        {
            await blobs.SaveAsync(DocumentFigure.BlobOf(doc.Id, figure.Id), image, overrideExisting: true, ct);
        }

        Guid next = Guid.NewGuid();
        await documentsDb.RunAsync(async db =>
        {
            int updated = await db.Documents.Where(d => d.Id == doc.Id && d.Stamp == stamp).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatuses.Indexing)
                // Its pages are kept: a wait from here on describes and embeds, without reading the file (and its images) again.
                .SetProperty(d => d.Work, DocumentWork.Embed)
                .SetProperty(d => d.Kind, kind.Name)
                .SetProperty(d => d.Size, read.Bytes.LongLength)
                .SetProperty(d => d.Sha256, Convert.ToHexStringLower(SHA256.HashData(read.Bytes)))
                .SetProperty(d => d.Pages, pages.Count)
                .SetProperty(d => d.PagesFromImages, imagePages)
                .SetProperty(d => d.Figures, figures.Count)
                .SetProperty(d => d.SourceVersion, version)
                .SetProperty(d => d.Stamp, next), ct);
            if (updated == 0)
            {
                throw new DbUpdateConcurrencyException("The document changed while it was read.");
            }

            await db.DocumentPassages.Where(p => p.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            await db.DocumentFigures.Where(f => f.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            await db.DocumentPages.Where(p => p.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            db.DocumentPages.AddRange(pages);
            db.DocumentFigures.AddRange(figures);
            db.DocumentPassages.AddRange(passages);
            await db.SaveChangesAsync(ct);
        }, isTransactional: true, ct);

        // The images of figures it no longer has.
        HashSet<Guid> now = [.. figures.Select(f => f.Id)];
        foreach (Guid gone in kept.Values.Where(g => !now.Contains(g)))
        {
            await blobs.DeleteAsync(DocumentFigure.BlobOf(doc.Id, gone), CancellationToken.None);
        }

        return next;
    }

    private static DocumentFigure NewFigure(Document doc, int page, SourceFigure f, int number, Dictionary<(int, int), Guid> kept) =>
        new(kept.TryGetValue((page, number), out Guid id) ? id : Guid.NewGuid(), doc.Id, page, number, f.ContentType)
        {
            Label = f.Label ?? $"Figure {number}",
            Box = f.Box,
            Caption = f.Caption,
            Size = f.Image.LongLength,
        };

    private static void Described(DocumentFigure figure, FigureDescription d)
    {
        figure.Kind = d.Kind;
        figure.Description = d.Description;
        figure.TextInside = d.Text;
        figure.DescribedBy = d.Model;
        figure.DescribedAt = DateTime.UtcNow;
        figure.Problem = null;
    }

    // ---- Describing.

    /// <summary>
    /// Describes the figures not yet described, each saved as it's done. False when the run's time ran out with some
    /// left (the next round goes on); with them all done, what was left out and why, if anything.
    /// </summary>
    private async Task<(bool Done, string? Problem)> DescribeAsync(Document doc, DateTime deadline, CancellationToken ct)
    {
        List<DocumentFigure> todo = await documentsDb.RunAsync(db => db.DocumentFigures.AsNoTracking()
            .Where(f => f.DocumentId == doc.Id && f.DescribedAt == null).OrderBy(f => f.Number).ToListAsync(ct), cancellationToken: ct);
        string? refused = null;
        int left = 0;
        foreach (DocumentFigure figure in todo)
        {
            if (DateTime.UtcNow > deadline)
            {
                return (false, null);
            }

            string? problem;
            if (refused is not null)
            {
                problem = refused;
            }
            else if (await blobs.GetAllBytesOrNullAsync(DocumentFigure.BlobOf(doc.Id, figure.Id), ct) is not { } image)
            {
                problem = "Its image is gone; read the document again.";
            }
            else
            {
                try
                {
                    Described(figure, await figureText.DescribeAsync(doc, image, figure.ContentType, figure.Caption, ct));
                    await SaveFigureAsync(figure, ct);
                    continue;
                }
                catch (AiRefusedException e) when (IsNotAllowed(e))
                {
                    // No model may see the document's figures: the rest aren't asked for either.
                    refused = problem = $"No model may describe it: {e.Message}";
                }
                catch (DocumentUnreadableException e)
                {
                    problem = e.Message;
                }
            }

            figure.Problem = problem.Length <= 500 ? problem : problem[..500];
            await SaveFigureAsync(figure, ct);
            left++;
        }

        return (true, left == 0 ? null
            : refused is not null ? $"{left} of its figures weren't described (their captions are searched): {refused}"
            : $"{left} of its figures weren't described; their captions are searched.");
    }

    private Task SaveFigureAsync(DocumentFigure f, CancellationToken ct) =>
        documentsDb.RunAsync(db => db.DocumentFigures.Where(x => x.Id == f.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Kind, f.Kind)
            .SetProperty(x => x.Description, f.Description)
            .SetProperty(x => x.TextInside, f.TextInside)
            .SetProperty(x => x.DescribedBy, f.DescribedBy)
            .SetProperty(x => x.DescribedAt, f.DescribedAt)
            .SetProperty(x => x.Problem, f.Problem), ct), cancellationToken: ct);

    /// <summary>A figure's passage: what it is and its label as the heading, then its caption, what it shows and the text in it.</summary>
    internal static string? FigureText(DocumentFigure f)
    {
        List<string> parts = [];
        if (f.Caption is { Length: > 0 } caption)
        {
            parts.Add(caption);
        }

        if (f.Description is { Length: > 0 } description)
        {
            parts.Add(description);
        }

        if (f.TextInside is { Length: > 0 } inside)
        {
            parts.Add("Text in it: " + inside);
        }

        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    internal static string FigureHeading(DocumentFigure f) => f.Kind is { } kind && kind != FigureKinds.Other ? $"{f.Label} ({kind})" : f.Label;

    // ---- Embedding.

    /// <summary>
    /// Embeds the text's passages and a passage for each figure through the embedding alias for the document's scope and
    /// class (none when no model may embed them), and makes the document ready.
    /// </summary>
    private async Task EmbedAsync(Document doc, Guid stamp, string? figuresProblem, CancellationToken ct)
    {
        (List<DocumentPassage> text, List<DocumentFigure> figures) = await documentsDb.RunAsync(async db => (
            await db.DocumentPassages.AsNoTracking().Where(p => p.DocumentId == doc.Id && p.FigureId == null).OrderBy(p => p.Ordinal).ToListAsync(ct),
            await db.DocumentFigures.AsNoTracking().Where(f => f.DocumentId == doc.Id).OrderBy(f => f.Number).ToListAsync(ct)), cancellationToken: ct);
        int ordinal = text.Count == 0 ? 0 : text[^1].Ordinal + 1;
        string? version = text.FirstOrDefault()?.SourceVersion ?? doc.SourceVersion;
        List<DocumentPassage> ofFigures = [];
        foreach (DocumentFigure f in figures)
        {
            if (FigureText(f) is { } words)
            {
                ofFigures.Add(new DocumentPassage(Guid.NewGuid(), doc.Id, f.Page, ordinal++, FigureHeading(f), words)
                {
                    Boxes = f.Box,
                    FigureId = f.Id,
                    SourceVersion = version,
                });
            }
        }

        List<DocumentPassage> all = [.. text, .. ofFigures];
        (List<float[]>? vectors, string? model, string? embedProblem) = await VectorsAsync(doc, all, ct);
        string? problem = string.Join(" ", new[] { embedProblem, figuresProblem }.OfType<string>()) is { Length: > 0 } p ? p : null;
        await documentsDb.RunAsync(async db =>
        {
            int updated = await db.Documents.Where(d => d.Id == doc.Id && d.Stamp == stamp).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatuses.Ready)
                .SetProperty(d => d.Work, DocumentWork.Read)
                .SetProperty(d => d.Passages, all.Count)
                .SetProperty(d => d.Model, model)
                .SetProperty(d => d.Problem, problem == null ? null : problem.Length <= 2000 ? problem : problem.Substring(0, 2000))
                .SetProperty(d => d.RetryAt, (DateTime?)null)
                .SetProperty(d => d.Attempts, 0)
                .SetProperty(d => d.ReadAt, DateTime.UtcNow)
                .SetProperty(d => d.Stamp, Guid.NewGuid()), ct);
            if (updated == 0)
            {
                throw new DbUpdateConcurrencyException("The document changed while it was read.");
            }

            await db.DocumentPassages.Where(p => p.DocumentId == doc.Id && p.FigureId != null).ExecuteDeleteAsync(ct);
            Dictionary<Guid, int> at = all.Select((x, i) => (x.Id, i)).ToDictionary(x => x.Id, x => x.i);
            foreach (DocumentPassage row in await db.DocumentPassages.Where(p => p.DocumentId == doc.Id && p.FigureId == null).ToListAsync(ct))
            {
                row.Embedding = vectors is null || !at.TryGetValue(row.Id, out int i) ? null : vectors[i];
                row.Model = row.Embedding is null ? null : model;
            }

            for (int i = text.Count; i < all.Count; i++)
            {
                all[i].Embedding = vectors?[i];
                all[i].Model = vectors is null ? null : model;
                db.DocumentPassages.Add(all[i]);
            }

            await db.SaveChangesAsync(ct);
        }, isTransactional: true, ct);
    }

    /// <summary>The passages' vectors, through the embedding alias for the document's scope and class; none when no model may embed it.</summary>
    private async Task<(List<float[]>? Vectors, string? Model, string? Problem)> VectorsAsync(Document doc, IReadOnlyList<DocumentPassage> passages, CancellationToken ct)
    {
        if (passages.Count == 0)
        {
            return (null, null, "There's no text in it to search.");
        }

        List<float[]> vectors = [];
        string? model = null;
        try
        {
            foreach (DocumentPassage[] batch in passages.Chunk(DocumentsLimits.EmbedBatch))
            {
                AiEmbedding embedded = await ai.EmbedAsync(new AiEmbedRequest(O.EmbedAlias, [.. batch.Select(p => p.Heading is { Length: > 0 } h ? $"{h}\n\n{p.Text}" : p.Text)])
                {
                    InputType = AiEmbedInputTypes.Document,
                    Purpose = DocumentsPurposes.Embed,
                    ScopeId = doc.ScopeId,
                    AccountId = doc.AddedBy,
                    DataClass = doc.DataClass,
                    About = new AiSubject("document", doc.Id.ToString()),
                }, ct);
                if (model is not null && embedded.Model != model)
                {
                    // The alias moved mid-document: start again, so one document's vectors are one model's.
                    throw new AiRefusedException(AiRefusalCodes.Provider, "The embedding model changed while the document was embedded.");
                }

                model = embedded.Model;
                vectors.AddRange(embedded.Vectors);
            }
        }
        catch (AiRefusedException e) when (IsNotAllowed(e))
        {
            return (null, null, $"Searched by its words only: {e.Message}");
        }

        return (vectors, model, null);
    }

    private async Task FailAsync(Document doc, string problem, CancellationToken ct)
    {
        if (await EndAsync(doc.Id, null, DocumentStatuses.Failed, problem, null, 0, ct))
        {
            await events.OnAsync(new DocumentEvent(DocumentActions.Failed, doc.Id, doc.ScopeId, doc.Name, null), ct);
        }
    }

    private async Task<Guid?> MarkAsync(Guid id, Guid stamp, string status, CancellationToken ct)
    {
        Guid next = Guid.NewGuid();
        int updated = await documentsDb.RunAsync(db => db.Documents.Where(d => d.Id == id && d.Stamp == stamp)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Stamp, next), ct), cancellationToken: ct);
        return updated == 1 ? next : null;
    }

    /// <summary>
    /// Ends a reading: only while it's still this reading's (reading, indexing), so a change made meanwhile (a new class,
    /// a delete) wins. The stamp isn't asked for: the reading's steps change it as they go.
    /// </summary>
    private Task<bool> EndAsync(Guid id, Guid? stamp, string status, string problem, DateTime? retryAt, int attempts, CancellationToken ct) =>
        documentsDb.RunAsync(async db => await db.Documents
            .Where(d => d.Id == id && (stamp == null ? d.Status == DocumentStatuses.Reading || d.Status == DocumentStatuses.Indexing : d.Stamp == stamp))
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.Problem, problem.Length <= 2000 ? problem : problem.Substring(0, 2000))
                .SetProperty(d => d.RetryAt, retryAt)
                .SetProperty(d => d.Attempts, attempts)
                .SetProperty(d => d.Stamp, Guid.NewGuid()), ct) == 1, cancellationToken: ct);

    private Task<bool> ExistsAsync(Guid id, CancellationToken ct) =>
        documentsDb.RunAsync(db => db.Documents.AnyAsync(d => d.Id == id, ct), cancellationToken: ct);
}
