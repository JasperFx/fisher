using System.Diagnostics.CodeAnalysis;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Fisher.Events;

// fisher#776 (marten#6331/#6333, polecat#1237): a tag table keeps a tag's inner value in a column of its own type, so
// only the inner types EventTagTable.ColumnTypeFor maps are usable, and a tag type wrapping anything else is refused
// where it is registered. fisher#779 adds DateOnly, stored as yyyy-MM-dd TEXT through TagValueCodec.
//
// jasperfx#1526 lifted the check into EventRegistry (StorableTagValueTypes, CanStoreTagValueType,
// UnsupportedTagValueTypeMessage, AssertTagTypesAreSupported, ProjectionsForTagDiscovery), whose RegisterTagType
// overloads now refuse an unsupported inner type before registering anything. Fisher stores exactly the shared list, so
// it overrides nothing, and only its public members stay, as forwarders, until a major version.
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

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}()" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>() where TTag : notnull
        => base.RegisterTagType<TTag>();

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag}(string)" />
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public new ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
        => base.RegisterTagType<TTag>(tableSuffix);

    /// <inheritdoc cref="EventRegistry.RegisterTagType{TTag, TInner}(Func{TTag, TInner}, string)" />
    /// <exception cref="InvalidOperationException">
    ///     <typeparamref name="TInner" /> is not one of <see cref="SupportedTagValueTypes" />
    /// </exception>
    public new ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper,
        string? tableSuffix = null) where TTag : notnull
        => base.RegisterTagType(unwrapper, tableSuffix);
}
