using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;

namespace Fisher.Events;

// fisher#776 (marten#6331/#6333, polecat#1237): a tag table keeps a tag's inner value in a column of its own type, so
// only the inner types EventTagTable.ColumnTypeFor maps are usable. Before this, a tag type wrapping one of the others
// registered without complaint and was refused only when the schema was built, at the first write or at host start.
// Now it is refused where it is registered. fisher#779 adds DateOnly, stored as yyyy-MM-dd TEXT through TagValueCodec.
public partial class EventGraph
{
    /// <summary>
    ///     The inner value types a DCB tag can wrap in Fisher: the shared list,
    ///     <see cref="TagValueCodec.SupportedValueTypes" /> — string, Guid, int, long, short and, since Fisher 2.2,
    ///     DateOnly (stored as <c>yyyy-MM-dd</c> TEXT).
    /// </summary>
    public static IReadOnlyList<Type> SupportedTagValueTypes => TagValueCodec.SupportedValueTypes;

    /// <summary>
    ///     Whether a tag type wrapping <paramref name="simpleType" /> can be stored by Fisher.
    /// </summary>
    public static bool IsSupportedTagValueType(Type simpleType) => SupportedTagValueTypes.Contains(simpleType);

    internal static string UnsupportedTagValueTypeMessage(Type tagType, Type simpleType)
        => $"Unsupported tag value type '{simpleType.Name}' for tag type '{tagType.FullNameInCode()}'. "
           + $"Supported types: {string.Join(", ", SupportedTagValueTypes.Select(x => x.Name))}. A tag table keeps "
           + "the tag's inner value in a column of that type, so wrap one of them instead.";

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}()" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>() where TTag : notnull
    {
        assertSupportedBeforeInference(typeof(TTag));
        return assertSupported(base.RegisterTagType<TTag>());
    }

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}(string)" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
    {
        assertSupportedBeforeInference(typeof(TTag));
        return assertSupported(base.RegisterTagType<TTag>(tableSuffix));
    }

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag, TInner}(Func{TTag, TInner}, string)" />
    /// <exception cref="InvalidOperationException">
    ///     <typeparamref name="TInner" /> is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    public new ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper,
        string? tableSuffix = null) where TTag : notnull
    {
        if (!IsSupportedTagValueType(typeof(TInner)))
        {
            throw new InvalidOperationException(UnsupportedTagValueTypeMessage(typeof(TTag), typeof(TInner)));
        }

        return base.RegisterTagType(unwrapper, tableSuffix);
    }

    /// <summary>
    ///     Refuses any registered tag type Fisher can't store. The registration methods above already refuse one, so
    ///     this catches a registration made another way (through <see cref="EventRegistry" /> itself), and does so when
    ///     the store is built rather than when its schema is.
    /// </summary>
    internal void AssertTagTypesAreSupported()
    {
        var messages = TagTypes
            .Where(x => !IsSupportedTagValueType(x.SimpleType))
            .Select(x => UnsupportedTagValueTypeMessage(x.TagType, x.SimpleType))
            .ToList();

        if (messages.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, messages));
        }
    }

    /// <summary>
    ///     The projections whose identity tag discovery may register. An identity wrapping a value Fisher can't store
    ///     in a tag table is left out and logged, as discovery treats any other identity it can't register: an
    ///     application should not fail to start over a DCB tag it may never use.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "ValueTypeInfo reflects over the projection's identity type, as discovery itself does. A failure leaves the projection to discovery, which tolerates and logs it.")]
    internal IEnumerable<object> ProjectionsForTagDiscovery(IEnumerable<object> projections, ILogger? logger)
    {
        foreach (var projection in projections)
        {
            var inner = projection is IProjectionWrapper wrapper ? wrapper.InnerProjection : projection;
            var identityType = (inner as IAggregateProjection)?.IdentityType;

            if (identityType != null && FindTagType(identityType) == null
                                     && tryFindInnerType(identityType, out var simpleType)
                                     && simpleType != identityType
                                     && !IsSupportedTagValueType(simpleType))
            {
                logger?.LogWarning(
                    "The identity type {IdentityType} of projection {Projection} is not registered as an event tag type. {Reason}",
                    identityType.FullNameInCode(), inner.GetType().FullNameInCode(),
                    UnsupportedTagValueTypeMessage(identityType, simpleType));

                continue;
            }

            yield return projection;
        }
    }

    private static ITagTypeRegistration assertSupported(ITagTypeRegistration registration)
    {
        if (!IsSupportedTagValueType(registration.SimpleType))
        {
            throw new InvalidOperationException(
                UnsupportedTagValueTypeMessage(registration.TagType, registration.SimpleType));
        }

        return registration;
    }

    // Refuse before the registration is added, where the inner type can be read. Anything ValueTypeInfo can't read is
    // left to the registration itself, which reports it in its own words.
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    private void assertSupportedBeforeInference(Type tagType)
    {
        if (FindTagType(tagType) != null) return;

        if (tryFindInnerType(tagType, out var simpleType) && !IsSupportedTagValueType(simpleType))
        {
            throw new InvalidOperationException(UnsupportedTagValueTypeMessage(tagType, simpleType));
        }
    }

    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    private static bool tryFindInnerType(Type tagType, [NotNullWhen(true)] out Type? simpleType)
    {
        if (IsSupportedTagValueType(tagType))
        {
            simpleType = tagType;
            return true;
        }

        try
        {
            simpleType = ValueTypeInfo.ForType(tagType).SimpleType;
            return true;
        }
        catch (Exception)
        {
            simpleType = null;
            return false;
        }
    }
}
