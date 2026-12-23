using System.Data.Common;
using System.Reflection;
using Fisher.Internal;
using JasperFx.Core.Reflection;
using Microsoft.Data.Sqlite;
using Weasel.Storage;

namespace Fisher.Storage;

/// <summary>
///     fisher#798: <c>last_modified</c> and <c>created_at</c>, bound to the save's one timestamp rather than computed
///     per statement.
/// </summary>
/// <remarks>
///     <para>
///         Both used to be SQLite's <c>strftime('now')</c>, which is fixed for one statement only. A save runs one
///         statement per document, so two documents written together could be stamped a millisecond apart, and a
///         <c>ModifiedBefore</c> / <c>CreatedBefore</c> at one of them could find the other. Marten reads PostgreSQL's
///         <c>transaction_timestamp()</c>, which is one value for the whole transaction; SQLite has no equivalent, so
///         the session takes the time once per save (<see cref="FisherSession.SaveTimestamp" />) and every document
///         write binds it.
///     </para>
///     <para>
///         A client-side binder (<c>?</c>), so the statement text is the same for every save and
///         <c>ReusedCommand</c> still prepares it once. <c>created_at</c> is written by the insert and kept by an
///         update: the upsert leaves it out of <c>do update set</c>, and the update statement assigns
///         <c>coalesce(created_at, ?)</c> (see <see cref="SqliteDocumentStorageDescriptorBuilder" />).
///     </para>
/// </remarks>
internal sealed class SaveTimestampBinder<TDoc> : IDocumentMetadataBinder<TDoc> where TDoc : notnull
{
    private readonly Action<TDoc, DateTimeOffset>? _setter;

    public SaveTimestampBinder(string columnName, MemberInfo? member)
    {
        ColumnName = columnName;
        if (member is not null)
        {
            _setter = LambdaBuilder.Setter<TDoc, DateTimeOffset>(member);
        }
    }

    public string ColumnName { get; }

    public string ValueSql => "?";

    public void BindParameter(DbParameter parameter, TDoc document, IStorageSession session)
    {
        parameter.Value = SqliteTimestamp.ToDatabaseValue(TimestampFor(session));
        if (parameter is SqliteParameter sqlite)
        {
            sqlite.SqliteType = SqliteType.Text;
        }
    }

    public void Apply(DbDataReader reader, int columnOrdinal, TDoc document, IStorageSession session)
    {
        if (_setter is null || reader.IsDBNull(columnOrdinal)) return;

        _setter(document, SqliteTimestamp.FromDatabaseValue(reader.GetString(columnOrdinal)));
    }

    public BulkColumnValue GetBulkValue(TDoc document)
        => new(SqliteTimestamp.ToDatabaseValue(SqliteTimestamp.NowToTheMillisecond()), StorageColumnType.String);

    internal static DateTimeOffset TimestampFor(IStorageSession session)
        => session is FisherSession fisher ? fisher.SaveTimestamp : SqliteTimestamp.NowToTheMillisecond();
}
