using Fisher.Storage;
using Weasel.Core;
using Weasel.Storage;
using IStorageOperation = Weasel.Storage.IStorageOperation;

namespace Fisher.Internal;

/// <summary>
///     fisher#797: the order a save sends its document writes in, so a foreign key between two document tables is
///     never violated inside one <c>SaveChangesAsync()</c>: a referenced document is written before what references
///     it, and deleted after it. Marten's unit of work sorts the same way, and Polecat's <c>DocumentWriteForeignKeyOrder</c>
///     (polecat#1255) is the model this follows.
/// </summary>
/// <remarks>
///     <para>
///         <b>What it moves.</b> Only a contiguous run of single-document writes (an insert, update, upsert or
///         overwrite) and deletes by id, and only a run that touches two or more tables with a foreign key between
///         them. Anything else (a patch, a <c>DeleteWhere</c>, an event or natural key operation) is a fence no write
///         is moved across, because it may read what an earlier write left.
///     </para>
///     <para>
///         <b>The order.</b> The run's deletes first, the referencing tables' before the tables they reference, then
///         its writes, the referenced tables' first. Within one table, and between tables with no foreign key either
///         way, the queue order stands: the sort is stable. Fisher refuses a foreign key from a type to itself, so a
///         table never references itself here.
///     </para>
///     <para>
///         <b>When it leaves the run alone.</b> When one table is both written and deleted in the run, because moving
///         its deletes ahead of its writes could change what the save leaves behind (Polecat compares document ids;
///         Fisher's operations carry no untyped id for a write, so the table is the unit), and when the tables'
///         foreign keys form a cycle, which no order satisfies.
///     </para>
///     <para>
///         The queue itself is not reordered, only the list the batch is executed from, so a retried save starts from
///         the order the caller queued.
///     </para>
/// </remarks>
internal static class DocumentWriteForeignKeyOrder
{
    public static IReadOnlyList<IStorageOperation> Arrange(IReadOnlyList<IStorageOperation> operations,
        Func<Type, DocumentMapping?> mappingFor)
    {
        if (operations.Count < 2) return operations;

        List<IStorageOperation>? arranged = null;

        var start = 0;
        while (start < operations.Count)
        {
            if (!keyed(operations[start]))
            {
                start++;
                continue;
            }

            var end = start + 1;
            while (end < operations.Count && keyed(operations[end])) end++;

            if (end - start > 1 && ordered(operations, start, end, mappingFor) is { } inOrder)
            {
                arranged ??= [.. operations];
                for (var i = 0; i < inOrder.Length; i++) arranged[start + i] = inOrder[i];
            }

            start = end;
        }

        return arranged ?? operations;
    }

    private static bool isDelete(IStorageOperation operation) => operation is IDeletion;

    private static bool keyed(IStorageOperation operation)
        => operation switch
        {
            IDeletion deletion => deletion.Id is not null,
            IDocumentStorageOperation => operation.Role() is OperationRole.Insert or OperationRole.Update
                or OperationRole.Upsert,
            _ => false
        };

    /// <summary>
    ///     The run [start, end) in foreign key order, or null when it needs none or must be left as queued.
    /// </summary>
    private static IStorageOperation[]? ordered(IReadOnlyList<IStorageOperation> operations, int start, int end,
        Func<Type, DocumentMapping?> mappingFor)
    {
        // The run's tables, in the order they first appear. A sub-class shares its root's mapping, and so its table.
        var tables = new List<DocumentMapping>();
        var tableOf = new DocumentMapping[end - start];
        for (var i = start; i < end; i++)
        {
            if (mappingFor(operations[i].DocumentType) is not { } mapping) return null;
            tableOf[i - start] = mapping;
            if (!tables.Contains(mapping)) tables.Add(mapping);
        }

        if (tables.Count < 2) return null;

        // What each table references among the run's other tables
        var references = new Dictionary<DocumentMapping, List<DocumentMapping>>();
        var anyReference = false;
        foreach (var table in tables)
        {
            var referenced = new List<DocumentMapping>();
            foreach (var foreignKey in table.ForeignKeys)
            {
                if (mappingFor(foreignKey.ReferencedType) is not { } target) continue;
                if (ReferenceEquals(target, table) || !tables.Contains(target) || referenced.Contains(target)) continue;
                referenced.Add(target);
            }

            references[table] = referenced;
            anyReference |= referenced.Count > 0;
        }

        if (!anyReference) return null;

        if (rank(tables, references) is not { } ranks) return null;

        // A table both written and deleted in the run keeps the run as queued
        var written = new HashSet<DocumentMapping>();
        var deleted = new HashSet<DocumentMapping>();
        for (var i = start; i < end; i++)
        {
            (isDelete(operations[i]) ? deleted : written).Add(tableOf[i - start]);
        }

        if (written.Overlaps(deleted)) return null;

        // Deletes first, referencing tables before referenced ones; then writes, referenced tables first
        int sortKey(int index)
        {
            var table = tableOf[index - start];
            return isDelete(operations[index]) ? -1 - ranks[table] : ranks[table];
        }

        var indexes = Enumerable.Range(start, end - start).ToArray();
        var sorted = indexes.OrderBy(sortKey).ToArray(); // OrderBy is stable

        if (sorted.SequenceEqual(indexes)) return null;

        return sorted.Select(i => operations[i]).ToArray();
    }

    /// <summary>
    ///     Each table's place in an order where every table comes after the tables it references, or null for a cycle.
    ///     Ties keep the order the tables first appeared in.
    /// </summary>
    private static Dictionary<DocumentMapping, int>? rank(List<DocumentMapping> tables,
        Dictionary<DocumentMapping, List<DocumentMapping>> references)
    {
        var ranks = new Dictionary<DocumentMapping, int>();
        var visiting = new HashSet<DocumentMapping>();
        var next = 0;

        bool visit(DocumentMapping table)
        {
            if (ranks.ContainsKey(table)) return true;
            if (!visiting.Add(table)) return false; // a cycle

            foreach (var referenced in references[table])
            {
                if (!visit(referenced)) return false;
            }

            visiting.Remove(table);
            ranks[table] = next++;
            return true;
        }

        foreach (var table in tables)
        {
            if (!visit(table)) return null;
        }

        return ranks;
    }
}
