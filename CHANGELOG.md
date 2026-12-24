# Changelog

All notable changes to AbpAi are written here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the packages follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html): before 1.0, a minor version may change the API.

## [Unreleased]

## [0.13.3] - 2026-12-24

Dependency updates. Nothing for a host to change.

### Changed

- AbpAi.Agents is built on AbpAgent.Contracts 0.11.2 (was 0.11.0), and AbpDocuments on AbpCluster 0.8.1 (was 0.6.0).
- Microsoft.EntityFrameworkCore.Relational, Microsoft.AspNetCore.OpenApi and Microsoft.Extensions.Http 10.0.16.

### Fixed

- The OpenAPI document's version is the package's again; 0.13.2 still said 0.13.1.

## [0.13.2] - 2026-12-01

AbpAi.Agents: a skill's answer in its output schema's shape. Hosts on AbpAi.Agents now need AbpAgent 0.11.0 or later.

### Fixed

- **A skill's output schema reaches the gateway.** AbpAgent's skills (0.10.0) ask for their last answer in the skill's
  output schema (`AgentModelRequest.OutputSchema`); `AiAgentModels` didn't pass it on, so the model answered in prose
  and the skill was refused ("isn't JSON"). It's now the call's `AiRequest.OutputSchema`.

### Changed

- AbpAi.Agents is built on AbpAgent.Contracts 0.11.0 (was 0.5.4).

## [0.13.1] - 2026-11-29

0.13.0 was tagged but never published: its release run stopped at the names check. 0.13.1 is that release.

AbpDocuments: a PDF's streams are unpacked through the package's own filters, which count what they write. Nothing
for a host to change.

### Fixed

- **A PDF can no longer unpack past memory** (the known limit in 0.12.0). PdfPig is given the package's filters
  (`ParsingOptions.FilterProvider`): Flate, LZW, RunLength and ASCII85 its own, and the rest PdfPig's, counted.
  - What PdfPig decodes as it reads (object streams, cross-reference streams, content streams, fonts, forms) takes
    from one running total per document, `MaxUnzippedBytes` (100 MB). Past it, the document fails with "The PDF's
    contents unpack to more than 100 MB.", whatever PdfPig made of it, and nothing more of it is decoded.
  - A picture the reader decodes (a figure, a scanned page's image) has its own allowance of 8 bytes a pixel and a
    megabyte, so a scanned document isn't refused for its pages. A page's pictures share one of what a picture of
    `MaxImagePixels` may take. A picture past either is left out.
  - A CCITT picture is decoded only once the rows it says it has fit: its height when `/Rows` is 0 or missing. One
    that says neither isn't decoded.
  - Decoding stops at the reading's deadline (`ReadTimeout`) too, not only between pages.

## [0.12.0] - 2026-11-29

AbpDocuments: where things are, figures, notes. AbpAi's own packages are unchanged. Documents read before this keep
working; read them again for places and figures. A host adds a migration (two tables, columns on three).

### Added

- **Where each passage is**: its range of its page's text, and on a PDF page its rectangles (from PdfPig's letters, 0
  to 1 from the page's top left as shown); pages give their size. Search results (`Start`, `Length`, `Boxes`,
  `FigureId`, `FigureLabel`) and pages (`Passages`, `Figures`, `Width`, `Height`) return them.
- **Figures**: a PDF's pictures past a size and a Word file's pictures, with the document's own caption (Word's caption
  style, or a line that starts like one, in English or Arabic) and its label; their images in the documents store
  (`GET {id}/figures/{figureId}/image`). A picture added alone is its own figure.
- **Figures described by a model** through AbpAi (`DescribeAlias`, `read` by default; purpose `documents:describe`; the
  document's class): kind, what it shows, the text inside. Each figure is a passage of its own. A limit leaves the
  document waiting and it goes on from where it was. The package answers the demo model's describing calls.
- **Notes** on a page, a range of its text or a figure: `GET/POST {id}/notes`, `PUT/DELETE {id}/notes/{noteId}`;
  `IDocumentsRights.MayNoteAsync` (by default whoever may add), `IDocumentsPeople` for authors' names, note events.
- **An HNSW index per embedding model** once it has `VectorIndexFrom` passages (10,000), made concurrently by the
  worker; the search's cast matches it (`DocumentsSql.DistanceTo`).

### Changed

- A passage's text is exactly its range of the page (lines inside a paragraph keep their line breaks).
- A Word file saved by Word has Word's own pages (`w:lastRenderedPageBreak`), empty ones too.
- The vector distance is pgvector's `<=>` operator (the same cosine distance), cast to `vector(N)` when the size is known.
- Describing figures has a run's time of its own; `ReadTimeout` covers reading the file.
- `FoundPassage` and `DocumentPageText` have more positional parameters (places, figures), and `DocumentInfo` has
  `Figures`: code that builds or deconstructs them changes.
- A PDF's picture that says it has more than `MaxImagePixels` (40 million) isn't decoded, as a figure or a scanned
  page; a figure's image past `MaxFigureBytes` (10 MB) isn't kept.

## [0.11.0] - 2026-11-29

Two new packages; AbpAi's own are unchanged.

### Added

- **`AbpDocuments` and `AbpDocuments.HttpApi`: documents people add, read in the background and searched**
  ([ADR 0003](docs/adr/0003-documents.md), [guide](docs/documents.md)). PDF (its text layer; scanned pages and
  pictures through a model that reads images, alias `read`), Word, plain text and Markdown, known by their bytes; pages
  kept with their headings, cut into passages within a page, embedded through `IAi.EmbedAsync` (alias `embeddings`)
  and kept with PostgreSQL full-text in English and Arabic. Every server reads documents in the background, one per
  document under AbpCluster's lock; a limit leaves a document waiting, not failed; a new embedding model embeds again
  from the kept text. Search ranks only what a person may read (the host's scopes and its own filter, in the same
  query), by meaning and by words merged by reciprocal rank, within the classes a caller asks for. Uploads go to
  AbpCluster.Storage's `documents` store; a host's own files are read in place by source and key, with versions and
  hiding. Every model call carries the document's data class and scope and a purpose (`documents:read`, `:embed`,
  `:search`). A host's migration makes the tables and the `vector` extension.

### Changed

- CI's PostgreSQL is `pgvector/pgvector:pg17`, which AbpDocuments' tests need.

## [0.10.0] - 2026-11-27

One method added for a host, so a minor version: a host that doesn't call it builds and behaves as before. Nothing
to migrate, and nothing changes in the API.

### Added

- **`AiAdminService.ForgetScopeAsync(scopeId)`, for a host purging a scope.** It takes away the scope's own
  connections (their keys with them), its aliases, limits and access, the prompts and replies kept of its calls, and the
  exports made of it, and gives back how many of each (`AiScopeForgotten`). It runs in the caller's unit of work when
  there is one (the purge's transaction), else in a transaction of its own. Its calls stay on the
  ledger without their text, so the limits set above it still count them. It checks no rights and isn't in the API.
  Nothing to migrate.

## [0.9.0] - 2026-11-21

Two rules for setting an alias, so a minor version: a host that sets aliases only with lowercase names and to models
that are on builds and behaves as before. Nothing to migrate.

### Changed

- **An alias's name is lowercase letters, digits and dashes,** from a letter and at most 40 long
  (`AiAdminService.IsAliasName`, `AliasNameLength`). `SetAliasAsync` and `PUT aliases/{name}` trim the name and keep it
  in lowercase (`Smart` is set as `smart`), and refuse any other name with 400. Aliases set before keep their names,
  lead where they did, and can still be deleted by them. The router still looks a name up as it's asked.
- **An alias leads only to a model that's on.** A new target naming a model that's off (by its id or its name), or a
  connection none of whose models is on, is refused with 400. A target the alias already has, whose model was switched
  off since, may stay when the alias is set again (as a screen sends its fallbacks back unchanged); the router passes
  it over as before.

## [0.8.1] - 2026-11-21

A fix for AbpAi.HttpApi. Nothing to migrate, and nothing changes in the API.

### Fixed

- **No transaction is held open while the API waits on a provider or on storage.** ABP's unit of work made each POST,
  PUT and DELETE one transaction for the whole request, and the services' reads and writes joined it. So `POST try`, a
  connection's test, discovering a connection's models and making an export each kept a Postgres session `idle in
  transaction` for as long as the model or the storage took. A connection saved with `test: true` was also committed
  only after its test, a changed one's row locked meanwhile. The connections, try and exports controllers now run
  with a unit of work that isn't transactional (`[UnitOfWork(isTransactional: false)]`). Each of their writes was
  already atomic on its own (one `SaveChanges` or one statement), and a saved connection is now committed before its
  test. A host test watches `pg_stat_activity` during each of those calls.

## [0.8.0] - 2026-11-14

What the shared settings screens (`@abpjs/ui`'s AI area) found missing on 0.7.0, all additive: a host on 0.7.0 builds
and behaves as before. No new tables or columns, so no migration.

### Added

- **People's names in usage:** `IAiAccounts.NamesOfAsync` (a default member: none) gives people's and accounts' names
  by id. Usage grouped by `person` or `account` has them as each row's `Title`, as scopes have theirs, and recent calls
  (`AiCallRow`) have `AccountName` and `OnBehalfOfName`. One ask for a query's names, not one a row. The sample host
  names its people.
- **Who keeps the connections:** `AiSiteSettings.ConnectionsKeptByHost`, true when the host gives its own
  `IAiConnectionSource` (the test that answers 409 to setting one), so a screen shows connections read-only. Read only:
  a `PUT site` ignores it.
- **A scope's own view:** `AiAdminService.GetScopeViewAsync` and `GET {prefix}/scopes/{scopeId}/view`, for those who
  administer the scope (who can't list the site's connections): `AiScopeView` with the models it may use now
  (`AiScopeModel`: connection, model, its settings as the router reads them, price, where its connection is set, and
  `Own`), the aliases it gets from above that it doesn't replace and the limits set above it (each with where it's set),
  `MayConnect` and `ConnectionsKeptByHost`. By the router's own rules, which now live in one place for both.
- **Try a call:** `AiAdminService.TryAsync` and `POST {prefix}/try` (`AiTryInput`: alias, prompt, scope, data class),
  for whoever administers the scope (or the site, with no scope): one call through `IAi` as the actor, purpose `try`,
  checked like any call (access, limits, data rules) and kept in usage. It answers `AiTryReply` (text, model,
  connection, usage); a refusal answers 422 with `AiRefusalAnswer` (code, message, limit). Not `[AiSensitive]`, as a
  connection's test isn't.

### Changed

- `AiUsageService` takes `IAiAccounts` and `AiAdminService` takes `IAi`, from the container as before; a host that
  constructs either itself passes them.

## [0.7.0] - 2026-11-14

### Added

- **AbpAi.HttpApi**, a new package: the admin API over HTTP ([ADR 0002](docs/adr/0002-the-admin-api.md)). Depend on
  `AbpAiHttpApiModule` and the services are served under `AiHttpOptions.RoutePrefix` (`api/ai` by default): site
  settings, connections (test, provider models, discovery), aliases, limits per scope and per account, scopes' access,
  where an alias leads, usage (a query, a person's own, recent calls, CSV) and exports of calls. Every action wants a
  signed-in caller (or `Policy`); the actor is `IAiCurrentActor`'s (the user's id by default); actions that change
  settings or hand out data are `[AiSensitive]`, and `Sensitive` adds the host's check (AbpGuard's step-up, say). The
  gateway's codes answer 403, 400 and 409, and every refusal is ABP's error JSON. The controllers are visible to the API
  explorer (`OpenApiGroupName` for a document of their own) and aren't application services, so AbpMcp leaves them be.
- The sample host serves the package's API instead of its own controller, which keeps only its `ask`.

### Changed

- **An agent's call is for the run's person:** AbpAi.Agents takes AbpAgent 0.5.4's `StartedBy` (on `AgentModelRequest`
  and `AgentEmbedRequest`) as the call's `OnBehalfOf` when the host's `IAiAgentCalls` names no one, so the person who
  started a run (or whose run kept a note) sees its calls in their own usage and is held to their per-person limits.
  A run the system started is for no one; a host that names someone still wins. AbpAi.Agents needs AbpAgent 0.5.4.

## [0.6.0] - 2026-11-13

For a host whose agents run in scopes the gateway keeps no settings for, and that words its AI's refusals its own way,
so it can take AbpAi.Agents instead of a bridge of its own. No new tables or columns: a host on 0.5.x needs no
migration, and one that sets neither hook sees no change.

### Added

- **An agent's scope mapped to the gateway's:** `AiAgentCallInfo.Scope` (an `AiAgentScope`, or `AiAgentScope.Site`) and
  `AiAgentCallInfo.About`, for a host whose agents run in scopes the gateway keeps no settings for (an asset schema, a
  team). The call counts in the scope the host names, or the site's, for aliases, access and limits; `About` names what
  it's about in the host's words (a `record`). Unset, nothing changes: a call counts in the run's scope, about its item.
  A turn moved to the site is no longer about the run's item; an embedding keeps its own subject. Turns, live chats and
  embeddings are mapped alike.
- **A host's words for a refusal:** `IAiAgentCalls.Refused` (a default member) turns the gateway's refusal into the
  `AgentModelRefusedException` a run ends with, for a turn, a live chat (thrown before its first event, its `error` event
  after) and an embedding. The default keeps the gateway's code and words; a host whose AI words refusals its own way
  says them here, so its agents read like its other AI.

## [0.5.1] - 2026-11-13

An agent's graph memory through the gateway, for AbpAgent 0.4.0. No new tables or columns: a host on 0.5.0 needs no
migration.

### Added

- **An agent's graph memory:** `AiAgentEmbeddings`, AbpAgent 0.4.0's `IAgentEmbeddings` (AbpAgent.Graphiti's) on
  `IAi.EmbedAsync`, registered by `AbpAiAgentsModule` beside `AiAgentModels`: the agent's alias, account and scope, its
  purpose and what the texts are about reach the gateway, and a refusal is AbpAgent's with the gateway's code.
  `IAiAgentCalls.DescribeEmbedAsync` (a default member) gives the person it's for and the texts' data class. AbpAi.Agents
  takes AbpAgent 0.4.0.

## [0.5.0] - 2026-11-13

What an agent's memory and live chats need: embeddings through the gateway, and AbpAgent's streamed turns. No new
tables or columns: a host on 0.4.0 needs no migration.

### Added

- **Embeddings:** `IAi.EmbedAsync(AiEmbedRequest)` (a default interface method, so a host's own `IAi` still builds):
  vectors for texts, one each, from a model an alias leads to, with the data rules, the limits, the ledger and the
  connection's total timeout as for any call (`AiEmbedding`, `AiEmbedInputTypes`). Models say they make them
  (`AiModelSettings.Embeds`; one found on a connection does when its id says `embed`; one with no settings takes
  everything, as before), and the router chooses for it (`AiNeeds.Embedding`, `AiChoice.Embeds`). Providers:
  `IAiProvider.CanEmbed` and `EmbedAsync` (default: can't); the OpenAI-compatible one calls `{endpoint}/embeddings`
  (OpenAI, Azure OpenAI, Ollama, vLLM, Voyage AI; `dimensions`, and `input_type` for a connection whose `input-type`
  setting is `send`); the demo model gives vectors that are the same for the same text everywhere and near for texts
  that share words (`DemoProvider.Vector`), so a search by meaning runs in tests. For an agent's memory (graphiti-net
  through AbpAgent).

- **Live chats:** `AiAgentModels.StreamAsync`, for AbpAgent 0.3.0's `IAgentModels.StreamAsync`: the Messages API's
  events as they come, then the whole reply; a refusal before the first event is thrown, and a failure after it (or a
  model that declines) is the Messages API's `error` event with the gateway's code as its type. AbpAi.Agents takes
  AbpAgent 0.3.1.
- An embedding call that asks for a size (`Dimensions`) gets vectors of that size, or is refused (`provider`).

### Fixed

- `AiAgentModels` hands AbpAgent every token a turn sent: in, written to the provider's cache and read from it. A
  run's token total and AbpAgent's token limits undercounted cached turns (the cost was right).

## [0.4.0] - 2026-11-12

What a host needs to run AbpAi in front of people: each connection's timeouts, a test that says why a connection
fails, an export of calls for support, and everything the first products to move onto 0.3.0 found. A host on 0.3.0
that changes nothing keeps working once its migration adds 0.4.0's columns and table (`dotnet ef migrations add
AbpAi040`), with the changes below.

### Added

- **Timeouts per connection (AI6):** an idle timeout (the longest wait for the next part of a streamed reply, its
  first included; site default `AbpAi:IdleTimeout`, a minute) and a total timeout (site default `ProviderTimeout`, 10
  minutes), on `AiConnectionInput`/`AiConnectionInfo` (`IdleTimeoutSeconds`, `TotalTimeoutSeconds`; 0 goes back to
  the site's) and `AiConnectionDescriptor` (`IdleTimeout`, `TotalTimeout`) for connections a host keeps. A call that
  runs out is refused with the new code `timeout`, and `AiRefusedException.TimedOut` says which (`AiTimeouts.Idle`,
  `Total`). `AiTimeoutsOf`.
- **A connection's test (AI7):** `AiAdminService.TestConnectionAsync(actor, scopeId, connectionId, model)`, one small
  call straight to the provider: `AiConnectionTest` (ok and the time taken, or the provider's status and its own
  reason, never the key). `AiConnectionInput.Test` tests on save, into `AiConnectionInfo.Test`.
- **An export of calls for support (AI8):** `AiExportService` (`CreateAsync`, `ListAsync`, `DownloadAsync`,
  `DeleteAsync`): the site's owner only (`IAiRights.IsSiteOwnerAsync`, by default no one), each one told to the audit
  log first (`IAiAudit`, `AiAuditActions`; the default writes to the log), JSON lines gzipped, prompts and replies
  only where the site kept them, deleted after `AbpAi:ExportDays` (7). Table `exports`; `AiExport`.
- **Prompt caching:** `AiRequest.Cache` (and `AiProviderCall.Cache`): Anthropic marks the last system block and the
  last message's last block, unless the call marked its own. Cached tokens are read from both built-in providers
  (Anthropic's `cache_creation_input_tokens` and `cache_read_input_tokens`; OpenAI's `cached_tokens`, taken out of its
  prompt tokens) into `AiProviderReply`, `AiUsage`, the ledger (`CacheWriteTokens`, `CacheReadTokens`) and usage
  reports, and priced (`AiPrice.CacheWrite`, `CacheRead`, by default 1.25 times and a tenth of the input price;
  `CacheWritePrice`, `CacheReadPrice` on a connection). Token limits count every token.
- **Retries:** the built-in providers try again on 429, 500, 502, 503, 504 and 529, and when the provider can't be
  reached, after its `retry-after` (at most 30 seconds) or a short wait that doubles: `AbpAi:ProviderRetries` (2),
  `AiProviderCall.Retries`, never once a stream has begun. `ProviderHttp` is public, for a host's own providers.
- **Refusals on the ledger:** a call refused before it leaves (a limit, no model, the data rules) is kept as
  `AiUsageStates.Refused`, at no cost, with its code (`AiUsageRecord.Code`, also set on failed calls) and words.
  Usage rows count `Failed` and `Refused` beside `Calls`; `AiUsageService.RecentAsync` and `MineRecentAsync` list the
  calls themselves, filtered by state (`AiUsageQuery.States`); `AiCallRow`.
- **A limit reached:** `IAiNotices.LimitReachedAsync` (a default interface method that does nothing), told once in
  each of a limit's periods, when a call takes it to its amount or it refuses one. `AiLimit.ReachedNoticeFor`.
- **An agent's own limits:** `AiAdminService.ListAccountLimitsAsync`, `SetAccountLimitAsync` (`account` or
  `call-tokens`, on the site) and `DeleteLimitAsync`, for the site's admins and the account's
  (`IAiRights.AdministersAccountAsync`, by default no one).
- **Agents:** `AiAgentCallInfo.Cache` (on by default), `MaxTokens` (a floor on each turn's) and `ProviderOptions`; a
  reply whose `stop_reason` is `refusal` ends the run with the code `refusal` (`AiAgentModels.RefusalStop`).
- `AiConnectionDescriptor.Type` and `AiChoice.ConnectionType`: the host's own name for a connection's type.
- `AiOptions.CapabilitiesDecide` (true): false lets a host whose models' flags are only for people to read have
  models chosen by alias, access and being on.
- `AiModel.IgnoreAi()`: leaves the gateway's tables out of a model, for a host's tests on SQLite or in memory.
- `AiOptions.DemoPacing`; `DemoProvider.Events` is public. `AiProviderException.Reason`.

### Changed

- A call that can't be made as it's asked (no alias, no messages, `MaxTokens` not above 0, system blocks or provider
  options of the wrong shape) is refused with `AiRefusalCodes.Invalid` (`AiRefusedException`) rather than throwing
  `ArgumentException`.
- A streamed call is bounded by its total timeout too; before, only a call that wasn't streamed was. A stream longer
  than 10 minutes needs its connection's `TotalTimeoutSeconds` raised.
- A stream that fails after it began (it timed out, or the provider broke off) costs what it had used, as one the
  caller stopped reading does; the limits count it in cost and tokens, not as a call. A call that fails before its
  first event still costs nothing. `AiLedger.FailAsync` takes what was used.
- A provider's error says the provider's own reason (its `error.message`) rather than the start of its body, with the
  key and anything shaped like one read `[key]`.
- The demo model's reply names the model the call went to and carries its usage; its stream comes in small pieces,
  thinking, signatures, citations and a tool's input included.
- The connections' key is named `PK_ai_connections` (the 0.4.0 migration renames it; a host that already named it so
  has nothing to do).
- The usage CSV has two more columns at its end, `cache_write_tokens` and `cache_read_tokens`.

### Fixed

- The OpenAI-compatible provider sends `search_result` blocks, in a user's turn and in a tool's result, as text (their
  source, title and text) rather than dropping them.
- A stream's message keeps its citations (`citations_delta`).
- Every gap 0.3.0's changelog listed is closed.


## [0.3.0] - 2026-11-12

What a product with a gateway of its own needs to move onto AbpAi, the product the gateway came from first
(docs/moving-onto-abp-ai.md). A host on 0.2.0 that changes nothing keeps working as it did, once its migration adds
0.3.0's columns (their defaults keep what's there as it was).

### Added

- Requests: `AiRequest.SystemBlocks` (the Messages API's system blocks, with `cache_control`; they win over `System`) and
  `AiRequest.ProviderOptions` (a JSON object of keys the gateway doesn't set itself, such as `thinking` and
  `temperature`). `AiProviderCall` carries both and the whole `AiRequest` (`Request`), so demo responders and a host's
  providers see the purpose, account, scope, `About` and tools; `AiProviderCall.SystemText`, `AiMessages.SystemText`.
  Anthropic sends the blocks as they are and merges the options; the OpenAI-compatible provider joins the blocks' text
  into its system message and takes the options in its own shape. The estimate counts the blocks.
- Models with what they can do: `AiConnection.ModelSettings`, by the provider's model id, of `AiModelSettings` (`Name`,
  `Enabled`, `Tools`, `Images`, `StructuredOutput`, `ContextTokens`, `PriceSetAt`). A call names a model by its name or
  id; the router skips models that are off and chooses for tools, images (`AiMessages.HasImages`) and a schema
  (`AiNeeds`). `AiChoice.ModelName`, `Tools`, `Images`; `AiConnectionInput.ModelSettings` and
  `AiConnectionInfo.ModelSettings`.
- Model discovery: `IAiProvider.ListModelsAsync` (by default null, "can't list"), implemented by Anthropic
  (`GET /v1/models`), OpenAI-compatible (`GET {endpoint}/models`) and the demo model (`DemoProvider.ModelId`, `demo`);
  `AiAdminService.DiscoverModelsAsync` (adds what's found, each off) and `ProviderModelsAsync` (asks, for any source).
- Which site models a scope may use: `AiSite.ScopeAccess` (`AiScopeAccessModes.Open`, the default, or `Listed`), the
  entity `AiScopeAccess` (table `ai.scope_access`: `AllSiteModels`, `SiteModels` of `AiModelRef`, `MayConnect`),
  inherited down the scope chain; `AiAdminService.GetScopeAccessAsync`, `ListScopeAccessAsync`, `SetScopeAccessAsync`,
  `DeleteScopeAccessAsync` (site admins only); `AiSiteSettings.ScopeAccess`; `IAiDbContext.AiScopeAccess` (with a
  default, so a host's context needn't name it).
- Limits by what they count: `AiLimit.Measure` (`AiLimitMeasures`: `cost`, the default, `tokens`, `requests`), the period
  `minute`, and the kind `call-tokens` (no period: the most tokens one reply may have, on the site, a scope or an
  account; a call's `MaxTokens` is cut to the lowest before it's estimated, `AiLedger.CallTokensAsync`).
  `AiLimitRef.Measure`, `AiLimitInput.Measure`, `AiLimitInfo.Measure`, `AiCall.EstimatedTokens`,
  `AiUsageRecord.ReservedTokens`. Notices at 80% in every measure (not of a minute's rate).
- Connections the host keeps: `IAiConnectionSource` (`ListAsync` for a call's scope chain, `KeyAsync` only as a call
  goes out) and `AiConnectionDescriptor`; the default, `StoredAiConnections`, reads AbpAi's `connections` table. With a
  host's source, `AiAdminService.ListConnectionsAsync` lists the host's and creating, changing, deleting or discovering
  a connection is refused with `AiErrorCodes.HostConnections` (409 in the sample). `AiAdminService.KeepsConnections`.
- Provider kinds of a host's own may carry a prefix (`acme:bedrock`).
- The sample makes its tables with migrations (`AbpAi020`, `AbpAi030`), and a test migrates 0.2.0's tables with a site's
  rows in them. `scripts/check-names.sh`, in CI.

### Changed

- `AiRoute.Connection` is an `AiConnectionDescriptor` (was the `AiConnection` entity), and `AiRoute` says the model's name
  and what it can do. `AiRouter.ChooseAsync` takes `AiNeeds`; the overload with `bool structured` stays.
- `AiPrice` lives in `AbpAi.Contracts` (forwarded from `AbpAi`, so code built against 0.2.0 still finds it).
- `AiPeriods.All` holds `minute` and `AiLimitKinds.All` holds `call-tokens`; the limits' unique index holds the measure.
- A connection's key is read through the source after a call's reservation, so a refused call never decrypts it.
- An alias's target that names a model by its name is kept by its id.
- `AbpAiModule.Version` is `0.3.0` (0.2.0 said `0.1.0`).

### Fixed

- A usage row cuts a long purpose, alias, connection, provider, model or data class to its column, so the call is
  recorded with the name shortened instead of failing with a database error.

### Known gaps

Found moving the first product onto 0.3.0; each is worked around by that host and is for a later version:

- The demo provider streams text only in whole pieces: no citations, tool input in one delta, no thinking deltas, no
  pacing, and its model id is always `demo`. A host that needs the Messages API's full stream registers its own `demo`
  provider after AbpAi's (the last provider of a kind wins).
- A call refused over a limit keeps no usage row, and `AiUsageStates` has no refused state; `AiUsageService` has no
  refused or failed counts and no recent-calls list.
- `IAiNotices` is told at 80% only, not when a limit is reached.
- Model capabilities always decide which models may answer (`AiModelSettings.Images` defaults to false). A host whose
  own flags are advisory says every model can.
- `ConfigureAi` names the connections' key `PK_connections`, which clashes with a host's own `connections` table; such
  a host names it in its model (`HasName("PK_ai_connections")`).
- A scope's admins can't set an account's own limit through `AiAdminService`; a host where they may writes the table.
- `AiChoice.Provider` is the provider's kind, not the host's own name for the connection's type.
- An invalid request (no messages, `MaxTokens` not above 0) throws `ArgumentException` rather than refusing.
- The OpenAI-compatible provider drops `search_result` blocks from user content, and a provider error shows the raw
  response body rather than its `error.message`.

## [0.2.0] - 2026-11-10

The first release, at the same version as AbpGuard and AbpAgent.

### Added

- `AbpAi.Contracts`: `IAi` (`CompleteAsync`, `StreamAsync`, `ResolveAsync`), `AiRequest`, `AiReply`, `AiStreamEvent`,
  `AiChoice`, `AiRefusedException` (`no_model`, `over_limit`, `provider`, `data_not_allowed`) with `AiLimitRef`,
  `IAiProvider`, `IAiDemoResponder`, `AiMessages`, `AiDataClasses`, and the host's seams `IAiScopes`, `IAiRights`,
  `IAiAccounts`, `IAiNotices`.
- `AbpAi`: the gateway (`AiService`), aliases through the host's scope chain (`AiRouter`), the usage ledger with
  limits per scope, per person, per group and per account (`AiLedger`), data rules (`AiDataRules`), the admin API
  (`AiAdminService`), usage queries and CSV export (`AiUsageService`), the demo model's script (`AiScript`),
  providers for Anthropic, OpenAI-compatible APIs and the demo model, and housekeeping. Tables in schema `ai`.
- `AbpAi.Agents`: AbpAgent's `IAgentModels` on `IAi` (`AiAgentModels`, `AbpAiAgentsModule`, `IAiAgentCalls`), on
  `AbpAgent.Contracts` 0.2.0.
- A sample host (an organization's departments over projects) and its tests on PostgreSQL.
