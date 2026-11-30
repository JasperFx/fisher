using Fisher.Storage;
using JasperFx;
using Weasel.Sqlite.Tables;

namespace Fisher.Events.Schema;

/// <summary>
///     Weasel table definition for <c>fi_rebuild_queue</c>: the identities a rebuild by identity still has to fold,
///     in order (fisher#708, jasperfx#1321).
/// </summary>
/// <remarks>
///     <para>
///         <b>Storage only, in Fisher 2.0</b>, like <see cref="RebuildPlanTable" />: nothing writes it until
///         jasperfx#1321's rebuild is built. Marten's <c>mt_rebuild_queue</c> (marten#6212) and Polecat's
///         (polecat#1167) have the same columns.
///     </para>
///     <para>
///         One queue per (shard, tenant): the tenant carries the row under conjoined tenancy, and under a database per
///         tenant the file is the tenant. Keyed <c>(shard_name, tenant_id, ordinal)</c>, so a page of the queue is one
///         primary-key range. <c>stream_id</c> is one TEXT column for both stream identities, as on <c>fi_events</c>.
///     </para>
/// </remarks>
internal class RebuildQueueTable : Table
{
    public const string TableSuffix = "rebuild_queue";

    public RebuildQueueTable(EventGraph events)
        : base(FisherTableNaming.ObjectFor(events.DatabaseSchemaName, TableSuffix))
    {
        AddColumn("shard_name", "TEXT").NotNull().AsPrimaryKey();
        AddColumn(StorageConstants.TenantIdColumn, "TEXT").NotNull().AsPrimaryKey();
        AddColumn("ordinal", "INTEGER").NotNull().AsPrimaryKey();
        AddColumn("stream_id", "TEXT").NotNull();
        AddColumn("status", "TEXT").NotNull().DefaultValueByString("pending");
        AddColumn("attempts", "INTEGER").NotNull().DefaultValue(0);
        AddColumn("last_error", "TEXT").AllowNulls();
    }
}
