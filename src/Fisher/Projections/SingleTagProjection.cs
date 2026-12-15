using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace Fisher.Projections;

/// <summary>
///     jasperfx#1420: one document per value of the DCB tag type <typeparamref name="TTag" />, keyed by
///     <typeparamref name="TId" />, the simple value the tag wraps. Every event carrying a tag of that type folds into the
///     document the tag value names, whichever stream the event was appended to. Write <c>Apply</c> / <c>Create</c> /
///     <c>ShouldDelete</c> / <c>Evolve</c> as on any aggregation, or let a self-aggregating document fold itself.
/// </summary>
/// <example>
///     <code>
/// // Room is keyed by the int inside its RoomNumber tag
/// public class RoomProjection : SingleTagProjection&lt;Room, RoomNumber, int&gt;
/// {
///     public Room Create(RoomBooked e) =&gt; new() { Nights = e.Nights };
///     public void Apply(RoomCleaned e, Room room) =&gt; room.Cleanings++;
/// }
/// </code>
/// </example>
/// <remarks>
///     <para>
///         A <see cref="MultiStreamProjection{TDoc,TId}" /> whose only grouping rule is
///         <c>IdentityFromTag&lt;TTag&gt;()</c>, declared by its constructor, as in Marten 10.2 and Polecat 6.2. The tag
///         type has to be registered (<c>opts.Events.RegisterTagType&lt;TTag&gt;()</c>, or discovered), and an event
///         tagged with several values folds into each of their documents. The Solo daemon can rebuild, park and replay
///         one document by its tag.
///     </para>
///     <para>
///         Rebuild one tag value's document with <see cref="AdvancedOperations.RebuildSingleTagAsync{T}" />.
///     </para>
///     <para>
///         Use <see cref="SingleTagProjection{TDoc,TTag}" /> when the document's identity is the tag itself, which Fisher
///         allows for a tag type that is a strong-typed identifier.
///     </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "Generic type arguments flow in from projection registration and are preserved at that boundary, as for MultiStreamProjection.")]
public class SingleTagProjection<TDoc, TTag, TId> : MultiStreamProjection<TDoc, TId>,
    ISingleTagProjection<IDocumentSession>
    where TDoc : notnull
    where TTag : notnull
    where TId : notnull
{
    // Refuses a TId that is neither the tag nor the value it wraps
    private readonly SingleTagIdentity<TTag, TId> _identity = new();

    /// <summary>Group every event by its <typeparamref name="TTag" /> tag.</summary>
    public SingleTagProjection()
    {
        IdentityFromTag<TTag>();
    }

    /// <inheritdoc />
    Type ISingleTagProjection.TagType => typeof(TTag);

    /// <inheritdoc />
    Type ISingleTagProjection.DocumentType => typeof(TDoc);

    /// <inheritdoc />
    Type ISingleTagProjection.IdentityType => typeof(TId);

    /// <inheritdoc />
    object ISingleTagProjection.ToIdentity(object tagValue) => _identity.ToIdentity(tagValue, Name);

    /// <inheritdoc />
    Task<ActionType> ISingleTagProjection<IDocumentSession>.RebuildIdentityAsync(IDocumentSession operations,
        string tenantId, object tagValue, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => RefoldIdentityAsync(operations, tenantId, _identity.ToIdentity(tagValue, Name), events, cancellation);
}

/// <summary>
///     jasperfx#1420: one document per value of the DCB tag type <typeparamref name="TTag" />, keyed by the tag itself
///     (a document with <c>public RoomNumber Id</c>). Every event carrying a tag of that type folds into the document the
///     tag value names, whichever stream the event was appended to.
/// </summary>
/// <remarks>
///     The tag type has to be a strong-typed identifier Fisher can key a document by. Use
///     <see cref="SingleTagProjection{TDoc,TTag,TId}" /> to key the document by the simple value the tag wraps.
/// </remarks>
public class SingleTagProjection<TDoc, TTag> : SingleTagProjection<TDoc, TTag, TTag>
    where TDoc : notnull
    where TTag : notnull;

/// <summary>
///     jasperfx#1420: what <c>Snapshot&lt;T&gt;()</c> registers for a document marked
///     <see cref="AggregateByTagAttribute" />: the <see cref="SingleTagProjection{TDoc,TTag,TId}" /> closed over the
///     document's identity member, so the document folds itself from every event carrying its tag.
/// </summary>
internal static class AggregateByTagProjections
{
    internal static AggregateByTagAttribute? FindAttribute(Type documentType)
        => documentType.GetCustomAttribute<AggregateByTagAttribute>(false);

    /// <summary>
    ///     The single-tag projection for an <c>[AggregateByTag]</c> document, keyed by its identity member.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>The identity member is required.</b> jasperfx#1420 lets a store key an identity-less document by its
    ///         tag; every Fisher document needs an identity member, so Fisher refuses one by name, as Polecat does.
    ///     </para>
    ///     <para>
    ///         <b>Closed reflectively, so it needs the JIT.</b> The tag type is an attribute argument, never a generic
    ///         one, so a Native AOT image has nothing to close <c>SingleTagProjection&lt;,,&gt;</c> with. There it is
    ///         refused by name, pointing at <c>Projections.Add(new SingleTagProjection&lt;TDoc, TTag, TId&gt;(), ...)</c>,
    ///         which closes it statically.
    ///     </para>
    /// </remarks>
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Refused by name in a Native AOT image before MakeGenericType is reached; see the remarks.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Document and tag types flow in from Snapshot<T>() / [AggregateByTag] and are preserved at the projection-registration boundary.")]
    internal static ProjectionBase Build(Type documentType, Type tagType)
    {
        var member = Storage.AggregateIdentity.FindIdMember(documentType);
        if (member is null)
        {
            throw new InvalidProjectionException(
                $"{documentType.FullNameInCode()} is marked [AggregateByTag(typeof({tagType.NameInCode()}))], but it has no identity member. "
                + $"Fisher needs one on every document: add an 'Id' of the type {tagType.NameInCode()} wraps (or of {tagType.NameInCode()} itself, if it is a strong-typed identifier).");
        }

        var identityType = member switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => throw new InvalidOperationException($"Unexpected identity member {member.Name}.")
        };
        identityType = Nullable.GetUnderlyingType(identityType) ?? identityType;

        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new NotSupportedException(
                $"Fisher cannot build the single-tag projection for [AggregateByTag] document '{documentType.FullName}' in a "
                + "Native AOT image, because its tag type is an attribute argument rather than a generic one. Register it with "
                + $"Projections.Add(new SingleTagProjection<{documentType.Name}, {tagType.Name}, {identityType.Name}>(), lifecycle) instead.");
        }

        try
        {
            return typeof(SingleTagProjection<,,>).CloseAndBuildAs<ProjectionBase>(documentType, tagType, identityType);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            // An identity that is neither the tag nor the simple value it wraps, refused by SingleTagIdentity
            throw new InvalidProjectionException(
                $"{documentType.FullNameInCode()} is marked [AggregateByTag(typeof({tagType.NameInCode()}))], so its identity "
                + $"has to be {tagType.FullNameInCode()} or the simple value it wraps, but it is {identityType.FullNameInCode()}. "
                + e.InnerException.Message);
        }
    }
}
