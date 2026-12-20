using System.Text.Json;
using Weasel.Core;

namespace Fisher.Serialization;

/// <summary>
///     Fisher's default serializer: System.Text.Json, over the shared
///     <see cref="SystemTextJsonSerializer" />.
/// </summary>
/// <remarks>
///     <para>
///         <b>The body is gone, and that is the point (weasel#555).</b> This class and Polecat's were
///         byte-identical — the same options plumbing, the same <c>ToJson</c>/<c>FromJson</c> matrix,
///         the same <c>EnumStorage</c>/<c>Casing</c>/<c>NonPublicMembers</c> handling, and the same
///         <c>[UnconditionalSuppressMessage]</c> justifications on every reflection-based member. All
///         of it now lives in <see cref="SystemTextJsonSerializer" />, including the suppressions, so
///         the trim/AOT contract Fisher documents is the one the shared base declares rather than a
///         second copy that could drift from it.
///     </para>
///     <para>
///         What stays here is the identity: the type name Fisher's <c>StoreOptions.Serializer</c>
///         defaults to and that applications subclass, in Fisher's own namespace. The two interfaces
///         are declarations rather than work —
///     </para>
///     <list type="bullet">
///         <item>
///             <description>
///                 <see cref="ISerializer" /> is Fisher's own extension of
///                 <c>Weasel.Core.ISerializer</c>, adding the string-based
///                 <c>FromJson&lt;T&gt;(string)</c> / <c>FromJson(Type, string)</c> overloads. The base
///                 already carries both, with the propagating
///                 <c>[RequiresUnreferencedCode]</c>/<c>[RequiresDynamicCode]</c> those two — and only
///                 those two — are meant to have.
///             </description>
///         </item>
///         <item>
///             <description>
///                 <see cref="Weasel.Storage.IStorageSerializer" /> is the dialect-neutral seam of the
///                 shared closed-shape storage runtime. It lives in Weasel.Storage, which references
///                 Weasel.Core, so the base cannot declare it — but the base carries every member with
///                 BCL-typed signatures, which is what lets this declaration be satisfied entirely by
///                 inheritance. That is why <see cref="Weasel.Storage.StorageSerializerAdapter" />
///                 never wraps the default serializer.
///             </description>
///         </item>
///     </list>
/// </remarks>
public class Serializer : SystemTextJsonSerializer, ISerializer, Weasel.Storage.IStorageSerializer
{
    /// <summary>
    ///     Construct with <see cref="SystemTextJsonSerializer.DefaultOptions" />, plus
    ///     <c>AllowOutOfOrderMetadataProperties = true</c> (fisher#621, as Marten 10), so a polymorphic
    ///     <c>[JsonDerivedType]</c> document reads back even when <c>$type</c> is not its first property.
    ///     <c>StoreOptions.RestoreV1Defaults()</c> turns it off again.
    /// </summary>
    public Serializer()
    {
        Options.AllowOutOfOrderMetadataProperties = true;

        // Port of marten#6351: IBinaryDocument.BinaryData is stored in the binary_data column, never in the JSON
        BinaryDocumentTypeInfoResolver.ExcludeFrom(Options);
    }

    /// <summary>Construct over caller-supplied options.</summary>
    public Serializer(JsonSerializerOptions options) : base(options)
    {
        BinaryDocumentTypeInfoResolver.ExcludeFrom(Options);
    }

    /// <summary>
    ///     Apply custom configuration to the underlying <see cref="JsonSerializerOptions" />.
    /// </summary>
    /// <remarks>
    ///     Hides the Weasel base's <c>Configure()</c>, which is not virtual, so a configure action that replaced the
    ///     <see cref="JsonSerializerOptions.TypeInfoResolver" /> (a source-generated
    ///     <see cref="System.Text.Json.Serialization.JsonSerializerContext" />, say) does not put
    ///     <see cref="JasperFx.IBinaryDocument.BinaryData" /> back into the JSON (port of marten#6351). A call through
    ///     the base type is caught when the store is built.
    /// </remarks>
    public new void Configure(Action<JsonSerializerOptions> configure)
    {
        base.Configure(configure);
        BinaryDocumentTypeInfoResolver.ExcludeFrom(Options);
    }
}
