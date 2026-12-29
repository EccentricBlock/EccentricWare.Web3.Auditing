using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// The five fixed shapes a read can take. A first page is bounded by the range; a continuation starts after the cursor's position.
internal enum AuditQueryShape
{
    Point = 0,
    OperationFirst = 1,
    OperationAfter = 2,
    TimeFirst = 3,
    TimeAfter = 4,
}

// The delimited table and column names of one model, the columns in the order the decoder reads them, the record last.
internal sealed record AuditTableNames(string Table, IReadOnlyList<string> Columns);

// A command text and the values it takes, by their names, in the order they are to be added.
internal sealed record AuditStatement(string Text, IReadOnlyList<string> Parameters);

/// <summary>
/// The command texts of one model. A text is built from constants and the model's delimited names only: every value of a read is a
/// parameter, so no argument can become SQL.
/// </summary>
internal sealed class AuditReadPlan
{
    internal const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";
    internal const string PostgresProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private static readonly string[] Properties =
    [
        nameof(Web3AuditRecord.Scope), nameof(Web3AuditRecord.EventId), nameof(Web3AuditRecord.Producer), nameof(Web3AuditRecord.OperationId),
        nameof(Web3AuditRecord.ItemOrdinal), nameof(Web3AuditRecord.AttemptId), nameof(Web3AuditRecord.Kind), nameof(Web3AuditRecord.ObservedAtUnixMilliseconds),
        nameof(Web3AuditRecord.ParentEventId), nameof(Web3AuditRecord.Disposition), nameof(Web3AuditRecord.Outcome), nameof(Web3AuditRecord.ActionWithheld),
        nameof(Web3AuditRecord.ContentFingerprint), nameof(Web3AuditRecord.SchemaVersion), nameof(Web3AuditRecord.Record),
    ];

    private const int RecordColumn = 14;
    private const int Id = AuditFieldRules.MaxIdentifierUtf8Bytes;
    private const int Name = Web3AuditRecordConfiguration.NameLength;

    // The most bytes each column of Properties holds in a row the package writes; zero for a column that is not text.
    private static readonly int[] TextLimits =
    [
        Id, Id, Id, Id, 0, Id, Name, 0, Id, Name, Name, 0, Web3AuditRecordConfiguration.FingerprintLength, 0, AuditCanonicalParser.MaxRecordBytes,
    ];

    private readonly AuditStatement[] _rows;
    private readonly AuditStatement[] _events;

    private AuditReadPlan(bool postgres, AuditTableNames names)
    {
        Postgres = postgres;
        AuditQueryShape[] shapes = [AuditQueryShape.Point, AuditQueryShape.OperationFirst, AuditQueryShape.OperationAfter, AuditQueryShape.TimeFirst, AuditQueryShape.TimeAfter];
        _rows = [.. shapes.Select(shape => Build(shape, withRecord: false, names, postgres))];
        _events = [.. shapes.Select(shape => Build(shape, withRecord: true, names, postgres))];
    }

    internal bool Postgres { get; }

    internal AuditStatement Statement(AuditQueryShape shape, bool withRecord) => (withRecord ? _events : _rows)[(int)shape];

    // Only the two verified providers, told apart by name because the package references neither.
    internal static bool IsPostgres(string? providerName) => providerName switch
    {
        SqliteProvider => false,
        PostgresProvider => true,
        _ => throw new InvalidOperationException("EfAuditReader supports the SQLite and PostgreSQL providers only."),
    };

    internal static AuditReadPlan Create(DbContext context)
    {
        bool postgres = IsPostgres(context.Database.ProviderName);
        IEntityType entity = context.Model.FindEntityType(typeof(Web3AuditRecord))
            ?? throw new InvalidOperationException("The context's model does not include Web3AuditRecord. Call modelBuilder.AddWeb3Auditing() in OnModelCreating.");

        // The pages are read with the reader's own commands, which apply neither of these. Refusing is safer than silently reading
        // rows a host's filter would hide. A converter the host named shows on the property. A conversion declared by the provider type
        // alone, or added for a column type, is looked for on the reader's own columns alone: EF Core converts some types by default
        // (an enum, a Uri), and a host's own property of one is nothing the reader reads.
        if (entity.GetDeclaredQueryFilters().Count > 0
            || entity.GetProperties().Any(p => p.GetValueConverter() is not null)
            || Properties.Any(name => entity.FindProperty(name) is { } property
                && ColumnConverts(property.GetTypeMapping, property.ClrType, property.GetProviderClrType(), RuntimeFeature.IsDynamicCodeSupported)))
        {
            throw new InvalidOperationException("The reader does not apply query filters or value converters: Web3AuditRecord must be mapped without them.");
        }

        string table = entity.GetTableName() ?? throw new InvalidOperationException("Web3AuditRecord is not mapped to a table.");
        string? schema = entity.GetSchema();
        StoreObjectIdentifier store = StoreObjectIdentifier.Table(table, schema);
        ISqlGenerationHelper sql = context.GetService<ISqlGenerationHelper>();
        string[] columns =
        [
            .. Properties.Select(property => sql.DelimitIdentifier(
                entity.FindProperty(property)?.GetColumnName(store) ?? throw new InvalidOperationException("A property of Web3AuditRecord is not mapped to a column."))),
        ];
        return new AuditReadPlan(postgres, new AuditTableNames(sql.DelimitIdentifier(table, schema), columns));
    }

    // Whether the column is converted. The model itself holds a declared provider type, so one other than the property's own, or than
    // its nullable form, needs no type mapping. What EF Core adds for a column type shows on the mapping alone. A compiled model
    // generated without the Native AOT option stores none, and where code cannot be generated none can be built, which EF Core reports
    // as an InvalidOperationException: the column is then taken as unconverted, so that such a host can read.
    internal static bool ColumnConverts(Func<CoreTypeMapping> mapping, Type clrType, Type? providerType, bool dynamicCodeSupported)
    {
        if (providerType is not null && (Nullable.GetUnderlyingType(providerType) ?? providerType) != clrType)
        {
            return true;
        }

        try
        {
            return mapping().Converter is not null;
        }
        catch (InvalidOperationException) when (!dynamicCodeSupported)
        {
            return false;
        }
    }

    // Both providers compare row values, which follow each column's own collation as ORDER BY does. PostgreSQL takes positional
    // parameters, because Npgsql rewrites a text with named ones into a new string at every execution; SQLite takes the names.
    internal static AuditStatement Build(AuditQueryShape shape, bool withRecord, AuditTableNames names, bool postgres)
    {
        List<string> parameters = [];
        string P(string name)
        {
            parameters.Add(name);
            return postgres ? "$" + parameters.Count.ToString(CultureInfo.InvariantCulture) : name;
        }

        IReadOnlyList<string> c = names.Columns;
        string scope = c[0], eventId = c[1], operationId = c[3], item = c[4], observedAt = c[7];
        string select = string.Join(", ", c.Take(withRecord ? c.Count : c.Count - 1).Select((column, i) => Selected(column, i, postgres)));

        // The order is by the table's columns, named in full: a bare name could also be one of the names the select list gives.
        string byItem = $"ORDER BY {names.Table}.{item}, {names.Table}.{eventId}";
        string byTime = $"ORDER BY {names.Table}.{observedAt}, {names.Table}.{eventId}";
        string where = shape switch
        {
            AuditQueryShape.Point => $"{eventId} = {P("@event")}",
            AuditQueryShape.OperationFirst => $"{operationId} = {P("@operation")} AND {item} >= {P("@min")} AND {item} <= {P("@max")} {byItem}",
            AuditQueryShape.OperationAfter => $"{operationId} = {P("@operation")} AND ({item}, {eventId}) > ({P("@after")}, {P("@afterId")}) AND {item} <= {P("@max")} {byItem}",
            AuditQueryShape.TimeFirst => $"{observedAt} >= {P("@from")} AND {observedAt} < {P("@to")} {byTime}",

            // The lower bound stays, raised to the cursor's time: SQLite seeks by it and not by the row value.
            _ => $"{observedAt} >= {P("@from")} AND ({observedAt}, {eventId}) > ({P("@after")}, {P("@afterId")}) AND {observedAt} < {P("@to")} {byTime}",
        };

        // A point lookup is by the primary key, so its limit is part of the text and costs no parameter.
        string limit = shape == AuditQueryShape.Point ? "1" : P("@limit");
        string text = $"SELECT {select} FROM {names.Table} WHERE {scope} = {P("@scope")} AND {where} LIMIT {limit}";
        return new AuditStatement(text, parameters);
    }

    // What the select list takes for a column, so that a stored value of any size costs a read only a bounded amount.
    private static string Selected(string column, int position, bool postgres)
    {
        int limit = TextLimits[position];
        if (postgres)
        {
            // PostgreSQL's column types bound every text but the record, of which one character over the limit is taken. Npgsql
            // reads the column names into new strings at every execution and the decoder goes by position, so each is one letter.
            string value = position == RecordColumn
                ? string.Create(CultureInfo.InvariantCulture, $"substring({column} FROM 1 FOR {limit + 1})")
                : column;
            return value + " AS " + (char)('a' + position);
        }

        // SQLite bounds nothing. A longer value is replaced by an empty BLOB, which no text column may hold, so the decoder refuses
        // it. It is measured in bytes: SQLite's substr and length of a text stop at a NUL, which would hide what follows one. The
        // bytes are those of the database's encoding, and a UTF-16 text takes at most twice its UTF-8 bytes, so the bound is twice
        // the limit. The decoder holds the limit itself.
        return limit == 0 ? column : string.Create(CultureInfo.InvariantCulture, $"CASE WHEN length(CAST({column} AS BLOB)) > {2 * limit} THEN x'' ELSE {column} END");
    }
}
