# Multi Stream Projections

One document built from events across **many** streams.

```cs
public partial class SalesByCustomer : MultiStreamProjection<CustomerSales, string>
{
    public SalesByCustomer()
    {
        Identity<OrderPlaced>(e => e.Customer);
        Identity<OrderRefunded>(e => e.Customer);
    }

    public void Apply(OrderPlaced e, CustomerSales view) => view.Total += e.Total;
    public void Apply(OrderRefunded e, CustomerSales view) => view.Total -= e.Amount;
}
```

```cs
opts.Projections.Add(new SalesByCustomer(), ProjectionLifecycle.Async);
```

::: warning
The class must be **`partial`** — the dispatcher is source-generated into it.
:::

## Grouping

Three ways to say which document an event belongs to:

```cs
// One document
Identity<OrderPlaced>(e => e.Customer);

// Several documents
Identities<OrderShipped>(e => e.CustomerIds);

// Fan out a collection member into one event per element
FanOut<OrderPlaced, OrderLine>(e => e.Lines);
```

And for anything those cannot express, a custom grouper via `CustomGrouping(...)`.

If your events carry [DCB tags](/events/dcb), `IdentityFromTag<TTag>()` groups them by a tag type instead, and the daemon
finds one document's events through the tag table. See [A projected document per tag value](/events/dcb#projecting-by-tag).
When the tag is the projection's only grouping, [`SingleTagProjection`](/events/projections/single-tag-projections)
(Fisher 2.1) declares `IdentityFromTag<TTag>()` for you, and an `[AggregateByTag]` document does without a projection
class at all.

## Lifecycles

Both [inline](/events/projections/inline) and [async](/events/projections/async-daemon) work.

::: tip
**Async is usually the right choice for a multi-stream projection**, and on SQLite there is an extra
reason. An inline multi-stream projection turns every append into a write to a document that other
streams' appends also write to — so unrelated commands contend for the same rows, on top of already
contending for the file's single write lock. The daemon does that work on one thread, out of the
request path.
:::

## A single global document {#a-single-global-document}

A sales report, a dashboard total, or any other read model that exists exactly once is a multi-stream projection whose
identity rules all return the same well-known id. No special projection type is needed, and a dedicated one wouldn't be
any faster.

Two events contribute to the report:

<!-- snippet: sample_global_document_events -->
<a id='snippet-sample_global_document_events'></a>
```cs
public record FolioSettled(Guid BookingId, decimal TotalCharges);

public record FolioRefunded(Guid BookingId, decimal Amount);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/global_document_samples.cs#L15-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The document carries its own well-known id, and every `Identity()` rule returns it. The `Apply()` methods are written
as usual:

<!-- snippet: sample_global_document_projection -->
<a id='snippet-sample_global_document_projection'></a>
```cs
public class SalesReport
{
    // The one well-known identity. Every contributing event maps to it
    public const string TheReport = "sales";

    public string Id { get; set; } = TheReport;
    public decimal TotalRevenue { get; set; }
    public int TransactionCount { get; set; }
    public decimal AverageBookingValue { get; set; }
}

public partial class SalesReportProjection : MultiStreamProjection<SalesReport, string>
{
    public SalesReportProjection()
    {
        // One Identity() rule per contributing event type, all naming the same document.
        // A common interface or base type on the events would need just one rule
        Identity<FolioSettled>(_ => SalesReport.TheReport);
        Identity<FolioRefunded>(_ => SalesReport.TheReport);
    }

    public void Apply(FolioSettled e, SalesReport report)
    {
        report.TotalRevenue += e.TotalCharges;
        report.TransactionCount++;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }

    public void Apply(FolioRefunded e, SalesReport report)
    {
        report.TotalRevenue -= e.Amount;
        report.AverageBookingValue = Math.Round(report.TotalRevenue / report.TransactionCount, 2);
    }
}
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/global_document_samples.cs#L21-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register it as `Async`:

<!-- snippet: sample_registering_global_document_projection -->
<a id='snippet-sample_registering_global_document_projection'></a>
```cs
// Async: the daemon is the only writer of the one row every contributing event updates
options.Projections.Add(new SalesReportProjection(), ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/global_document_samples.cs#L62-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_global_document_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every contributing event updates the same row, which is the contention the tip above describes at its worst: an
`Inline` registration has every append of one of those events write the report. The daemon is the only writer of an
`Async` projection's documents, and it folds a whole batch of events into the report in one update.

Read it by its id:

<!-- snippet: sample_reading_global_document -->
<a id='snippet-sample_reading_global_document'></a>
```cs
var report = await session.LoadAsync<SalesReport>(SalesReport.TheReport, token);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/global_document_samples.cs#L82-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_global_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From an HTTP endpoint, `StreamOne` from [Fisher.AspNetCore](/documents/aspnetcore) writes the stored JSON to the response
without deserializing it. The report carries no version, so it is served without an ETag. Wolverine HTTP endpoints can return it
too, and Wolverine's `[Entity]` attribute loads the document as an argument when the request carries its id, for
example from a `/reports/{id}` route.

<!-- snippet: sample_streaming_global_document -->
<a id='snippet-sample_streaming_global_document'></a>
```cs
public static StreamOne<SalesReport> GetSalesReport(IQuerySession session) =>
    // The stored JSON goes straight to the response, with a 404 until the daemon has written the report.
    // The report carries no version, so it is served without an ETag (fisher#769)
    new(session.Query<SalesReport>().Where(x => x.Id == SalesReport.TheReport));
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.AspNetCore.Tests/global_document_streaming.cs#L39-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_streaming_global_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Under conjoined tenancy

With [conjoined tenancy](/events/multitenancy#conjoined-tenancy) on the events, the projection's documents have to be
conjoined as well, and each tenant gets its own copy of the global document. Every tenant has a `"sales"` report, made
from that tenant's events and read through a session opened for that tenant:

<!-- snippet: sample_global_document_under_conjoined_tenancy -->
<a id='snippet-sample_global_document_under_conjoined_tenancy'></a>
```cs
options.Events.TenancyStyle = TenancyStyle.Conjoined;

// The projected document has to be conjoined too. Each tenant then gets its own "sales" report
options.Schema.For<SalesReport>().MultiTenanted();

options.Projections.Add(new SalesReportProjection(), ProjectionLifecycle.Async);
```
<sup><a href='https://github.com/JasperFx/fisher/blob/main/src/Fisher.Tests/Documentation/global_document_samples.cs#L70-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_document_under_conjoined_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Slices and the operation queue

The daemon fans a batch's slices out concurrently, and they all queue onto **the same** session.

::: warning
That is why the session's operation queue is guarded. `List<T>.Add` is not thread-safe and fails
silently here: two concurrent adds can leave the count incremented once, so one slice's document write
never reaches the batch — which then commits the progression row for a range whose documents were only
partly written.

It presented as a multi-stream rebuild intermittently missing one slice's document. If you are
extending Fisher, the queue's guard is not optional.
:::

## Rebuilds

```cs
await daemon.RebuildProjectionAsync("SalesByCustomer", token);
```

A multi-stream projection almost always needs a rebuild when its grouping changes, because the
grouping decides which document an event contributed to.

::: warning
Test the rebuild with a row the replay **cannot** recreate. A replay rewrites every document it can
still produce, so a broken teardown is invisible against live data.
:::

## Reading the result

An ordinary document:

```cs
var sales = await session.LoadAsync<CustomerSales>("acme");

var top = await session.Query<CustomerSales>()
    .OrderByDescending(x => x.Total)
    .Take(10)
    .ToListAsync();
```

To wait for the daemon to catch up:

```cs
var top = await session.Query<CustomerSales>()
    .QueryForNonStaleData(TimeSpan.FromSeconds(5))
    .OrderByDescending(x => x.Total)
    .ToListAsync();
```

## Aggregate caching

Within a batch, slices for the same document reuse an in-flight entity rather than re-reading it. That
is also what lets a [composite projection's](/events/projections/composite) later stage see an earlier
stage's work — the cache, not the database.
