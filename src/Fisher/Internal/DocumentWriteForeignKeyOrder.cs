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
///         <b>The arranging is Weasel's</b> <see cref="ForeignKeyWriteOrder" /> (weasel#972, lifted from this class and
///         Polecat's, fisher#811). Fisher supplies what is movable, each operation's table, the tables a table
///         references, and the table as the conflict key.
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
        => ForeignKeyWriteOrder.Arrange(operations,
            isMovable: keyed,
            tableOf: operation => mappingFor(operation.DocumentType),
            references: mapping => mapping.ForeignKeys.Select(x => mappingFor(x.ReferencedType)).OfType<DocumentMapping>(),
            isDelete: operation => operation is IDeletion,
            conflictKey: operation => mappingFor(operation.DocumentType)!);

    private static bool keyed(IStorageOperation operation)
        => operation switch
        {
            IDeletion deletion => deletion.Id is not null,
            IDocumentStorageOperation => operation.Role() is OperationRole.Insert or OperationRole.Update
                or OperationRole.Upsert,
            _ => false
        };
}
