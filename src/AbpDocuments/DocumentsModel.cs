using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using Volo.Abp.Data;
using Volo.Abp.DependencyInjection;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.Uow;

namespace AbpDocuments;

/// <summary>
/// The package's tables, as the host has them in its own context: the host's migrations make them (and the
/// <c>vector</c> extension), and its context says it replaces this one (<c>[ReplaceDbContext(typeof(IDocumentsDbContext))]</c>).
/// A host's <see cref="IDocumentsFilter"/> gets this same context, so it reaches its own tables in the same query.
/// </summary>
[ConnectionStringName("Default")]
public interface IDocumentsDbContext : IEfCoreDbContext
{
    DbSet<Document> Documents { get; }

    DbSet<DocumentPage> DocumentPages { get; }

    DbSet<DocumentPassage> DocumentPassages { get; }

    DbSet<DocumentFigure> DocumentFigures { get; }

    DbSet<DocumentNote> DocumentNotes { get; }
}

/// <summary>The tables' names, for a host that wants its own.</summary>
public sealed record DocumentsTables(string Documents = "documents", string Pages = "pages", string Passages = "passages", string Figures = "figures",
    string Notes = "notes");

/// <summary>The package's model: <c>builder.ConfigureDocuments()</c> in a host context's <c>OnModelCreating</c>.</summary>
public static class DocumentsModel
{
    /// <summary>The package's schema, apart from any host's, unless the host names its own.</summary>
    public const string Schema = "documents";

    public static void ConfigureDocuments(this ModelBuilder builder, string? schema = Schema, DocumentsTables? tables = null)
    {
        tables ??= new DocumentsTables();
        // pgvector, for comparing vectors (cosine_distance): the host's migration makes it before the tables.
        builder.HasPostgresExtension("vector");

        builder.Entity<Document>(b =>
        {
            b.ToTable(tables.Documents, schema);
            b.HasKey(d => d.Id);
            b.Property(d => d.Id).ValueGeneratedNever();
            b.HasIndex(d => new { d.Source, d.SourceKey }).IsUnique();
            b.HasIndex(d => new { d.ScopeId, d.AddedAt });
            b.HasIndex(d => d.Status);
            b.HasIndex(d => d.AddedBy);
            b.Property(d => d.Source).HasMaxLength(64).IsRequired();
            b.Property(d => d.SourceKey).HasMaxLength(256).IsRequired();
            b.Property(d => d.SourceVersion).HasMaxLength(128);
            b.Property(d => d.OwnerKind).HasMaxLength(64);
            b.Property(d => d.OwnerId).HasMaxLength(256);
            b.Property(d => d.Name).HasMaxLength(DocumentsLimits.NameLength).IsRequired();
            b.Property(d => d.Kind).HasMaxLength(16).IsRequired();
            b.Property(d => d.Sha256).HasMaxLength(64).IsRequired();
            b.Property(d => d.DataClass).HasMaxLength(64).IsRequired();
            b.Property(d => d.Status).HasMaxLength(16).IsRequired();
            b.Property(d => d.Work).HasMaxLength(16).IsRequired();
            b.Property(d => d.Problem).HasMaxLength(2000);
            b.Property(d => d.Model).HasMaxLength(256);
            b.Property(d => d.Stamp).IsConcurrencyToken();
        });

        builder.Entity<DocumentPage>(b =>
        {
            b.ToTable(tables.Pages, schema);
            b.HasKey(p => new { p.DocumentId, p.Number });
            b.Property(p => p.Text).IsRequired();
            b.HasOne<Document>().WithMany().HasForeignKey(p => p.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentFigure>(b =>
        {
            b.ToTable(tables.Figures, schema);
            b.HasKey(f => f.Id);
            b.Property(f => f.Id).ValueGeneratedNever();
            b.HasIndex(f => new { f.DocumentId, f.Page, f.Number });
            b.Property(f => f.Label).HasMaxLength(100).IsRequired();
            b.Property(f => f.Box).HasColumnType("real[]");
            b.Property(f => f.Caption).HasMaxLength(DocumentsLimits.CaptionLength);
            b.Property(f => f.ContentType).HasMaxLength(64).IsRequired();
            b.Property(f => f.Kind).HasMaxLength(16);
            b.Property(f => f.Description).HasMaxLength(DocumentsLimits.DescriptionLength);
            b.Property(f => f.TextInside).HasMaxLength(DocumentsLimits.DescriptionLength);
            b.Property(f => f.DescribedBy).HasMaxLength(256);
            b.Property(f => f.Problem).HasMaxLength(500);
            b.HasOne<Document>().WithMany().HasForeignKey(f => f.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentNote>(b =>
        {
            b.ToTable(tables.Notes, schema);
            b.HasKey(n => n.Id);
            b.Property(n => n.Id).ValueGeneratedNever();
            b.HasIndex(n => new { n.DocumentId, n.Page });
            b.HasIndex(n => n.AuthorId);
            b.Property(n => n.Boxes).HasColumnType("real[]");
            b.Property(n => n.Quote).HasMaxLength(DocumentsLimits.QuoteLength);
            b.Property(n => n.Text).HasMaxLength(DocumentsLimits.NoteLength).IsRequired();
            b.HasOne<Document>().WithMany().HasForeignKey(n => n.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentPassage>(b =>
        {
            b.ToTable(tables.Passages, schema);
            b.HasKey(p => p.Id);
            b.Property(p => p.Id).ValueGeneratedNever();
            b.HasIndex(p => new { p.DocumentId, p.Ordinal });
            b.HasIndex(p => p.Model);
            // Named here, whatever the host's naming, since the generated search column reads them.
            b.Property(p => p.Heading).HasColumnName("Heading").HasMaxLength(500);
            b.Property(p => p.Text).HasColumnName("Text").IsRequired();
            b.Property(p => p.SourceVersion).HasMaxLength(128);
            b.Property(p => p.Model).HasMaxLength(256);
            b.Property(p => p.Embedding).HasColumnType("real[]");
            b.Property(p => p.Boxes).HasColumnType("real[]");
            b.Property(p => p.Search).HasColumnType("tsvector").HasComputedColumnSql(SearchSql, stored: true);
            b.HasIndex(p => p.Search).HasMethod("GIN");
            b.HasOne<Document>().WithMany().HasForeignKey(p => p.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        // pgvector's cosine distance operator (<=>), which an HNSW index with vector_cosine_ops serves: both sides cast
        // to vector, or to vector(N) when the size is given as a constant, as the index on a model's passages is made.
        builder.HasDbFunction(typeof(DocumentsSql).GetMethod(nameof(DocumentsSql.CosineDistance), [typeof(float[]), typeof(float[])])!)
            .HasTranslation(args => Distance(args[0], args[1], null));
        builder.HasDbFunction(typeof(DocumentsSql).GetMethod(nameof(DocumentsSql.CosineDistance), [typeof(float[]), typeof(float[]), typeof(int)])!)
            .HasTranslation(args => Distance(args[0], args[1], args[2] is SqlConstantExpression { Value: int n } && n > 0 ? n : null));
    }

    // Npgsql's own expression for an operator it doesn't know (pgvector's), as Pgvector.EntityFrameworkCore makes it.
#pragma warning disable EF1001
    private static PgUnknownBinaryExpression Distance(SqlExpression a, SqlExpression b, int? dimensions) =>
        new(AsVector(a, dimensions), AsVector(b, dimensions), "<=>", typeof(double), new DoubleTypeMapping("double precision", DbType.Double));
#pragma warning restore EF1001

    /// <summary>
    /// A passage's words: its heading (weighted A) and its text, each in the <c>simple</c> (codes, numbers, names),
    /// <c>english</c> and <c>arabic</c> configurations, Arabic made one form (<see cref="ArabicText.Sql"/>) first.
    /// </summary>
    internal static readonly string SearchSql =
        "setweight(" + Vectors("coalesce(\"Heading\", '')") + ", 'A') || " + Vectors("\"Text\"");

    private static string Vectors(string column)
    {
        string plain = ArabicText.Sql(column);
        return $"(to_tsvector('simple'::regconfig, {plain}) || to_tsvector('english'::regconfig, {column}) || to_tsvector('arabic'::regconfig, {plain}))";
    }

    private static SqlExpression AsVector(SqlExpression operand, int? dimensions) =>
        new SqlUnaryExpression(ExpressionType.Convert, operand, typeof(float[]), dimensions is { } n ? new VectorCast($"vector({n})") : VectorCast.Instance);

    /// <summary>The type a <c>real[]</c> is compared as: pgvector's <c>vector</c> (or <c>vector(N)</c>), for a cast in SQL only.</summary>
    private sealed class VectorCast : RelationalTypeMapping
    {
        public static readonly VectorCast Instance = new("vector");

        public VectorCast(string storeType)
            : base(storeType, typeof(float[]))
        {
        }

        private VectorCast(RelationalTypeMappingParameters parameters)
            : base(parameters)
        {
        }

        protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new VectorCast(parameters);
    }
}

/// <summary>Functions that run in the database, in a query's LINQ.</summary>
public static class DocumentsSql
{
    /// <summary>pgvector's cosine distance between two vectors kept as <c>real[]</c> (0 the same, 2 opposite). Both must be one size.</summary>
    public static double CosineDistance(float[] a, float[] b) =>
        throw new InvalidOperationException("CosineDistance runs in the database, in a query.");

    /// <summary>
    /// The same, both cast to <c>vector(dimensions)</c> when the size is a constant in the query's expression (a
    /// captured variable becomes a parameter, and the cast is a bare <c>vector</c>): <see cref="DistanceTo"/> makes it
    /// so. That is the cast an HNSW index on that size's vectors is made with, so the planner may use it.
    /// </summary>
    public static double CosineDistance(float[] a, float[] b, int dimensions) =>
        throw new InvalidOperationException("CosineDistance runs in the database, in a query.");

    /// <summary>
    /// A passage's distance to a vector, its size a constant in the SQL (<c>::vector(N) &lt;=&gt; @q::vector(N)</c>) and
    /// the vector a parameter: for an <c>OrderBy</c> an HNSW index serves.
    /// </summary>
    public static Expression<Func<DocumentPassage, double>> DistanceTo(float[] vector) => WithSize<Func<DocumentPassage, double>>(
        (p, v, n) => CosineDistance(p.Embedding!, v, n), vector);

    /// <summary>A passage's id and its distance to a vector, as <see cref="DistanceTo"/>, for a <c>Select</c>.</summary>
    public static Expression<Func<DocumentPassage, (Guid Id, double Distance)>> IdAndDistanceTo(float[] vector) =>
        WithSize<Func<DocumentPassage, (Guid, double)>>((p, v, n) => new ValueTuple<Guid, double>(p.Id, CosineDistance(p.Embedding!, v, n)), vector);

    private static Expression<T> WithSize<T>(LambdaExpression shape, float[] vector)
    {
        Expression<Func<float[]>> captured = () => vector;
        Expression body = new Swap(shape.Parameters[1], captured.Body).Visit(new Swap(shape.Parameters[2], Expression.Constant(vector.Length)).Visit(shape.Body));
        return Expression.Lambda<T>(body, shape.Parameters[0]);
    }

    private static Expression<T> WithSize<T>(Expression<Func<DocumentPassage, float[], int, double>> shape, float[] vector) where T : Delegate =>
        WithSize<T>((LambdaExpression)shape, vector);

    private static Expression<T> WithSize<T>(Expression<Func<DocumentPassage, float[], int, (Guid, double)>> shape, float[] vector) where T : Delegate =>
        WithSize<T>((LambdaExpression)shape, vector);

    private sealed class Swap(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}

/// <summary>Arabic in one form for search: no diacritics or tatweel, one alef, yaa for alef maqsura, haa for taa marbuta.</summary>
public static class ArabicText
{
    // Fathatan to sukun, the small marks after them, superscript alef, and tatweel.
    private const string Marks = "ً-ٰٟـ";
    private const string From = "أإآٱىة";
    private const string To = "اااايه";

    /// <summary>The text in one form, as the database makes it for search.</summary>
    public static string Normalize(string text)
    {
        System.Text.StringBuilder sb = new(text.Length);
        foreach (char c in text.Normalize(System.Text.NormalizationForm.FormKC))
        {
            if (c is >= 'ً' and <= 'ٟ' or 'ٰ' or 'ـ')
            {
                continue;
            }

            int i = From.IndexOf(c, StringComparison.Ordinal);
            sb.Append(i >= 0 ? To[i] : c);
        }

        return sb.ToString();
    }

    /// <summary>The same in SQL, for a column (immutable, so a generated column may use it).</summary>
    internal static string Sql(string column) => $"translate(regexp_replace({column}, '[{Marks}]', '', 'g'), '{From}', '{To}')";
}

/// <summary>Runs the package's work in a unit of work of its own, so nothing it does waits on a caller's transaction.</summary>
public class DocumentsDb(IUnitOfWorkManager unitOfWorkManager, IDbContextProvider<IDocumentsDbContext> provider) : ITransientDependency
{
#pragma warning disable CA1068
    public async Task<T> RunAsync<T>(Func<IDocumentsDbContext, Task<T>> work, bool isTransactional = false, CancellationToken cancellationToken = default)
    {
        using IUnitOfWork uow = unitOfWorkManager.Begin(requiresNew: true, isTransactional: isTransactional);
        IDocumentsDbContext db = await provider.GetDbContextAsync();
        T result = await work(db);
        await uow.CompleteAsync(cancellationToken);
        return result;
    }

    public Task RunAsync(Func<IDocumentsDbContext, Task> work, bool isTransactional = false, CancellationToken cancellationToken = default) =>
        RunAsync<bool>(async db => { await work(db); return true; }, isTransactional, cancellationToken);
#pragma warning restore CA1068
}
