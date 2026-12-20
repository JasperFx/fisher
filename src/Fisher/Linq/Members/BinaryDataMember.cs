using JasperFx;
using Fisher.Storage;

namespace Fisher.Linq.Members;

/// <summary>
///     Port of marten#6351: <see cref="IBinaryDocument.BinaryData" /> of a binary document, which is not in the JSON,
///     so LINQ reads the <c>binary_data</c> column instead. Only a null check is translated:
///     <c>Where(x =&gt; x.BinaryData == null)</c> runs <c>binary_data is null</c>.
/// </summary>
internal sealed class BinaryDataMember : IQueryableMember
{
    public BinaryDataMember(string qualifier = "")
    {
        TypedLocator = qualifier + DocumentMapping.BinaryDataColumn;
    }

    public Type MemberType => typeof(byte[]);

    public string TypedLocator { get; }

    public string RawLocator => TypedLocator;

    public bool IsBoolean => false;

    public bool AllowsRangeComparison => false;

    public object? ConvertValue(object? value)
    {
        if (value == null) return null;

        throw new BadLinqExpressionException(
            $"Fisher can only test {nameof(IBinaryDocument)}.{nameof(IBinaryDocument.BinaryData)} against null in a "
            + "query. Load the documents and compare their bytes in memory.");
    }
}
