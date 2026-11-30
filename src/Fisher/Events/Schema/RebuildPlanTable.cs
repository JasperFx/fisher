using Fisher.Storage;
using JasperFx;
using Weasel.Sqlite.Tables;

namespace Fisher.Events.Schema;

/// <summary>
///     Weasel table definition for <c>fi_rebuild_plan</c>: one row per (shard, tenant) being rebuilt by identity
///     (fisher#708, jasperfx#1321).
/// </summary>
/// <remarks>
///     <para>
///         <b>Storage only, in Fisher 2.0.</b> Nothing writes it until the rebuild-by-identity of jasperfx#1321 is
///         built. It ships now so the schema change lands with the major (Marten's <c>mt_rebuild_plan</c>, marten#6212,
///         and Polecat's, polecat#1167, have the same columns). It is created with the rest of the event store's
///         schema and stays empty on a store that never rebuilds by identity.
///     </para>
///     <para>
///         The rebuild is offline and resumable: <c>ceiling</c> is the sequence captured once when the plan is seeded,
///         and <c>total</c> / <c>completed</c> / <c>failed</c> count identities, which is what lets a monitor read
///         progress and an ETA when the running node is down. The tenant is an empty string for a store-global plan, as
///         in <see cref="ProjectionFloorsTable" />, because SQLite treats NULLs in a primary key as distinct.
///     </para>
/// </remarks>
internal class RebuildPlanTable : Table
{
    public const string TableSuffix = "rebuild_plan";

    public RebuildPlanTable(EventGraph events)
        : base(FisherTableNaming.ObjectFor(events.DatabaseSchemaName, TableSuffix))
    {
        AddColumn("shard_name", "TEXT").NotNull().AsPrimaryKey();
        AddColumn(StorageConstants.TenantIdColumn, "TEXT").NotNull().AsPrimaryKey();
        AddColumn("ceiling", "INTEGER").NotNull();
        AddColumn("total", "INTEGER").NotNull().DefaultValue(0);
        AddColumn("completed", "INTEGER").NotNull().DefaultValue(0);
        AddColumn("failed", "INTEGER").NotNull().DefaultValue(0);
        AddColumn("status", "TEXT").NotNull();
        AddColumn("started_at", "TEXT").NotNull().DefaultValueByExpression(SqliteTimestamp.NowDefaultExpression);
        AddColumn("last_page_at", "TEXT").AllowNulls();
    }
}
