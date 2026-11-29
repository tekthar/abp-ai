using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.DependencyInjection;

namespace AbpDocuments;

// The SQL here is made of the host's own table and column names, quoted, and a model's name as a quoted literal.
#pragma warning disable EF1002, EF1003

/// <summary>
/// An HNSW index for each embedding model whose passages are many enough (<see cref="DocumentsOptions.VectorIndexFrom"/>):
/// partial, on that model's passages, and on their vectors cast to the model's size, so the planner uses it for a
/// search that casts the same way (<see cref="DocumentsSearch.Nearest"/>). Made concurrently, so search and reading go
/// on while it's built; one left invalid by a stop is made again. The worker asks for them under its models' lock.
/// </summary>
public class DocumentsVectorIndexes(DocumentsDb documentsDb, IOptions<DocumentsOptions> options, ILogger<DocumentsVectorIndexes> logger) : ITransientDependency
{
    /// <summary>How long one index may take to build.</summary>
    public static readonly TimeSpan BuildTimeout = TimeSpan.FromHours(2);

    private static int _iterative = -1;

    /// <summary>An index's name for a model's passages: the table's, <c>hnsw</c>, and a hash of the model's name.</summary>
    public static string NameOf(string table, string model)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model)))[..12];
        return $"ix_{(table.Length <= 30 ? table : table[..30])}_hnsw_{hash}";
    }

    /// <summary>Makes the indexes that are due; how many were made.</summary>
    public async Task<int> EnsureAsync(CancellationToken cancellationToken)
    {
        int from = options.Value.VectorIndexFrom;
        if (from <= 0)
        {
            return 0;
        }

        return await documentsDb.RunAsync(async db =>
        {
            (string schema, string table, string embedding, string model) = Names(db);
            string qualified = $"{Quote(schema)}.{Quote(table)}";
            List<string> due = await db.DocumentPassages.AsNoTracking().Where(p => p.Model != null && p.Embedding != null)
                .GroupBy(p => p.Model!).Where(g => g.Count() >= from).Select(g => g.Key).ToListAsync(cancellationToken);
            int made = 0;
            // A name with braces would read as a parameter in raw SQL: its passages stay exact.
            foreach (string name in due.Where(n => !n.Contains('{', StringComparison.Ordinal) && !n.Contains('}', StringComparison.Ordinal)))
            {
                int dimensions = await db.Database.SqlQueryRaw<int>(
                        $"SELECT array_length({Quote(embedding)}, 1) AS \"Value\" FROM {qualified} WHERE {Quote(model)} = {{0}} AND {Quote(embedding)} IS NOT NULL LIMIT 1", name)
                    .FirstOrDefaultAsync(cancellationToken);
                if (dimensions <= 0 || dimensions > DocumentsLimits.MaxIndexedDimensions)
                {
                    continue; // pgvector's HNSW takes vectors of at most 2,000: those stay exact.
                }

                string index = NameOf(table, name);
                List<int> valid = await db.Database.SqlQueryRaw<int>(
                        "SELECT CASE WHEN i.indisvalid THEN 1 ELSE 0 END AS \"Value\" FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid "
                        + "JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = {0} AND n.nspname = {1}", index, schema)
                    .ToListAsync(cancellationToken);
                if (valid is [1])
                {
                    continue;
                }

                db.Database.SetCommandTimeout(BuildTimeout);
                if (valid.Count > 0)
                {
                    // Left invalid by a build that stopped.
                    await db.Database.ExecuteSqlRawAsync($"DROP INDEX CONCURRENTLY IF EXISTS {Quote(schema)}.{Quote(index)}", cancellationToken);
                }

                logger.LogInformation("Making an HNSW index for {Model}'s passages ({Dimensions} dimensions).", name, dimensions);
                await db.Database.ExecuteSqlRawAsync(
                    $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {Quote(index)} ON {qualified} USING hnsw (({Quote(embedding)}::vector({dimensions})) vector_cosine_ops) "
                    + $"WHERE {Quote(model)} = {Literal(name)}", cancellationToken);
                made++;
            }

            return made;
        }, cancellationToken: cancellationToken);
    }

    /// <summary>Whether the database's pgvector goes on scanning an HNSW index until enough candidates are kept (0.8 or later).</summary>
    internal static async Task<bool> IterativeScansAsync(IDocumentsDbContext db, CancellationToken ct)
    {
        if (_iterative < 0)
        {
            string? version = await db.Database.SqlQueryRaw<string>("SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'").FirstOrDefaultAsync(ct);
            _iterative = version is not null && Version.TryParse(version, out Version? v) && v >= new Version(0, 8) ? 1 : 0;
        }

        return _iterative == 1;
    }

    /// <summary>The passages' table and columns as the host's model names them.</summary>
    internal static (string Schema, string Table, string Embedding, string Model) Names(IDocumentsDbContext db)
    {
        IEntityType type = ((DbContext)db).Model.FindEntityType(typeof(DocumentPassage)) ?? throw new InvalidOperationException("The context has no passages.");
        string table = type.GetTableName()!;
        string schema = type.GetSchema() ?? "public";
        StoreObjectIdentifier store = StoreObjectIdentifier.Table(table, type.GetSchema());
        return (schema, table, type.FindProperty(nameof(DocumentPassage.Embedding))!.GetColumnName(store)!,
            type.FindProperty(nameof(DocumentPassage.Model))!.GetColumnName(store)!);
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
