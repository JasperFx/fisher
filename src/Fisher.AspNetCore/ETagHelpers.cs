using JasperFx.Events.AspNetCore;
using Microsoft.AspNetCore.Http;

namespace Fisher.AspNetCore;

/// <summary>
///     HTTP conditional requests — <c>ETag</c> / <c>If-None-Match</c> → <c>304 Not Modified</c>.
/// </summary>
/// <remarks>
///     Since JasperFx 3.39 every member forwards to JasperFx's shared <see cref="HttpETags" /> (jasperfx#1537,
///     fisher#815), so Marten, Polecat and Fisher compare entity tags with one implementation: weak comparison, the
///     <c>*</c> wildcard and comma-separated <c>If-None-Match</c> lists, as before. Two rules are now the same in every
///     store: an empty entity tag never matches, not even <c>*</c>, and a lower-case <c>w/</c> prefix counts as weak
///     too. Kept, with its members, for code compiled against it.
/// </remarks>
public static class ETagHelpers
{
    /// <summary>A Guid document or stream version as a quoted, opaque ETag value.</summary>
    public static string Format(Guid version) => HttpETags.Format(version);

    /// <summary>A numeric document or stream version as a quoted, opaque ETag value.</summary>
    public static string Format(long version) => HttpETags.Format(version);

    /// <summary>
    ///     Whether the request's <c>If-None-Match</c> matches <paramref name="etag" /> under weak
    ///     comparison, or carries the <c>*</c> wildcard. A missing or empty header, or an empty
    ///     <paramref name="etag" />, is false.
    /// </summary>
    public static bool IfNoneMatchMatches(HttpContext context, string etag)
        => HttpETags.IfNoneMatchMatches(context, etag);
}
