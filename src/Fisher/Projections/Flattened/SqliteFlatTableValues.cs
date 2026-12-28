using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Fisher.Storage;
using JasperFx.Events;
using Weasel.Storage.Flattened;

namespace Fisher.Projections.Flattened;

/// <summary>
///     What Fisher keeps of the flat-table runtime once the statement building moved to
///     <c>Weasel.Storage.Flattened</c> (fisher#811): its SQLite column types and its value conversions.
/// </summary>
internal static class SqliteFlatTableValues
{
    /// <summary>
    ///     The declared column type for a mapped member.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         SQLite has five storage classes and no other types, so this is far shorter than the sibling stores'
    ///         maps: there is no width to pick and no separate date type. What the declared name buys is
    ///         <em>affinity</em>: an <c>INTEGER</c> column stores 3 as an integer rather than as the text "3", which
    ///         is what lets a caller read it back without a cast.
    ///     </para>
    ///     <para>
    ///         Guids, timestamps and booleans follow the same conversions the rest of Fisher uses (lowercase
    ///         canonical text, ISO-8601 text, and 0/1); see <see cref="ToDatabaseValue" />. Anything unrecognised is
    ///         declared TEXT, which is the honest default when the value will be handed over as-is.
    ///     </para>
    /// </remarks>
    public static string ColumnType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying.IsEnum)
        {
            return "INTEGER";
        }

        return underlying switch
        {
            _ when underlying == typeof(int) => "INTEGER",
            _ when underlying == typeof(long) => "INTEGER",
            _ when underlying == typeof(short) => "INTEGER",
            _ when underlying == typeof(byte) => "INTEGER",
            _ when underlying == typeof(bool) => "INTEGER",
            _ when underlying == typeof(double) => "REAL",
            _ when underlying == typeof(float) => "REAL",
            // Not REAL: a decimal round-tripped through a double is no longer the value that went in.
            _ when underlying == typeof(decimal) => "TEXT",
            _ when underlying == typeof(byte[]) => "BLOB",
            _ => "TEXT"
        };
    }

    /// <summary>
    ///     A value read from an event, or the stream identity, in the form the rest of Fisher stores it: a Guid as
    ///     lowercase canonical text (what <c>Guid.ToString()</c> writes and System.Text.Json writes), a bool as
    ///     0/1, a timestamp as ISO-8601 text, an enum as its number.
    /// </summary>
    public static object? ToDatabaseValue(object? value)
        => value switch
        {
            null => null,
            Guid guid => guid.ToString(),
            bool flag => flag ? 1 : 0,
            DateTimeOffset timestamp => SqliteTimestamp.ToDatabaseValue(timestamp),
            DateTime timestamp => SqliteTimestamp.ToDatabaseValue(new DateTimeOffset(timestamp.ToUniversalTime())),
            Enum enumeration => Convert.ToInt64(enumeration, CultureInfo.InvariantCulture),
            _ => value
        };

    /// <summary>The conversion every Fisher flat-table parameter goes through.</summary>
    public static readonly FlatTableValueConversion Conversion = ToDatabaseValue;

    public static IFlatTableParameterSetter Setter<TEvent, TValue>(Expression<Func<TEvent, TValue>> member)
        => FlatTableParameterSetters.ForMember(member, Conversion);

    public static IFlatTableParameterSetter Setter<TEvent>(MemberInfo[] members)
        => FlatTableParameterSetters.ForMembers<TEvent>(members, Conversion);

    /// <summary>The stream's id or key, for a table with no explicit primary key source.</summary>
    public static IFlatTableParameterSetter StreamSetter(StreamIdentity identity)
        => FlatTableParameterSetters.ForStream(identity, Conversion);
}
