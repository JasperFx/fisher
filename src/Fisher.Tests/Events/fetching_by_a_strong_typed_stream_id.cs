using JasperFx;
using JasperFx.Events;

namespace Fisher.Tests.Events;

/// <summary>
///     fisher#397 — <c>FetchForWriting&lt;T, TId&gt;</c> and <c>FetchLatest&lt;T, TId&gt;</c> by a
///     strong-typed id wrapping the store's stream identity type.
/// </summary>
/// <remarks>
///     Both used to throw <see cref="NotImplementedException" /> saying strong-typed ids were "not
///     implemented yet", long after fisher#14 shipped them. A wrapper never reached the Guid or string
///     overload because nothing unwrapped it.
///     <para>
///         The Guid- and string-backed round trips that were here are the shared
///         <c>StrongTypedIdentityCompliance</c> facts since JasperFx 3.41 (marten#6412):
///         <c>fetch_for_writing_by_the_strong_typed_id_itself</c>, <c>fetch_latest_on_an_inline_strong_typed_id_aggregate</c>
///         and <c>fetch_for_writing_by_a_string_backed_strong_typed_id_itself</c>. The refusal below is Fisher's own.
///     </para>
/// </remarks>
public class fetching_by_a_strong_typed_stream_id
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <remarks>
    ///     A wrapper around the OTHER identity type is still refused, by name. Converting a string to a
    ///     Guid, or the reverse, would address a stream the caller did not name.
    /// </remarks>
    [Fact]
    public async Task a_wrapper_around_the_wrong_inner_type_is_refused_by_name()
    {
        using var database = TemporaryDatabase.Create("strong-stream-id-wrong");
        await using var store = DocumentStore.For(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.AutoCreateSchemaObjects = AutoCreate.All;
        });

        await using var session = store.LightweightSession();

        var forWriting = await Should.ThrowAsync<NotSupportedException>(
            () => session.Events.FetchForWriting<Kiln, KettleKey>(new KettleKey("nope"), Token));
        forWriting.Message.ShouldContain("KettleKey");
        forWriting.Message.ShouldContain("stream identity is Guid");
        forWriting.Message.ShouldNotContain("not implemented");

        await Should.ThrowAsync<NotSupportedException>(
            async () => await session.Events.FetchLatest<Kiln, KettleKey>(new KettleKey("nope"), Token));
    }
}

public readonly record struct KilnId(Guid Value);

public readonly record struct KettleKey(string Value);

public record KilnFired(int Temperature);

public class Kiln
{
    public KilnId Id { get; set; }
    public int Firings { get; set; }

    public void Apply(KilnFired fired) => Firings++;
}

public class Kettle
{
    public KettleKey Id { get; set; }
    public int Firings { get; set; }

    public void Apply(KilnFired fired) => Firings++;
}
