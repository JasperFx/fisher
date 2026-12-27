# Supported LINQ Operators

## Query operators

| Operator | Supported |
| :--- | :--- |
| `Where` | yes |
| `OrderBy` / `OrderByDescending` / `ThenBy` / `ThenByDescending` | yes — by a member, an index or a [computed key](#ordering-by-a-computed-key) |
| `Take` / `Skip` | yes — `limit m offset n` |
| `Select` | yes — see [projections](/documents/querying/linq/#projections) |
| `Distinct` / `DistinctBy` | yes, with restrictions |
| `GroupBy` + `Select` | yes — see [grouping](/documents/querying/linq/grouping) |
| `Join` / `LeftJoin` / `RightJoin` / `GroupJoin` + `SelectMany` | yes — see [joins](/documents/querying/linq/joins) |
| `SelectMany` over a document's own collection | yes — see [below](#selectmany-over-a-collection) |
| `Count` / `Any` / `First` / `Single` / `Last` | yes, with predicate overloads |
| `Sum` / `Min` / `Max` / `Average` | yes — see [aggregates](/documents/querying/linq/grouping#aggregates-over-a-query) |
| `Include` | yes — see [including related documents](/documents/querying/linq/includes) |
| `Search` / `PlainTextSearch` / `PhraseSearch` / `WebStyleSearch` / `PrefixSearch` / `NgramSearch` | yes — see [full-text search](/documents/querying/linq/full-text) |

## Comparisons

```cs
.Where(x => x.Name == "Frodo")
.Where(x => x.Age > 30)
.Where(x => x.Age >= 30 && x.Age < 65)
.Where(x => x.Name != null)
.Where(x => x.Internal)
.Where(x => !x.Internal)
.Where(x => x.Address.City == "Bree")       // a member of a member
.Where(x => x.Price < x.Cost)               // two members
.Where(x => x.Number % 2 == 0)              // +, - and % on a member
```

Comparing two members reads both columns in SQL. Equality between two null members is true, as in C#.
Sides of different kinds, such as a `DateTimeOffset` against a `DateTime`, are refused by name.

A `float` member compares as the number System.Text.Json wrote, so `x.Weight == 0.3f` finds the row that
holds `0.3`.

A second `OrderBy` re-sorts, as LINQ's does: `OrderBy(x => x.A).OrderBy(x => x.B)` orders by `B`, then `A`.

<Badge type="tip" text="New in 2.5" /> `x.Number.Equals(3)` is translated as `x.Number == 3`, for any member
whose `Equals` takes a value of its own type (numbers, `bool`, `Guid`, `DateTime` and the like). A condition
that names no document member is decided before the query runs, as Marten and Polecat decide it, so a guard over a
captured nullable or a static collection works:

```cs
int? number = filter.Number;
.Where(x => !number.HasValue || x.Number == number.Value)
.Where(x => Known.Numbers.Contains(3) || x.Number > 5)
```

## CompareTo()

`CompareTo()` compared with 0 is a plain comparison, as in Marten 10. It is how you write a range over a type
C# gives no `<` or `>` operator, a `Guid`, a string or a strong-typed id, so it is how keyset paging over an
id reads:

```cs
.Where(x => x.Number.CompareTo(10) <= 0)          // x.Number <= 10
.Where(x => 0 < x.Name.CompareTo("m"))            // the call on either side of the operator
.Where(x => 10.CompareTo(x.Number) > 0)           // the document on either side of the call
.Where(x => x.Id.CompareTo(cursor) > 0)           // keyset paging over a strong-typed id
.Where(x => x.CustomerId.CompareTo((object)guid) < 0)   // a wrapper through its inner value
```

All six operators work. Where C# has the operator for the type, the call is parsed as that comparison and
gets every rule above: decimals exact, floats in single precision, two members as two columns. A string
compares by its bytes, which is ordinal, and a `Guid` by its stored text. Both are the order `OrderBy()`
gives the same member, and for a `Guid` that is not .NET's `Guid.CompareTo()` order.

Refused by name: anything but the constant 0 on the other side, `x.Number.CompareTo(10) > 1`. Also refused:

- a `CompareTo()` used as a value, as in `x.Number.CompareTo(10) + 1 > 0`;
- a range between two strings or two Guids of the row, as with a written-out comparison;
- a range over a string-stored enum, as with a written-out comparison.

## Indexing into arrays and lists

An index into an array or a list on the document works in `Where` and `OrderBy`, including jagged arrays and
members of an indexed element:

<!-- snippet: sample_array_index_in_where_and_order_by -->
<a id='snippet-sample_array_index_in_where_and_order_by'></a>
```cs
var numbers = await session.Query<IndexedArrayDoc>()
    .Where(x => x.Values[1] > 5 && x.Children[0].Score >= 4)
    .OrderBy(x => x.Grid[1][0])
    .Select(x => x.Number)
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Linq/document_array_indexes.cs#L202-L208' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_array_index_in_where_and_order_by' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The index is one more step of the JSON path, so `x.Grid[1][0]` is `json_extract(data, '$.grid[1][0]')` and
`x.Children[0].Score` is `json_extract(data, '$.children[0].score')`. The element is typed by its own CLR type,
so an enum, a timestamp or a decimal element compares and orders like a member of that type. `ElementAt(n)` is
the same as `[n]`.

**An index past the end reads as missing**, the same as any other path that is not there. It matches no
comparison and sorts first in ascending order, where LINQ to Objects would throw. A missing or null array reads
the same way.

The index has to be a value: a literal, a captured local or a static. A negative index is refused, since C#
throws on it, and so is one computed from the document, because the index is part of the SQL text.

<Badge type="tip" text="New in 2.5" /> A `Select` that indexes (`Select(x => x.Values[1])`, `x.Items[0].Name`) reads
the element from the database too, so an index past the end selects the element type's default (`0`, `null`), as
Marten and Polecat do. Before 2.5 Fisher selected the whole array and indexed it in .NET, which threw
`IndexOutOfRangeException` past the end, and `NullReferenceException` for a member of a missing element.

## Ordering by a computed key

An ordering key does not have to be a member:

<!-- snippet: sample_computed_ordering_key -->
<a id='snippet-sample_computed_ordering_key'></a>
```cs
var numbers = await session.Query<KeyedDoc>()
    .OrderBy(x => -x.Number)
    .Select(x => x.Number)
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Linq/computed_ordering_keys.cs#L217-L222' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_computed_ordering_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Fisher translates a computed key only where SQLite computes exactly what .NET does:

| Key | SQL |
| :--- | :--- |
| `-x.Number` | `(case when n = -2147483648 then n else -(n) end)`, which keeps .NET's wrap at the minimum |
| `x.Number % 3`, `x.Number / 3` | `(n % 3)`; integer `%` and `/` by a constant other than 0 and -1 |
| `x.A + x.B`, `x.A - x.B`, `x.A * 2` over `int` | computed in 64 bits, then wrapped back into 32 bits as unchecked .NET does |
| `-x.Amount` over a `double` | `(-amount)` |
| `x.Name.ToUpper()`, `ToLower()` | `upper(...)`, `lower(...)`. ASCII only, as in a `Where` |
| `x.Name.Length` | `length(...)` |
| `x.First + "-" + x.Last`, `x.Code + x.Number` | `\|\|`, with a null string read as empty |
| `x.Number.ToString()`, `x.Id.ToString()` | the integer as text, the Guid's stored lowercase form |
| `(long)x.Number` | the member; any widening cast that keeps every value and its order |

An absent `int` member reads as 0, as it does when the document is loaded. These work the same way after a
`SelectMany` over child documents or values, and after a join, where each member is read from its own side.
`ThenBy`, `Take`/`Skip`, `First` and `Last` all work over a computed key. Keyset paging
(`ToCursorPageAsync`) does not, because a cursor has to carry the key's value.

Anything else is refused with a `BadLinqExpressionException` that names the key, rather than ordered by the
member underneath it. That covers `long`, `decimal` and floating-point arithmetic other than a `double`'s
negation (SQLite turns an overflowing `long` into a REAL where .NET wraps, and has no decimal), `checked`
arithmetic, a narrowing cast like `(byte)x.Number` or `(int)x.Price`, a conditional, `??`, `Math` calls,
`Substring`, and `ToString()` of anything but an integer or a Guid. Order by a member, or sort in memory after
the query.

## Collections

A member that is a collection — a `List<T>`, an array, anything `IEnumerable<T>`-shaped except
strings, byte arrays and dictionaries — is stored as a JSON array and queried through a correlated
sub-query over SQLite's `json_each` table-valued function:

```cs
// scalar elements — string, number, Guid, enum
.Where(x => x.Tags.Contains("urgent"))
// exists (select 1 from json_each(data, '$.tags') as each_1
//         where each_1.key is not null and each_1.value = @p0)

.Where(x => x.Tags.Any())                       // holds anything at all
.Where(x => x.Tags.Count() > 2)                 // also .Count property and array .Length
.Where(x => x.Stops.Count(s => s.Days < 5) == 2)

// scalar elements — a predicate on the element itself (fisher#639)
.Where(x => x.Depths.Any(d => d > 100))
.Where(x => x.Tags.Any(t => t.StartsWith("ur")))
.Where(x => x.Tags.All(t => t.Length < 10))

// child objects — member predicates on the element
.Where(x => x.Stops.Any(s => s.Port == "Oslo"))
.Where(x => x.Stops.Any(s => s.Days > 5 && s.Resupplied))
.Where(x => x.Stops.Any(s => s.Cargo.Contains("fuel")))   // nests, with a fresh alias per depth
.Where(x => x.Stops.All(s => s.Days < 5))

// membership the other way round — a value set, not a collection member
.Where(x => names.Contains(x.Name))          // in (…)
.Where(x => x.Name.IsOneOf("a", "b", "c"))   // the same, from the other direction
.Where(x => x.Name.In(allowed))

.Where(x => x.Tags.IsEmpty())
```

A local collection of any size works: past 1,000 values, `names.Contains(x.Name)` binds the values as
one JSON array read through `json_each`, so it stays under SQLite's parameter limit.

Element values go through the same conversion as a document member of the same type, so an enum
element honours `EnumStorage` and the serializer's naming policy, a Guid element matches its
lowercase canonical text, and a bool element matches the stored 1/0.

**The degenerate shapes are handled honestly.** An absent member, an empty array and a member stored
as JSON `null` all hold no elements: `Any()` is false, `Contains` matches nothing, `Count()`
compares as zero (where in-memory LINQ over a null collection would throw), and `All(...)` is
vacuously true, matching `Enumerable.All` over an empty sequence. The `key is not null` guard in the
generated SQL is what keeps a null member from matching — `json_each` over JSON `null` yields one
phantom row, and that row is the only one whose `key` is NULL.

**Refused rather than mis-translated**, each with a `BadLinqExpressionException` naming the problem:

- A predicate referencing anything outside the element's own scope — the outer document
  (`x.Stops.Any(s => s.Port == x.Name)`), or an enclosing lambda's element. Compare against locals
  or constants instead.
- A member access on a scalar element other than a string's `Length`
  (`x.CrewIds.Any(c => c.Variant > 3)`) — the elements are plain values with no members to extract.
- `Contains` against another document member, and `Contains` over child-object elements — use
  `Any(c => …)` with a predicate on the element's members.

::: tip
A comparison against a null member answers as **C#** does, inside `Any`/`All`/`Count` as everywhere
else: `x.N != 3` and `!(x.N > 3)` are true when `x.N` is null, so `!=` is rendered `is not` and a
negated comparison two-valued. `==` and a range comparison stay plain, which is what an index serves.
The exception is a string method on a null member (`!x.Name.StartsWith("a")`), which C# would throw
on: it keeps SQL's answer, so a null member matches neither the method nor its negation.
:::

::: warning
A non-nullable member that is **absent** from older documents deserializes as its default, but SQL
reads it as NULL. So `x.Crew == 0` does not match such a document, where loading it would show `0`.
:::

::: tip
`IsEmpty()` has to test null **as well as** length. `json_extract` yields SQL NULL for an absent key
and `json_array_length(null)` is NULL rather than 0, so a bare `= 0` would leave the row out instead
of matching. A caller asking "is this empty" means "is there anything in it", and "the key is not
there" is an honest yes.
:::

::: tip
`array.Contains(x)` binds to `MemoryExtensions.Contains(ReadOnlySpan<T>, T)` rather than
`Enumerable.Contains`, so Fisher matches on the call's *shape* rather than its declaring type — and
unwraps the span back to the array first, since a `ReadOnlySpan<T>` is a ref struct that cannot be
returned as `object`.
:::

### Dictionaries <Badge type="tip" text="New in 2.5" />

A dictionary member is stored as a JSON object, not an array, so it is not a collection here. Whether it is
declared as `Dictionary<,>`, `IDictionary<,>` or `IReadOnlyDictionary<,>`, a comparison of its `Count` is
translated, counting the object's entries:

```cs
.Where(x => x.Tags.Count > 0)
```

Its `Keys`, its `Values`, the indexer, `ContainsKey` and `Any` over its entries are refused with a
`BadLinqExpressionException`. `Keys` and `Values` used to be read as JSON keys named `keys` and `values` and
matched no row, a concrete `Dictionary<,>`'s `Count` did the same, and `Any` over a member declared as an
interface failed in SQLite.

## SelectMany over a collection

`SelectMany` flattens a collection member of the documents into one result per element (fisher#641):
values, enums, strings, Guids, decimals and child documents.

```cs
var tags = await session.Query<Post>().SelectMany(x => x.Tags).ToListAsync();

var lines = await session.Query<Order>()
    .Where(x => x.Customer == "Acme")
    .OrderBy(x => x.Placed)
    .Take(10)                          // the first ten orders
    .SelectMany(x => x.Lines)
    .Where(l => l.Quantity > 2)
    .OrderByDescending(l => l.Quantity)
    .Select(l => l.Sku)
    .ToListAsync();

var pairs = await session.Query<Order>()
    .SelectMany(x => x.Lines, (order, line) => new { order.Number, line.Sku })
    .ToListAsync();
```

Rows come back in LINQ's order: the documents' order, then each collection's own. `Take` and `Skip`
before the `SelectMany` page the documents; after it they page the flattened rows. Each element is read
as its own JSON and deserialized like the rest of the document, so an enum under either `EnumStorage`, a
Guid and a decimal come back exactly.

After the `SelectMany` Fisher translates `Where` over the element (the element itself for values, its
members for child documents, and a string's methods and `Length`), the `OrderBy` family, `Take`, `Skip`,
`Distinct()` over values, and one `Select`. The `Select` and a result selector run over the elements once
they are read. The terminals are `ToListAsync`, the `First`/`Single` family, `CountAsync`,
`LongCountAsync`, `AnyAsync` and the aggregates over the element or one of its members.

A `Where` after a result selector or a `Select` filters on what the row was built from, so
`.SelectMany(x => x.Lines, (order, line) => new { order.Number, line.Sku }).Where(r => r.Number > 2)` filters
on the order's `Number` in SQL. That works for a member set in an anonymous type or an object initializer.
`Select(...).Distinct()` computes the projected value in SQL and compares that: members of the element, or
integer `%`, `/` and negation over them, the same as over [documents](/documents/querying/linq/#distinct).

**Refused rather than mis-translated:** a second `SelectMany`, a `Select` before the `SelectMany`,
`Where` or ordering after `Take`/`Skip`, ordering after a result selector or a `Select`, a `Where` on a
member a constructor set, `Distinct` over child documents, after a result selector, or after a `Select`
whose value has no exact translation, and `LastAsync`, `ToAsyncEnumerable` and `ToPagedListAsync` over a
flattened query.

The SQL unrolls each document's array with `json_each` over a subquery of the documents:

```sql
select (__fi_p.data -> each_1.fullkey)
from (select data, row_number() over (order by ...) as __fi_ord from fi_doc_order where ... limit 10) as __fi_p,
     json_each(__fi_p.data, '$.lines') as each_1
where each_1.key is not null and ...
order by ..., __fi_p.__fi_ord, each_1.key
```

## Strings

See [Searching on String Fields](/documents/querying/linq/strings) — the short version is that Fisher
uses `instr`/`substr` rather than `LIKE`, because SQLite's `LIKE` is case-insensitive for ASCII while
`=` is case-sensitive.

## Timestamps

A `DateTimeOffset` member is compared **through SQLite's date parser**, not against the raw JSON:

```sql
strftime('%Y-%m-%dT%H:%M:%f', json_extract(data, '$.landedAt'))
```

That folds the trailing offset into UTC and renders fixed-width to the millisecond. Without it, the
comparison is against the text System.Text.Json wrote, which is not order-preserving twice over:
trailing fractional zeros are trimmed, and the original offset is kept — so `12:34:56-05:00` sorts
before `12:34:56.789+00:00` while being five hours later.

Equality goes through the **same** normalisation as ordering. Two spellings of one instant must not
be equal for `>=` and unequal for `==`, which costs sub-millisecond discrimination on `==` — as it
does on both siblings.

::: tip
A null test stays on the raw JSON, because it asks whether the member is *present*, not whether it
parses.
:::

`DateOnly` and `TimeOnly` need none of this: a `DateOnly` is fixed-width with no offset and no
fraction, and a `TimeOnly`'s optional fraction is a strict suffix — so trimming shortens the string
without changing which of two values compares smaller.

## Decimals

A `decimal` member is stored as an ordinary JSON number and `json_extract` hands it back as REAL, so
comparisons, `IsOneOf`, `Contains`, `HAVING` and arithmetic on one all work and all compare
**numerically**:

```cs
.Where(x => x.Total > 100m)
.Where(x => x.Total == 250.75m)
.Where(x => x.Total.IsOneOf(50m, 250.75m))
.Where(x => x.Total + 60m > 200m)
.OrderByDescending(x => x.Total)
```

Nothing to configure. Fisher normalises the comparison value to `double` where the query binds it,
because Microsoft.Data.Sqlite binds a raw `decimal` as **TEXT** and SQLite orders every numeric value
below every TEXT one — see
[SQLite differences](/configuration/sqlite#decimal-is-a-json-number-and-it-compares-as-one) for what
that means if you ever write the statement yourself.

**Arithmetic on a `decimal` member is never computed in SQLite**, which has only `double` arithmetic:
there, `0.3 - 0.1` is `0.19999999999999998`, so `x.Price - 0.1m < 0.2m` would match a price of `0.3`.
A member plus or minus constants, on either side of the comparison, is folded on the .NET side in
`decimal` arithmetic: `x.Price - 0.1m < 0.2m` is sent as `price < 0.3`, and `0.3m - x.Price < 0.2m` as
`price > 0.1`. Every other `decimal` or `float` arithmetic shape — two members (`x.Price + x.Fee`),
multiplication, division — and a `%` that is not integral are refused with a
`BadLinqExpressionException` rather than answered in `double`. Integral and `double` arithmetic
translate as before, because SQLite computes them the way C# does.

The comparison is exact, to every digit a `decimal` holds. The value is compared against the number
as System.Text.Json wrote it, not against the REAL `json_extract` reads, so two decimals that differ
only past a double's fifteenth digit are two values in a `Where`, an `OrderBy`, a `Select`, a
`Distinct` or a `GroupBy`, as they are in C#. The aggregates (`SumAsync` and its siblings) compute in
`decimal` too. A comparison done in `double` in C# — `(double)x.Total > 0.5` — stays a `double`
comparison.

Comparing two members is exact as well: `x.Price < x.Cost` and `x.Price == x.Quantity` compare the decimals
themselves, with C#'s answer when either side is null. A `double` member converted to `decimal`
(`(decimal)x.Ratio == x.Price`) is refused with a `BadLinqExpressionException`, because C# rounds the
double to fifteen significant digits before it compares; write the comparison in `double` instead.

## Enums

Under the default `EnumStorage.AsInteger` everything works. Under `AsString`, **range comparison and
ordering are refused by name**, because the stored value is the member's name and would sort
alphabetically rather than by the enum's declared order. Equality still works. See
[JSON Serialization](/configuration/json#enum-storage-and-why-the-default-matters-here).

## Strong-typed identifiers

A wrapper such as `readonly record struct CustomerId(Guid Value)` can be queried like the value it
holds, **provided it is registered**:

```cs
opts.RegisterValueType<CustomerId>();

session.Query<Order>().Where(x => x.CustomerId == customerId);
session.Query<Order>().Where(x => x.CustomerId.Value == guid);
session.Query<Order>().Where(x => ids.Contains(x.CustomerId));
session.Query<Order>().Where(x => x.Lines.Contains(lineId));
session.Query<Order>().OrderBy(x => x.CustomerId).Select(x => x.CustomerId);
```

Registration makes Fisher store the wrapper in the JSON as its primitive. The document's **identity**
works whether or not the id type is registered, because the `id` column always holds the inner value. See
[Strong-typed identifiers](/documents/identity) for what registering changes about rows already
written.

<Badge type="tip" text="New in 2.2" /> An unregistered wrapper that is a value type (a `record struct`, say) can be
compared, ordered and matched with `Contains()` too (marten#6335). Without a converter, System.Text.Json writes it as an
object, `{"value":…}`, and Fisher reads the member at that inner key; with a converter that writes the bare value, as
Vogen and StronglyTypedId emit, it reads the member itself. Before 2.2 a predicate on either was refused by
Microsoft.Data.Sqlite with "No mapping exists from object type …". This follows the store's own System.Text.Json
options, so under a custom `ISerializer`, or for a wrapper that is a class, register the wrapper instead.

## Union-typed members {#union-typed-members}

On the `net11.0` build, a document member typed as a C# 15 union can be queried. C# does not allow a
union pattern inside an expression tree, so every query goes through the union's `Value`:

```cs
.Where(x => x.Tender.Value is Card)                          // which case it holds
.Where(x => x.Tender.Value == null)                          // no case at all
.Where(x => ((Card)x.Tender.Value!).Last4 == "1234")         // a member of one case
.Where(x => (int)x.Tender.Value! > 5)                        // a primitive case
```

A member of one case reads as null on a row holding another case, so it never matches that row.

Refused by name, rather than answered with a test that would match the wrong rows: a bare `Value`, the
whole union as an ordering key, a type that is not one of the cases, an object case compared whole, and
two cases the stored JSON cannot tell apart (an `int` and a `long` case, or two object cases where neither
always writes a property the other lacks).

<Badge type="tip" text="New in 2.5" /> Which cases can be told apart follows Weasel's shared rules, the ones Marten and
Polecat use (weasel#978):

- A property counts as always written when nothing omits it: under `WhenWritingNull` (Fisher's default) a non-nullable
  value type or a reference type annotated as not null (`string Code`, not `string? Code`); under `WhenWritingDefault`
  a reference type annotated as not null. A property with its own `[JsonIgnore(Condition = ...)]` never counts.
- A case's JSON kind decides first. `Half`, `Int128` and `UInt128` are numbers, and `byte[]` is a string.
- Refused along with every case beside it: a `Dictionary<,>` case beside an object case (a dictionary has no fixed
  property names), a type with a custom `[JsonConverter]` (what it writes is unknown), and a nested union (what it
  writes depends on its own case).

Before 2.5 Fisher had rules of its own. They refused the not-null reference and `Half` / `Int128` shapes above, and
translated the dictionary, converter and nested-union shapes into tests that could match rows of the wrong case. See
[the migration guide](/migration-guide#union-typed-properties-and-events-net11-0-only).

<Badge type="tip" text="New in 2.2" /> An object case is recognised by the properties only the other cases write and,
where those can't rule a case out, by the properties it always writes that the other case never does (marten#6329).
Adding a property to a case therefore leaves the rows stored before the change visible to a type test on that case, as
they are when loaded. Before 2.2 a case required every property it always writes that no other case has, so those rows
silently dropped out of `x.Payment.Value is Card` and into its negation.

## Metadata operators

```cs
session.Query<T>().ModifiedSince(cutoff)
session.Query<T>().ModifiedBefore(cutoff)
session.Query<T>().CreatedSince(cutoff)   // New in 2.4
session.Query<T>().CreatedBefore(cutoff)  // New in 2.4
```

These compare `last_modified` and `created_at` as **text with no `strftime` wrapper**, because the
columns already hold the fixed-width UTC form — the same asymmetry `DeletedSince` / `DeletedBefore` have.

<Badge type="tip" text="New in 2.4" /> `ModifiedSince` and `CreatedSince` are **strictly after** the instant, as in
Marten; before 2.4 `ModifiedSince` was on or after it. `CreatedSince` and `CreatedBefore` read `created_at`, which is
[opt-in](/documents/metadata), and are refused with a `BadLinqExpressionException` for a type that does not record
it rather than answered from `last_modified`. Every document one `SaveChangesAsync()` writes carries the same
timestamp, so a bound taken from one of them never splits a save
([fisher#798](https://github.com/JasperFx/fisher/issues/798)).

## Soft delete operators

```cs
.Where(x => x.MaybeDeleted())
.Where(x => x.IsDeleted())
.Where(x => x.DeletedSince(cutoff))
.Where(x => x.DeletedBefore(cutoff))
```

See [Deleting Documents](/documents/deletes#reading-soft-deleted-documents).

## Tenancy operators

```cs
session.Query<Order>().AnyTenant()
session.Query<Order>().TenantIsOneOf("acme", "globex")
```

Both *replace* the tenant term rather than composing with it, and both are refused against a type
that is not `MultiTenanted()` — there is no column to have an opinion about.

## Raw SQL inside a `Where`

```cs
.Where(x => x.MatchesSql("json_extract(data, '$.weight') > ?", 5))
.Where(x => x.MatchesSql('^', "json_extract(data, '$.tag') = ^", tag))   // SQL with a literal ?
```

For the predicate the translator cannot express. Unlike [`AdvancedSql`](/documents/querying/raw-sql),
which replaces the **whole** query, this is one term among the others — so the ordering, the paging,
the projection and all three implicit filters still apply, and the fragment is bracketed for you so an
`or` inside it cannot swallow them.

Columns are the physical ones. `session.ToSql(...)` over an ordinary query shows the spellings.

::: danger
**The SQL is yours and is not inspected.** Fisher parameterizes everything it composes itself; here
the text is the caller's by contract, so it is the caller's job not to concatenate untrusted input
into it.

**Pass values as parameters.** They are bound, never interpolated, and go through the same conversions
[raw SQL](/documents/querying/raw-sql) applies — a Guid to lowercase canonical text, a timestamp to the
fixed-width UTC form, a decimal to REAL. Interpolating them instead is not only the injection risk: all
three of those bind to something Fisher never wrote and match **nothing**, silently, because no rows is
an ordinary answer.

A placeholder/value count mismatch is refused by name rather than becoming an index error in one
direction and silence in the other.
:::

## A total alongside a query

```cs
var page = await session.Query<Order>()
    .Where(x => x.Open)
    .Stats(out var stats)
    .OrderBy(x => x.Placed).Skip(20).Take(10)
    .ToListAsync();

stats.TotalResults;   // how many matched, ignoring Take/Skip
```

The total is a second statement rather than `count(*) over ()`, because a window function returns no
row at all when the page is past the end — which is when a caller most needs the real total.

<Badge type="tip" text="New in 2.5" /> Operators written after the paging apply to the page
([operators after Take and Skip](/documents/querying/linq/paging#operators-after-paging)), so `TotalResults` is the
number of rows the **last** `Take`/`Skip` paged through, as in Marten. For
`Where(x => x.Open).OrderBy(x => x.Placed).Take(20).Where(x => x.Urgent)` it is how many orders are open, not how
many are open and urgent. Add another `Take` after the second `Where` and the total is how many of the first page's
twenty rows are urgent.

Honoured by the terminals that return rows. A **scalar** terminal — `CountAsync`, `AnyAsync`, the
aggregates — refuses it by name, because it already *is* the number and a `TotalResults` left at zero
would be a wrong answer the caller cannot see.

## Streaming

```cs
await foreach (var order in session.Query<Order>().Where(x => x.Open).ToAsyncEnumerable())
{
    // …
}
```

For a result set large enough that holding it is the problem. Everything `ToListAsync` does still
applies — the implicit filters, the identity map under a tracking session, a hierarchy resolving to its
real sub-classes — and a `Select` projection streams too. **A join is refused by name**: its rows are
stitched from both sides by the join plan, and `ToListAsync` is the operator for those.

::: tip
This is cheaper here than the raw-SQL `IAdvancedSql.StreamAsync`, which has to run **outside** the
resilience pipeline and says so. The LINQ path never ran inside it, so this operator forfeits nothing
`ToListAsync` has.
:::

## Explaining a query

```cs
var plan = await session.Query<Catch>().Where(x => x.Species == "Pike").ExplainAsync();

plan.UsesIndex;   // did the planner reach the index you declared?
plan.Steps;       // SQLite's own rows, in order
plan.Sql;         // the exact statement that was explained
```

SQLite's `EXPLAIN QUERY PLAN`, over the exact statement the query would run. It answers the question a
[declared index](/documents/indexing/indexes) otherwise leaves unanswerable: **is it being used?** The
planner reaches an expression index only when the query's expression matches the index's, so an index
built from a hand-written `json_extract` is created without error, never used, and reports nothing
anywhere.

It plans; it does not execute. Nothing is read and nothing is written.

::: tip
There is no Marten-portable shape here and none is invented. PostgreSQL's `EXPLAIN (FORMAT JSON)`
returns a costed, nested tree with an optional execution pass; SQLite's returns four columns of prose
with no costs and no `ANALYZE`. `Steps` is what SQLite said, in the order it said it, and `UsesIndex`
is an honest reading of that prose rather than a structured field.
:::

## Waiting for projections

```cs
.QueryForNonStaleData(TimeSpan.FromSeconds(5))
```

It is a wait rather than SQL, and it survives being wrapped for a count, a page, an aggregate or a
reversal — the timeout is read by walking the subquery chain, so each wrap site does not have to
remember it.

## What is refused

Each of these throws a `BadLinqExpressionException` naming the operator, so you find out at the call
rather than through a slow query:

- Client-side evaluation of anything untranslatable
- `GroupBy` with no `Select`, and the element/result-selector overloads
- `Distinct()` over whole documents; `DistinctBy` after a `Select`
- Ordering by a member of a shaped projection
- An ordering key with no exact SQL translation — see [Ordering by a computed key](#ordering-by-a-computed-key)
- A negative index, or one computed from the document — see [Indexing](#indexing-into-arrays-and-lists)
- A join key comparer, and any operator but `Where` before a `RightJoin` — see
  [joins](/documents/querying/linq/joins#what-is-refused-by-name)
- A second `Select`
- After a join: keyset paging, JSON reads, and `Select` / `GroupBy` / `Distinct` / `DistinctBy`
- Ordering or range-comparing a string-stored enum
- `CompareTo()` against anything but the constant 0 — see [CompareTo()](#compareto)
- Inside a collection predicate: outer-scope references, member access on scalar elements, and bare
  element comparisons — see [Collections](#collections)
- A soft-delete or tenancy operator against a type that has no such column
- `Include()` combined with `Select`, `GroupBy`, a join, or any terminal that returns no documents —
  see [including related documents](/documents/querying/linq/includes#what-is-refused)
- A full-text operator against a type with no declared index, or against one whose tokenizer cannot
  serve it — see [full-text search](/documents/querying/linq/full-text#what-is-refused)
- Union shapes the stored JSON cannot tell apart — see [Union-typed members](#union-typed-members)

## Marten operators that are absent

**None, as of the full-text operators landing.** Every LINQ operator this page's Marten counterpart
lists now exists here, so a ported query compiles — though several mean something narrower, and the
[migration guide](/migration-guide#behaviour-that-differs) is where those are named.

Compiled queries (`ICompiledQuery<T>`) remain absent, on a
[measurement](https://github.com/JasperFx/fisher/issues/195) rather than by omission — building the
SQL is 4–11% of an ordinary Fisher query, so the absolute saving is around 2 µs.

## Nullable members and date parts

A member read off a stored value works in `Where`, `OrderBy`, `Select` and `GroupBy`:

```csharp
.Where(x => x.Quantity.Value > 2)     // the same as x.Quantity > 2
.Where(x => x.PlacedAt.Year == 2026)
.GroupBy(x => x.PlacedAt.Year)
```

`Year`, `Month`, `Day`, `Hour`, `Minute` and `Second` are read at the value's own offset, which is what
.NET means by them: 23:30 at `-02:00` on New Year's Eve is still the old year, even though it is the
next one in UTC.

Anything else below a stored value, such as `.Date`, `DayOfWeek` or a `TimeSpan`'s `TotalHours`, is refused
with a `BadLinqExpressionException`. Compare the whole value against a range instead:

```csharp
.Where(x => x.PlacedAt >= start && x.PlacedAt < end)
```
