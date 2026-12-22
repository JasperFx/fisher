using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;

namespace Fisher.Storage;

/// <summary>
///     Resolves an aggregate type's identity member and identity type.
/// </summary>
/// <remarks>
///     <para>
///         Marten and Polecat answer this question through <c>DocumentMapping</c>, which they need
///         anyway for document storage. Fisher has no document storage yet, and live aggregation only
///         needs the two facts below, so this stands alone until <c>DocumentMapping</c> lands — at
///         which point that type should resolve identity <em>through</em> here rather than beside it,
///         so the live-aggregation and snapshot paths cannot drift into disagreeing about what
///         <c>TId</c> is for a given aggregate.
///     </para>
///     <para>
///         Resolution itself is delegated to <see cref="DocumentIdentity" />, the same shared JasperFx
///         helper Polecat uses: an <c>[Identity]</c>-marked member first, then a case-insensitive
///         <c>Id</c> property, then an <c>Id</c> field.
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2070:UnrecognizedReflectionPattern",
    Justification =
        "Class-level: reflects over the aggregate type's public members to find its identity. Aggregate types are preserved at the AggregateStreamAsync<T> / projection registration boundary on the caller side.")]
internal static class AggregateIdentity
{
    private static readonly ConcurrentDictionary<Type, MemberInfo?> IdMembers = new();

    /// <summary>
    ///     The identity member of an aggregate type, or null when it has none.
    /// </summary>
    /// <remarks>
    ///     The predicate overload, not the default one: <c>DocumentIdentity</c>'s default accepts only
    ///     the four canonical scalars, and a strong-typed id is a wrapper around one. The overload
    ///     exists so a store can widen exactly this — see <see cref="StrongTypedId.IsSupportedIdType" />.
    /// </remarks>
    internal static MemberInfo? FindIdMember(Type aggregateType)
        => IdMembers.GetOrAdd(aggregateType,
            static type => DocumentIdentity.FindIdMember(type, StrongTypedId.IsSupportedIdType));

    /// <summary>
    ///     The identity type to close <see cref="Projections.SingleStreamProjection{TDoc,TId}" /> over
    ///     for <paramref name="aggregateType" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     An identity member is required even though live aggregation never reads one — it takes
    ///     <c>TId</c> from the stream. What needs it is JasperFx's source generator, which keys the
    ///     dispatcher it emits on <c>(TDoc, TId)</c> and skips a type it cannot resolve an identity for.
    ///     There is no runtime fallback for conventional <c>Apply</c> / <c>Create</c> dispatch, so
    ///     defaulting to the stream identity primitive here would only push the failure to
    ///     <c>AssembleAndAssertValidity</c> with a message about a missing generated dispatcher rather
    ///     than about the missing <c>Id</c> that actually caused it.
    ///     </para>
    ///     <para>
    ///     <see cref="BoundaryAggregateAttribute" /> is the one exemption, and it exists because a DCB
    ///     boundary aggregate is <em>defined</em> by spanning streams by tag rather than being keyed to
    ///     one — so "single stream aggregates need an Id" is telling its author to add a member their
    ///     model has no use for. The marker is the generator's own opt-in: it emits an
    ///     <c>IGeneratedSyncEvolver&lt;TDoc, string&gt;</c> for a marked identity-less type, so
    ///     <c>string</c> is the only answer that finds that dispatcher. It is vestigial — nothing on the
    ///     DCB path reads it — but it has to agree.
    ///     </para>
    /// </remarks>
    internal static Type ResolveIdType(Type aggregateType, StreamIdentity streamIdentity)
    {
        var streamIdType = streamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);

        var member = FindIdMember(aggregateType);

        if (member is null)
        {
            // A boundary aggregate has opted out of single-stream identity, so there is nothing to
            // resolve and typeof(string) is the answer the generator already committed to.
            if (IsBoundaryAggregate(aggregateType)) return typeof(string);

            throw new InvalidOperationException(
                $"Aggregate type '{aggregateType.FullName}' has no identity member. Single stream " +
                $"aggregates need a public {streamIdType.Name} member named 'Id', or one marked with " +
                "[Identity]. An aggregate reached only through a DCB tag boundary has no stream to be " +
                "keyed to — mark it [BoundaryAggregate] (JasperFx.Events.Aggregation), or use it as a boundary " +
                "in its own assembly so the source generator infers it, instead of giving it an identity it " +
                "has no use for.");
        }

        // Unwrap Nullable<T> so a `PublicId? Id` closes the projection over PublicId. The source
        // generator unwraps the same way; a mismatch here means the generated evolver would never be
        // matched to the runtime projection.
        var idType = MemberType(member);
        idType = Nullable.GetUnderlyingType(idType) ?? idType;

        // A wrapper is checked through the type it wraps, so a Guid-backed id on a string-identity
        // store fails here rather than at the first write. The wrapper itself is still what the
        // projection closes over — the generated dispatcher is keyed on it.
        var comparable = StrongTypedId.StoredTypeFor(idType);

        if ((comparable == typeof(Guid) || comparable == typeof(string)) && comparable != streamIdType)
        {
            throw new InvalidOperationException(
                $"Aggregate type '{aggregateType.FullName}' has an identity member '{member.Name}' of type " +
                $"{idType.Name}, but this event store is configured for {streamIdentity} stream identity. " +
                $"Single stream aggregates take their identity from the stream, so the two must agree.");
        }

        return idType;
    }

    /// <summary>
    ///     Assign the stream's identity to a freshly aggregated document, when the aggregate has a
    ///     settable identity member of a compatible type.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Live aggregation folds events without ever consulting the aggregate's own id, so an
    ///         aggregate whose <c>Create</c> method does not set <c>Id</c> would otherwise come back with a
    ///         default one. Marten and Polecat both backfill it here rather than in the aggregator.
    ///     </para>
    ///     <para>
    ///         <b>A strong-typed id is wrapped first</b> (fisher#426). The stream id is a raw Guid or
    ///         string, which a wrapper member cannot hold as-is, so it used to be skipped and the aggregate
    ///         came back with a default id from live aggregation, <c>FetchForWriting</c>,
    ///         <c>FetchManyForWriting</c> and <c>ProjectLatest</c> alike. Only a wrapper around the stream
    ///         id's own type is built, so a Guid is never turned into a string-backed id or the reverse —
    ///         the rule <c>FetchForWriting&lt;T, TId&gt;</c> refuses by.
    ///     </para>
    /// </remarks>
    internal static void TrySetIdentity(object aggregate, object streamId)
    {
        var member = FindIdMember(aggregate.GetType());

        switch (member)
        {
            case PropertyInfo { CanWrite: true } property when IdentityValueFor(property.PropertyType, streamId) is { } value:
                property.SetValue(aggregate, value);
                break;

            case FieldInfo { IsInitOnly: false } field when IdentityValueFor(field.FieldType, streamId) is { } value:
                field.SetValue(aggregate, value);
                break;
        }
    }

    /// <summary>
    ///     The stream id as a value an identity member of <paramref name="memberType" /> can hold, or null.
    /// </summary>
    /// <summary>
    ///     A stream id as a projection keyed by <paramref name="identityType" /> addresses it: the id itself, or a
    ///     strong-typed id wrapping it (fisher#629).
    /// </summary>
    internal static object ProjectedIdentityFor(Type identityType, object streamId)
        => IdentityValueFor(identityType, streamId) ?? streamId;

    private static object? IdentityValueFor(Type memberType, object streamId)
    {
        if (memberType.IsInstanceOfType(streamId))
        {
            return streamId;
        }

        var target = Nullable.GetUnderlyingType(memberType) ?? memberType;

        return StrongTypedId.TryResolve(target, out var wrapper) && wrapper.SimpleType == streamId.GetType()
            ? StrongTypedId.Wrap(wrapper, streamId)
            : null;
    }

    /// <summary>
    ///     Whether the aggregate type has opted out of single-stream identity: marked
    ///     <see cref="BoundaryAggregateAttribute" />, or inferred as a boundary aggregate by the source generator
    ///     from its use in its own assembly.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         fisher#788 (jasperfx#1454, marten#6362, polecat#1248): asked of JasperFx's
    ///         <see cref="BoundaryAggregates.IsBoundaryAggregate" /> rather than read off the attribute. Besides the
    ///         attribute, it answers true for a type the generator registered with
    ///         <see cref="GeneratedBoundaryAggregateAttribute" /> because the same assembly uses it as a DCB boundary
    ///         model (<c>FetchForWritingByTags&lt;T&gt;</c> / <c>AggregateByTagsAsync&lt;T&gt;</c> calls, an
    ///         <c>IEventBoundary&lt;T&gt;</c> parameter, a Wolverine <c>[DcbModel]</c> / <c>[BoundaryModel]</c> /
    ///         <c>[ReadDcbModel]</c>). The generator keyed that type's evolver on <c>string</c> too. Before, an
    ///         inferred boundary aggregate was resolved as an ordinary aggregate that needs an <c>Id</c>.
    ///     </para>
    ///     <para>
    ///         Not inherited: the attribute and the use are what make the generator emit an evolver, and it reads
    ///         them off the declaring type in its own compilation. A subclass that inherited the marker here would
    ///         resolve to <c>string</c> and then fail to find a dispatcher of its own.
    ///     </para>
    /// </remarks>
    private static bool IsBoundaryAggregate(Type aggregateType)
        => BoundaryAggregates.IsBoundaryAggregate(aggregateType);

    private static Type MemberType(MemberInfo member) => member switch
    {
        PropertyInfo property => property.PropertyType,
        FieldInfo field => field.FieldType,
        _ => throw new ArgumentOutOfRangeException(nameof(member),
            $"'{member.Name}' is neither a property nor a field.")
    };
}
