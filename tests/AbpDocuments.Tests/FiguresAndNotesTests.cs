using System.Text;
using AbpAi;
using AbpDocuments.Reading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Volo.Abp;

namespace AbpDocuments.Tests;

/// <summary>
/// On PostgreSQL with pgvector: figures described by a model through AbpAi with the document's class, found by search
/// with their page and box; a limit while describing leaves the document waiting and it goes on from where it was;
/// pages give each passage's place; notes follow the documents' rights; and a model's passages get an HNSW index that
/// the search's cast matches.
/// </summary>
public sealed class FiguresAndNotesTests : IAsyncLifetime
{
    private readonly DocumentsHost _host = new();

    private static readonly Guid North = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Manager = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid Member = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Viewer = Guid.Parse("00000000-0000-0000-0000-0000000000b3");
    private static readonly Guid Outsider = Guid.Parse("00000000-0000-0000-0000-0000000000b4");

    public Task InitializeAsync() => _host.InitializeAsync();

    public Task DisposeAsync() => _host.DisposeAsync();

    private DocumentsService Documents => _host.Get<DocumentsService>();

    private DocumentsSearch Search => _host.Get<DocumentsSearch>();

    private void Reads(Guid who, params Guid[] scopes) => _host.Rights.Readable[who] = new DocumentsReach(false, scopes, false);

    [Fact]
    public async Task Figures_are_described_with_the_documents_class_found_by_search_and_placed_on_their_page()
    {
        await _host.UseDemoModelsAsync();
        Reads(Manager, North);
        _host.Get<AiScript>().OnPurpose(DocumentsPurposes.Describe, _ => AiMessages.AssistantText(
            """{"kind":"chart","description":"A bar chart of sales by quarter: Q1 120, Q2 135, Q3 150, Q4 180 thousand riyals.","text":"Q1 Q2 Q3 Q4"}"""));
        DocumentInfo report = await _host.AddAsync(Manager, North, "report.pdf", TestFiles.PdfWithFigure(), "sensitive");
        DocumentInfo word = await _host.AddAsync(Manager, North, "report.docx", TestFiles.WordWithFigure());
        await _host.ReadAllAsync();

        DocumentInfo read = (await Documents.GetAsync(Manager, report.Id, default))!;
        Assert.Equal((DocumentStatuses.Ready, 1, null), (read.Status, read.Figures, read.Problem));

        // The page: its size, each passage's range of its text and boxes, and its figure as the model described it.
        DocumentPageText page = Assert.Single((await Documents.PagesAsync(Manager, report.Id, 1, 1, default))!.Pages);
        Assert.Equal((595f, 842f), (page.Width, page.Height));
        DocumentFigureInfo figure = Assert.Single(page.Figures);
        Assert.Equal(("Figure 1", FigureKinds.Chart, "Q1 Q2 Q3 Q4", "Figure 1: Sales by quarter"), (figure.Label, figure.Kind, figure.TextInside, figure.Caption));
        Assert.Contains("Q4 180", figure.Description);
        Assert.Equal("reader", figure.DescribedBy);
        Assert.InRange(figure.Box!.X, 0.16f, 0.18f);
        DocumentPassagePlace text = page.Passages.First(p => p.FigureId is null);
        Assert.NotNull(text.Start);
        Assert.NotEmpty(text.Boxes);
        Assert.Contains(page.Passages, p => p.FigureId == figure.Id && p.Start is null && p.Boxes.Single() == figure.Box);

        // The model was asked with the document's class and the purpose of describing.
        Assert.True(await _host.InDbAsync(db => db.AiUsage.AnyAsync(u => u.Purpose == DocumentsPurposes.Describe && u.DataClass == "sensitive"
            && u.ScopeId == North && u.AccountId == Manager)));

        // Search finds the figure by what it shows, with its page and box, and a text passage with its place.
        SearchResult found = await Search.SearchAsync(Manager, new SearchInput("sales in the fourth quarter chart"), default);
        FoundPassage chart = Assert.Single(found.Passages, p => p.FigureId == figure.Id);
        Assert.Equal((1, "Figure 1", (int?)null), (chart.Page, chart.FigureLabel, chart.Start));
        Assert.Equal(figure.Box, Assert.Single(chart.Boxes));
        FoundPassage words = (await Search.SearchAsync(Manager, new SearchInput("Sales grew in every quarter"), default)).Passages.First(p => p.FigureId is null);
        Assert.Equal(page.Text.Substring(words.Start!.Value, words.Length!.Value), words.Text);
        Assert.NotEmpty(words.Boxes);

        // Its image is served to its readers only.
        DocumentFigureImage image = (await Documents.FigureImageAsync(Manager, report.Id, figure.Id, default))!;
        Assert.Equal(("image/png", "Figure 1.png"), (image.ContentType, image.Name));
        Assert.Null(await Documents.FigureImageAsync(Outsider, report.Id, figure.Id, default));

        // A Word file's figure has its caption and no box.
        DocumentFigureInfo wordFigure = Assert.Single(Assert.Single((await Documents.PagesAsync(Manager, word.Id, 1, 1, default))!.Pages).Figures);
        Assert.Equal(("Figure 1: Sales by quarter", null), (wordFigure.Caption, wordFigure.Box));

        // A picture added on its own is its figure: one call says what it is and the text in it.
        _host.Get<AiScript>().Clear();
        _host.Get<AiScript>().OnPurpose(DocumentsPurposes.Describe, _ => AiMessages.AssistantText(
            """{"kind":"photo","description":"A shop's front with its sign.","text":"Al Noor Pharmacy"}"""));
        DocumentInfo photo = await _host.AddAsync(Manager, North, "shop.png", TestFiles.Png(64));
        await _host.ReadAllAsync();
        DocumentPageText photoPage = Assert.Single((await Documents.PagesAsync(Manager, photo.Id, 1, 1, default))!.Pages);
        Assert.Equal("Al Noor Pharmacy", photoPage.Text);
        Assert.Equal((FigureKinds.Photo, 0f, 0f, 1f, 1f), (photoPage.Figures[0].Kind, photoPage.Figures[0].Box!.X, photoPage.Figures[0].Box!.Y,
            photoPage.Figures[0].Box!.Width, photoPage.Figures[0].Box!.Height));
        Assert.Contains((await Search.SearchAsync(Manager, new SearchInput("pharmacy sign"), default)).Passages, p => p.DocumentId == photo.Id && p.FigureId != null);

        // Deleting the document takes its figures' images with it.
        await Documents.DeleteAsync(Manager, report.Id, default);
        Assert.Equal(0, await _host.InDbAsync(db => db.DocumentFigures.CountAsync(f => f.DocumentId == report.Id)));
    }

    [Fact]
    public async Task A_limit_while_describing_leaves_it_waiting_and_it_goes_on_and_no_model_leaves_the_captions()
    {
        await _host.UseDemoModelsAsync();
        Reads(Manager, North);
        await _host.Get<AiAdminService>().SetAccountLimitAsync(DocumentsHost.Admin, Manager,
            new AiLimitInput(AiLimitKinds.Account, AiPeriods.Day, 1) { Measure = AiLimitMeasures.Tokens }, default);
        DocumentInfo report = await _host.AddAsync(Manager, North, "report.pdf", TestFiles.PdfWithFigure());
        await _host.ReadAllAsync();
        DocumentInfo waiting = (await Documents.GetAsync(Manager, report.Id, default))!;
        Assert.Equal((DocumentStatuses.Waiting, 1), (waiting.Status, waiting.Figures));

        // The limit raised and its time come: it goes on, its text kept, and the figure is described (the demo's answer).
        AiAdminService admin = _host.Get<AiAdminService>();
        foreach (AiLimitInfo limit in await admin.ListAccountLimitsAsync(DocumentsHost.Admin, Manager, default))
        {
            await admin.DeleteLimitAsync(DocumentsHost.Admin, limit.Id, default);
        }

        await _host.InDbAsync(db => db.Documents.Where(d => d.Id == report.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.RetryAt, DateTime.UtcNow.AddSeconds(-1))));
        await _host.ReadAllAsync();
        DocumentPageText page = Assert.Single((await Documents.PagesAsync(Manager, report.Id, 1, 1, default))!.Pages);
        Assert.Equal(DocumentStatuses.Ready, (await Documents.GetAsync(Manager, report.Id, default))!.Status);
        Assert.Contains("captioned \"Figure 1: Sales by quarter\"", page.Figures[0].Description);

        // With no model that reads images, figures keep their captions, and the document says what was left out.
        await admin.DeleteAliasAsync(DocumentsHost.Admin, null, "read", default);
        DocumentInfo other = await _host.AddAsync(Manager, North, "other.pdf", TestFiles.PdfWithFigure("Figure 7: Costs by site"));
        await _host.ReadAllAsync();
        DocumentInfo partly = (await Documents.GetAsync(Manager, other.Id, default))!;
        Assert.Equal(DocumentStatuses.Ready, partly.Status);
        Assert.Contains("1 of its figures weren't described", partly.Problem);
        DocumentFigureInfo undescribed = Assert.Single(Assert.Single((await Documents.PagesAsync(Manager, other.Id, 1, 1, default))!.Pages).Figures);
        Assert.Null(undescribed.DescribedAt);
        Assert.StartsWith("No model may describe it", undescribed.Problem);
        Assert.Contains((await Search.SearchAsync(Manager, new SearchInput("costs by site"), default)).Passages, p => p.DocumentId == other.Id && p.FigureLabel == "Figure 7");
    }

    [Fact]
    public async Task Notes_are_its_readers_anchored_to_text_or_a_figure_and_changed_by_their_author_or_a_manager()
    {
        await _host.UseDemoModelsAsync();
        Reads(Manager, North);
        Reads(Member, North);
        Reads(Viewer, North);
        _host.Rights.Manages[(Manager, North)] = true;
        _host.Rights.Adds[(Member, North)] = true; // members note (the default: who may add)
        _host.Get<TestPeople>().Names[Member] = "Mona";
        DocumentInfo report = await _host.AddAsync(Manager, North, "report.pdf", TestFiles.PdfWithFigure());
        await _host.ReadAllAsync();
        DocumentPageText page = Assert.Single((await Documents.PagesAsync(Member, report.Id, 1, 1, default))!.Pages);
        int start = page.Text.IndexOf("every quarter", StringComparison.Ordinal);
        Guid figure = page.Figures[0].Id;

        DocumentNoteInfo onText = await Documents.AddNoteAsync(Member, report.Id,
            new DocumentNoteAnchor(1, start, "every quarter".Length, [new DocumentBox(0.1f, 0.12f, 0.2f, 0.02f), new DocumentBox(2, -1, 5, 5)]), "Check Q3 against the ledger.", default);
        Assert.Equal(("every quarter", "Mona", true), (onText.Quote, onText.AuthorName, onText.MayChange));
        // The box off the page is left out.
        Assert.Equal(new DocumentBox(0.1f, 0.12f, 0.2f, 0.02f), Assert.Single(onText.Boxes));
        DocumentNoteInfo onFigure = await Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(1, FigureId: figure), "Q4 looks high.", default);
        Assert.Equal(figure, onFigure.FigureId);

        // Readers see them; a viewer may not note or change them; an outsider gets nothing.
        DocumentNotes seen = (await Documents.NotesAsync(Viewer, report.Id, 1, default))!;
        Assert.Equal((2, false), (seen.Items.Count, seen.MayNote));
        Assert.All(seen.Items, n => Assert.False(n.MayChange));
        Assert.Equal(DocumentsErrorCodes.Forbidden, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Viewer, report.Id, new DocumentNoteAnchor(1), "Mine.", default))).Code);
        Assert.Equal(DocumentsErrorCodes.Forbidden, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.EditNoteAsync(Viewer, report.Id, onText.Id, "Changed.", default))).Code);
        Assert.Null(await Documents.NotesAsync(Outsider, report.Id, null, default));
        Assert.Equal(DocumentsErrorCodes.NotFound, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Outsider, report.Id, new DocumentNoteAnchor(1), "Hi.", default))).Code);

        // An anchor must be on the document: its page, within the page's text, a figure of that page.
        Assert.Equal(DocumentsErrorCodes.Invalid, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(2), "No page 2.", default))).Code);
        Assert.Equal(DocumentsErrorCodes.Invalid, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(1, page.Text.Length - 2, 10), "Past the end.", default))).Code);
        Assert.Equal(DocumentsErrorCodes.Invalid, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(1, 5, int.MaxValue), "Overflowing.", default))).Code);
        Assert.Equal(DocumentsErrorCodes.Invalid, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(1, FigureId: Guid.NewGuid()), "No such figure.", default))).Code);
        Assert.Equal(DocumentsErrorCodes.Invalid, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.AddNoteAsync(Member, report.Id, new DocumentNoteAnchor(1), "   ", default))).Code);

        // Its author changes it; a manager deletes another's; an author who may no longer note can't change theirs.
        DocumentNoteInfo edited = await Documents.EditNoteAsync(Member, report.Id, onText.Id, "Checked: Q3 matches.", default);
        Assert.Equal("Checked: Q3 matches.", edited.Text);
        Assert.NotNull(edited.EditedAt);
        await Documents.DeleteNoteAsync(Manager, report.Id, onFigure.Id, default);
        _host.Rights.Notes[(Member, North)] = false;
        Assert.Equal(DocumentsErrorCodes.Forbidden, (await Assert.ThrowsAsync<UserFriendlyException>(() =>
            Documents.DeleteNoteAsync(Member, report.Id, onText.Id, default))).Code);
        Assert.Single((await Documents.NotesAsync(Manager, report.Id, null, default))!.Items);

        // Erasure forgets the author's name, the note stays; the document's deletion takes its notes.
        Assert.True(await Documents.NamesAccountAsync(Member, default));
        await Documents.ForgetAccountAsync(Member, default);
        DocumentNoteInfo forgotten = Assert.Single((await Documents.NotesAsync(Manager, report.Id, null, default))!.Items);
        Assert.Equal(((Guid?)null, (string?)null), (forgotten.AuthorId, forgotten.AuthorName));
        await Documents.DeleteAsync(Manager, report.Id, default);
        Assert.Equal(0, await _host.InDbAsync(db => db.DocumentNotes.CountAsync()));
    }

    [Fact]
    public async Task A_models_passages_get_an_HNSW_index_the_searchs_cast_matches()
    {
        await _host.UseDemoModelsAsync();
        Reads(Manager, North);
        _host.Get<IOptions<DocumentsOptions>>().Value.VectorIndexFrom = 2;
        DocumentInfo lease = await _host.AddAsync(Manager, North, "lease.txt", Encoding.UTF8.GetBytes(
            "The lease of the north warehouse ends on 30 June 2031.\n\nRent is reviewed every two years.\fPayments are quarterly."));
        await _host.ReadAllAsync();

        Assert.Equal(1, await _host.Get<DocumentsVectorIndexes>().EnsureAsync(default));
        Assert.Equal(0, await _host.Get<DocumentsVectorIndexes>().EnsureAsync(default)); // made once
        string index = DocumentsVectorIndexes.NameOf("passages", "embedder");
        Assert.Equal(1, await _host.InDbAsync(db => db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM pg_indexes WHERE schemaname = 'documents' AND indexname = {0} AND indexdef LIKE '%hnsw%vector(256)%'", index).SingleAsync()));

        // The search's SQL casts as the index does, with the model's name in it, and the planner may use the index.
        float[] q = AbpAi.Providers.DemoProvider.Vector("warehouse lease", 256);
        string sql = await _host.InDbAsync(db => Task.FromResult(DocumentsSearch.Nearest(db.DocumentPassages, "embedder", q).ToQueryString()));
        Assert.True(sql.Contains("::vector(256) <=> ", StringComparison.Ordinal), sql);
        Assert.Contains("\"Model\" = 'embedder'", sql);
        string plan = await _host.InDbAsync(async db =>
        {
            string literal = "[" + string.Join(",", q.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]";
            System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            await using System.Data.Common.DbTransaction tx = await connection.BeginTransactionAsync();
            await using (System.Data.Common.DbCommand set = connection.CreateCommand())
            {
                set.Transaction = tx;
                set.CommandText = "SET LOCAL enable_seqscan = off";
                await set.ExecuteNonQueryAsync();
            }

            await using System.Data.Common.DbCommand command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "EXPLAIN SELECT \"Id\" FROM documents.passages WHERE \"Model\" = 'embedder' "
                + $"AND \"Embedding\" IS NOT NULL ORDER BY \"Embedding\"::vector(256) <=> '{literal}'::vector(256) LIMIT 5";
            StringBuilder lines = new();
            await using (System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    lines.AppendLine(reader.GetString(0));
                }
            }

            await tx.RollbackAsync();
            return lines.ToString();
        });
        Assert.Contains(index, plan);

        // And search still finds by meaning through it.
        Assert.Equal(lease.Id, (await Search.SearchAsync(Manager, new SearchInput("When does the warehouse lease end?"), default)).Passages[0].DocumentId);
    }
}
