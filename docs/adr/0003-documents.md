# 0003. Documents people add, read and searched, for more than one product

- **Status:** Accepted
- **Date:** 2026-11-27; places, figures, notes, Word's pages and the vector index 2026-11-29 (0.12.0)

## Context

People keep what an organization knows in files: contracts, policies, reports, minutes, scanned letters, photos of
forms. A product whose agent answers questions needs to read them, find the passages that answer a question, and say
where each answer came from (the file and the page), without showing a person anything they may not read. A first
product wants this for its questions over data; a second keeps versioned attachments on its records and assets, and
its agents could read them the same way.

What it takes is the same in both:

- files kept safely, known by their bytes and within limits;
- their text taken out with its page numbers and headings: a PDF's text layer, a Word file's paragraphs, plain text, and
  for scanned pages and pictures a model that reads images;
- the text cut into passages, each with a vector from an embedding model and words for full-text search, in Arabic and
  English;
- the work done in the background, by one server per file, again when the embedding model changes;
- search that ranks only what the person may read, by meaning and by words together;
- the text reaching only models allowed to receive it.

## Decision

**Two packages in this repository: `AbpDocuments` and `AbpDocuments.HttpApi`**, released with AbpAi's version. They
sit above AbpAi and AbpCluster (its lock and its storage) and depend on both; neither depends on them. PostgreSQL only,
with the `vector` extension (pgvector).

### A document

- **Belongs to a scope** (the host's: a project, an org unit; null for the site), has a **data class**, a name, its
  kind known by its bytes, its size and SHA-256, who added it and when, and where its indexing stands: `queued`,
  `reading`, `indexing`, `ready`, `waiting` (a limit, with the time it tries again) or `failed` with the reason.
- **Data classes are AbpAi's** (`public`, `internal`, `aggregates`, `rows`, `sensitive`, and any a host adds through
  `AbpAi:DataClasses`). Which of them a document may have is `DocumentsOptions.DataClasses` (by default the site's
  classes except `aggregates` and `rows`, which are about data, not files). A host that adds `restricted` to AbpAi
  lists it there too.
- **Optionally on something of the host's** (`OwnerKind`, `OwnerId`: a record, an asset), for documents that are
  attachments.
- **Its bytes are the package's or the host's.** Uploads to the library are kept in AbpCluster.Storage, in a store of
  their own (`documents`), under the document's id. A host that keeps files already names a source instead: a document
  is then keyed by `(Source, SourceKey)` with a `SourceVersion`, and the package asks the host's `IDocumentSource` of
  that name for the bytes when it reads them; it never copies them. A new version is read again in place and its
  passages replace the old ones: there's no history, and each passage says which version it came from.
- **Hidden without reading again.** `SetHiddenAsync(source, key, hidden)` takes a document out of search and lists and
  puts it back (a record in the trash and out of it), its passages kept.
- **Uploads are checked by their bytes**, never their name or the type the browser sent: PDF, Word (`.docx`: a zip with
  `word/document.xml`), plain text and Markdown (UTF-8, no NUL), PNG, JPEG and WebP. The most bytes per file and pages
  per document are options (25 MB and 500 pages by default), and so is the text: 2 million characters a document and
  500,000 a page. A Word file is refused before it's unzipped when it would unzip to more than 100 MB, or an entry over a
  megabyte would grow more than 100 times. A reading that takes longer than 5 minutes fails.
- **Who sets the class.** Whoever adds a document files it at the default class or a stricter one; a less strict class
  lets its text go to more models, so it's for those who manage the scope.

### Reading, cutting, embedding

- **Text with its pages.** PdfPig reads a PDF's text layer page by page; lines in a clearly larger font than the
  page's body are its headings. A page with (almost) no text is scanned: its largest image goes to a model that reads
  images. OpenXML reads a Word file's paragraphs, its headings by style, its tables as rows, and starts a page at each
  page break, or where Word last laid out its pages when it saved them (see below). Plain text is a page per form feed, else one page; Markdown's
  `#` lines are its headings. A picture is one page read by the model.
- **Images are read through AbpAi** (`IAi.CompleteAsync`, alias `DocumentsOptions.ReadAlias`, `read` by default), asked
  for the page's text as written, headings marked, in its own language, nothing added.
- **Passages** are cut within a page at paragraph ends, about 1,200 characters with 150 of overlap, each with its page
  and the heading it sits under. A passage never spans two pages, so a citation is one page.
- **Vectors through AbpAi** (`IAi.EmbedAsync`, alias `DocumentsOptions.EmbedAlias`, `embeddings` by default, input type
  `document`). The model that made them is kept on each passage. Vectors are kept as `real[]` and compared with pgvector's
  `cosine_distance`, so models of any size live side by side; only vectors of the question's model are compared.
- **Every call says what it carries and why**: the document's data class, its scope, the account that added it, and the
  purpose `documents:read`, `documents:embed` or `documents:search`, so AbpAi's rules, limits and usage hold and its
  usage screen tells them apart.
- **Words for full-text search**: each passage has a generated `tsvector` of its heading (weighted higher) and its text
  in PostgreSQL's `english` and `arabic` configurations and `simple`, after Arabic's diacritics, tatweel and letter forms
  are made one (alef with hamza or madda, alef maqsura, taa marbuta), with a GIN index.

### In the background

- A worker on every server looks for documents to read every few seconds, and at once on the server that took an
  upload. It takes the document's cluster lock (`IClusterLocks`, `documents:{id}`) first: one server per document, and
  a document whose server stopped is taken by another, since the lock goes with its connection.
- **A limit isn't a failure.** A model call refused for a limit (`over_limit`) or busy (`provider`, `timeout`) leaves the
  document `waiting`, tried again later (a minute, doubling to an hour). Anything else ends `failed` with its reason. A
  failed document is read again by the host's admins (`ReindexAsync`).
- **When the embedding model changes**, a round under the lock `documents:models` asks AbpAi where the alias leads for
  each scope and class among ready documents (`IAi.ResolveAsync`); a document whose passages came from another model is
  embedded again from its kept text, without reading the file again.
- **Deleting** a document removes its passages and pages in the same transaction, then its file.

### Who reads what

- **Scopes, from the host:** `IDocumentsRights.ReadableAsync(accountId)` gives every scope, or a set of them (with or
  without the site's own). It goes into the SQL.
- **Rules of the host's own, also in the SQL:** `IDocumentsFilter.FilterAsync(documents, db, accountId)` gets the
  documents as an `IQueryable` over the host's context (which replaces `IDocumentsDbContext`, so it's the same context)
  and returns them narrowed, such as an `EXISTS` against the host's records for restricted records or a parent's reach.
  It's composed into the same query as the ranking.
- **So passages a person may not read are never ranked.** Search, lists, pages and files all go through the same filter.

### Searching

- **Hybrid.** The question is embedded once per embedding model among the passages the person may read (by the
  model's name, so it meets the same model), the 50 nearest by cosine distance and the 50 best by `ts_rank_cd` over an
  OR of the question's words are taken, and merged by reciprocal rank (k = 60). A model that refuses the question (its
  data class, a limit) leaves its documents to the words alone, and the result says so.
- **Classes on request.** A caller can ask for only some classes (`SearchInput.Classes`): an agent's tool asks for those
  its own model may receive, and passages above them are counted as withheld, not returned.
- **What comes back**: passages with the document's id, name and kind, the page, the heading, the text, the score, its
  class and the ranks that made it.

### The API (`AbpDocuments.HttpApi`)

Under the host's prefix (`DocumentsHttpOptions.RoutePrefix`, `api/documents` by default), every action signed in:

| Action | Route | Who |
| --- | --- | --- |
| List (scope, search in names, status, page) | `GET /` | readable |
| Add a file (multipart: `file`, `scopeId`, `dataClass`) | `POST /` | `MayAddAsync(scope)` |
| One document | `GET /{id}` | readable |
| Its pages' text (`from`, `to`) | `GET /{id}/pages` | readable |
| Its file (inline, or `?download=true`) | `GET /{id}/file` | readable |
| Read it again | `POST /{id}/reindex` | `MayManageAsync(scope)` |
| Change its name or class | `PUT /{id}` | `MayManageAsync(scope)` |
| Delete it | `DELETE /{id}` | `MayManageAsync(scope)`, or the one who added it |
| A figure's picture | `GET /{id}/figures/{figureId}/image` | readable |
| Its notes (`page`) | `GET /{id}/notes` | readable |
| Add a note | `POST /{id}/notes` | readable and `MayNoteAsync(scope)` |
| Change, delete a note | `PUT`, `DELETE /{id}/notes/{noteId}` | its author while `MayNoteAsync`, or `MayManageAsync(scope)` |
| Search | `POST /search` | readable |
| The site's kinds, limits and classes | `GET /settings` | anyone signed in |

Changing a class is sensitive (`DocumentsHttpOptions.Sensitive`, for a host's step-up). Files are served with `nosniff`,
images and PDFs inline, anything else as a download. Changes are told to the host (`IDocumentsEvents`) for its audit.

### What else a host calls

- `ForgetScopeAsync(scopeId)` for a purged scope: its documents, passages and files go.
- `NamesAccountAsync(accountId)` for an identity package's "account in use", and `ForgetAccountAsync(accountId)` for
  erasure: the account's name goes from what it added (`AddedBy` becomes null).
- `DocumentsSearch` and `DocumentsReader` for an agent's tools: search, a document's pages, the documents in a scope.

### What stays the host's

- the scopes, who may read, add and manage in each, and the names of scopes and people;
- the tables, through `IDocumentsDbContext` and `modelBuilder.ConfigureDocuments(...)` in the host's own context, with
  its schema; its migrations make them, and the `vector` extension (`CREATE EXTENSION IF NOT EXISTS vector`);
- which models read images and make vectors, by alias, and which data classes each may receive (AbpAi's admin);
- an agent's tools, and how it cites.

### Where things are, figures, notes (0.12.0)

An answer should lead its reader to the exact place it came from, and documents hold charts, tables and photos whose
content is often the answer.

- **A passage keeps its place**: its range of its page's text (`Start`, `Length`; the passage's text is exactly that
  range), and on a PDF page its rectangles, one a line, made from PdfPig's letters' boxes and kept as `real[]` fours:
  x, y, width, height from 0 to 1, from the top left of the page as it's shown (its crop box within its media box,
  turned as `/Rotate` says), which is the frame pdf.js's viewport draws in. A page keeps its size in points. Search
  results and pages give them, so a viewer marks the passage on the page and scrolls to it.
- **Figures.** A text PDF page's pictures that cover at least `MinFigureShare` of it (2%) with at least
  `MinFigurePixels` each way (32), and a Word file's pictures shown at least half an inch each way, are figures: their
  page, their box (none in Word, which keeps no layout), their image in the documents store
  (`figures/{document}/{figure}`), and the document's own caption: on a PDF the nearest line above or below that starts
  like one (`Figure`, `Fig.`, `Table`, `شكل`, `جدول`… and a number) and the lines it wraps onto; in Word the paragraph
  after or before in Word's caption style (or starting like one), else the picture's alternative text. Its label is
  the caption's (`Figure 3`, `شكل ٣`), else `Figure` and its number. A picture added on its own is its own figure, the
  whole page. A figure read again keeps its id (by its page and number), so what anchors to it stays.
- **Described by a model**, through AbpAi (`IAi.CompleteAsync`, alias `DescribeAlias`, `read` by default, purpose
  `documents:describe`, the document's class, scope and adder): its kind (chart, table, diagram, photo, map, other),
  what it shows and the text inside it, as JSON (held to a schema where the model follows one). Each is saved as it's
  done; a limit leaves the document waiting and the next reading goes on from there; no model allowed leaves the rest
  undescribed, each saying why, and the document's problem says how many. A picture's own description gives its page
  its text in the same call. Each figure with a description or a caption is a passage of its own (heading its label
  and kind, text its caption, description and the text in it, its box the figure's), embedded and searched with the
  rest, so a question about a chart finds it.
- **Notes by people**: on a page, anchored to a range of its text (with its boxes) or a figure, with the words quoted,
  the author and the time. Readers of the document see them; who may add them is the host's
  (`IDocumentsRights.MayNoteAsync`, by default whoever may add documents there); the author (while they may still note)
  and the scope's managers change or delete them. Anchors are checked: the page, the range within its text, the figure
  on that page. Names come from the host (`IDocumentsPeople`). Erasure takes the author's name from their notes; a
  document's deletion takes its notes and figures.
- **Word's pages as Word laid them out.** A Word file that Word saved has `w:lastRenderedPageBreak` where each page
  began when it was last laid out; when there are any, they alone start pages (an empty page included), so a passage's
  page is Word's. Without them, a page starts at each page break, as before.
- **An HNSW index per model.** When an embedding model's passages are `VectorIndexFrom` (10,000) or more, the worker
  (under `documents:models`) makes it one: `CREATE INDEX CONCURRENTLY … USING hnsw (("Embedding"::vector(N))
  vector_cosine_ops) WHERE "Model" = '…'`, named by a hash of the model's name, made again if a stop left it invalid,
  for vectors of at most 2,000 dimensions. The search writes the distance as pgvector's `<=>` with both sides cast to
  `vector(N)` and the model's name as a constant, so the planner may use it; it asks for 200 candidates
  (`hnsw.ef_search`) and, on pgvector 0.8 or later, scans on until enough pass the documents' rules
  (`hnsw.iterative_scan`).

## Consequences

- A product gets a document library, reading in the background and hybrid search by adding the modules, naming its
  rights, and giving AbpAi an embedding alias and a model that reads images.
- Production's PostgreSQL needs the `vector` extension (pgvector 0.5 or later): the `pgvector/pgvector` images have it;
  Amazon RDS and Azure's flexible server offer it. This repository's tests run on a `pgvector/pgvector` image.
- Search is exact until a model has enough passages for its HNSW index; then approximate, as HNSW is. The distance
  fails on vectors of different sizes, so a query never ranks two models' passages together: the model's filter is in
  the same `WHERE` as the distance.
- The distance is Npgsql's expression for an operator it doesn't know (`PgUnknownBinaryExpression`, as
  Pgvector.EntityFrameworkCore makes it), an internal API: a new Npgsql may want it changed.
- A Word file saved by something other than Word may have no rendered breaks: its pages are its page breaks.
- Documents read before 0.12.0 have no places, figures or Word pages as Word laid them out until they're read again.
- A figure's description costs a model call; `MaxFigures` (100) caps them per document.
- **In 0.12.0, a PDF's streams could inflate past any memory.** PdfPig inflates a filtered stream whole when it reads
  it: a page's content stream, or a picture's whose declared size is small enough to pass `MaxImagePixels`. A small
  upload whose Flate stream is a few kilobytes of packed zeros could inflate to gigabytes in the reading's process.
  `ReadTimeout` doesn't bound memory, and an `OutOfMemoryException` isn't something to recover from. A stream's
  `/Length` is its packed size, so it says nothing about what it inflates to.
- **0.13.0 counts what PdfPig decodes, with the package's own filters inside it** (Toda Dev's proposal, replacing a
  pre-scan of the file; `Reading/PdfFilters.cs`). The reader opens each PDF with `ParsingOptions.FilterProvider` set
  to a provider made for that document.
  - **What it gives:** its own `FlateDecode`, `LZWDecode`, `RunLengthDecode` and `ASCII85Decode`. The others come from
    `DefaultFilterProvider.Instance`, wrapped so that their output counts too.
  - **How the cap works:** the package's filters write through a stream that counts what they output and throws past
    `MaxUnzippedBytes`, the cap a Word file's zip has. The count is one running total per document. Once it's
    passed, or the reading's deadline is, every filter returns nothing at once, so a lenient PdfPig that keeps going
    decodes nothing more.
  - **Pictures have their own allowance.** A picture the reader decodes (a figure, a scanned page's image) counts on
    an allowance of 8 bytes a pixel and a megabyte, its mask included, not on the document's total. A scanned
    document's pages would otherwise pass 100 MB, and the picture's size (at most `MaxImagePixels`) bounds it already.
    A picture past its allowance is left out, as one with too many pixels is. The allowance applies only while the
    reader decodes that picture: a stream whose dictionary says it's a picture gets nothing for saying so.
  - **A page's pictures share an allowance too**, of what one picture of `MaxImagePixels` may take (8 bytes a pixel
    and a megabyte, about 321 MB at 40 million), each picture's own still applying. PdfPig keeps a picture's decoded
    bytes (a `Lazy` in `XObjectImage`) once it's been decoded, even when its PNG fails or the figure is too large to
    keep, and the reader holds a page's pictures while it looks for figures or a scanned page's image. Without it, 20
    overlapping pictures of the most pixels, each a small Flate stream of zeros, would hold about 6 GB at once. It
    starts again at the next page, when the last page's pictures are let go: the first pictures on a page are read,
    and those past what's left are left out.
  - **Why this beats a pre-scan:**
    - Every stream is decoded once.
    - PdfPig's 0.1.16 source sends all its reading's decodes through that provider: object streams, xref streams,
      content streams, fonts, CMaps, pictures, forms. A pre-scan of the raw file wouldn't see what sits inside an object
      stream.
    - LZW is closed too.
  - **What the filters must do themselves:**
    - The PNG and TIFF predictors, since PdfPig's `PngPredictor` is internal. A predictor never makes data larger, so
      the count is taken before it runs.
    - LZW's `EarlyChange`.
    - Corrupt data still comes back as it came in, as PdfPig's Flate does.
  - **Why a thrown cap isn't enough on its own:** PdfPig catches some exceptions as it reads. Its Flate filter returns
    the input on any error, and lenient parsing falls back when an object fails. So the provider also records that the
    cap was passed, and the reader checks that record after each PdfPig call, and in its catch too. Past the cap it
    refuses the document with the size message, whatever PdfPig did with the exception, even when what PdfPig did
    next failed in its own way (a parse of the input a filter gave back).
  - **The other filters:**
    - **RunLength** is the package's own too. It expands at most 128 times its input, but filters chain, so its input
      can be a Flate stream's output already near the cap. A check after decoding wouldn't bound it.
    - **ASCII85** is the package's own too, decoding as PdfPig's does (only space, CR and LF skipped, a `z` inside a
      group an error, a last group of two to four characters). Its `z` makes four bytes of one, and after a Flate
      stream already near the cap, a count after it returned would see four times the cap made first.
    - **ASCIIHex** comes from PdfPig and is counted after it returns: it halves its input.
    - **CCITT** comes from PdfPig, once what it will make room for fits what's left: `ceil(Columns / 8)` bytes a row
      (`Columns` 1728 by default) times its rows, and its two rows of changes, 4 bytes a column each, in long
      arithmetic. Its rows are the picture's height when `/Rows` is 0 or missing, as PdfPig takes them (0 means "to
      the end", which would always fit). One that says neither isn't decoded.
    - **DCT, JPX and JBIG2** aren't decoded by PdfPig 0.1.16: it throws `NotSupportedException`, and a JPEG figure is
      kept as its raw bytes.
  - **Tests** (`PdfDecodingTests`):
    - a Flate bomb inside an object stream and one inside a page's content stream, both refused with the size message;
      a content stream whose dictionary says it's a picture, refused the same;
    - an LZW bomb, and a RunLength stream and an ASCII85 stream of `z` chained after a Flate one;
    - 512 MB of spaces packed to half a megabyte, refused at the default 100 MB;
    - a picture past its allowance left out with the document read, and one within it a figure while the document may
      unpack only 64 KB; on each of two pages, three of four pictures of the most pixels read and the last left out;
    - nothing decoded once past the cap or the deadline; CCITT's rows from the height, and none decoded without either;
    - Flate and LZW, with each predictor and both `EarlyChange` values, and ASCII85, decoding as PdfPig's own filters
      do.
  - **What's left:** anything else in PdfPig's own reading stays a known limit until PDFs are read in a process of
    their own with a memory cap (a child process, or AbpSandbox): the sturdy fix, left open below.

## Open

- Reading PDFs in a process of their own with a memory cap (a child process, or AbpSandbox), so no file a parser
  mishandles can take the server's memory. This remains the backstop after 0.13.0's counting filters.
- Whether a document's class should also decide who reads it (sensitive documents for some of a scope's people), or
  only where its text may go.
