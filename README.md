# Vettvangur.Algolia

Umbraco → Algolia indexer with per-culture indexes, a background queue/worker, and config-driven field selection.
One NuGet package supports Umbraco 13, 17, 18, and 19. NuGet selects the assembly for your project's target framework.

| Umbraco CMS | Target framework |
| --- | --- |
| 13 | `net8.0` |
| 17 or 18 | `net10.0` |
| 19 | `net11.0` |

## Highlights

🔤 Per-culture indexes — writes to <baseIndex>.<environment>.<culture> (e.g. searchindex.staging.en-us).
🧩 Config-driven — pick which document types and property aliases are indexed.
🧵 Background queue/worker — enqueue from notifications without blocking request or cache refresher threads.
🚦 Bounded channel — back-pressure handled internally; service uses non-blocking TryEnqueue + safe fallback.
🔁 Rebuild — rebuild all or a single base index by name.
🧰 Property mapping — Umbraco 19 uses `IPropertyValueHandler` to extract published values. Earlier versions use `PropertyIndexValueFactory`. Both support property converters and document enrichers.

---

## Installation

**NuGet package:** https://www.nuget.org/packages/Vettvangur.Algolia/  
Install via NuGet:

```bash
dotnet add package Vettvangur.Algolia
```

2) **Configure** (e.g. `appsettings.json`):

```json
{
  "Algolia": {
    "ApplicationId": "ALGOLIA_APP_ID",
    "AdminApiKey": "ALGOLIA_ADMIN_API_KEY",
	"SearchApiKey": "ALGOLIA_SEARCH_API_KEY",
	"Environment": "staging",
	"SearchCacheEnabled": true,
	"SearchCacheDurationMinutes": 5,
	"IncludeUserToken": true,
	"VaryCacheByUserToken": false,
    "EnforcePublisherOnly": true, // default: true → only Publisher servers push to Algolia
    "Indexes": [
      {
        "IndexName": "SearchIndex",
        "ContentTypes": [
          { "Alias": "article", "Properties": [ "title", "excerpt", "bodyText" ] },
          { "Alias": "event",   "Properties": [ "summary", "location" ] }
        ]
      }
    ]
  }
}
```

3) **Register services & notifications** (Composer):

```csharp
Services.AddVettvangurAlgolia();
```

4) **Build your index**:

If your site already has content, run a [manual rebuild](#rebuild-indexes-api) after installation.

---

## How it works

### Culture logic

Umbraco cache refresher → IAlgoliaIndexService (non-blocking) → Queue (bounded Channel)
    → AlgoliaIndexWorker (BackgroundService) → AlgoliaIndexExecutor → Algolia

Notifications: We listen to ContentCacheRefresherNotification. For refresh/branch refresh events,
we gather node IDs and call IAlgoliaIndexService.UpdateByIdsAsync(...) with CancellationToken.None (fire-and-forget).

Service: Uses TryEnqueue first (non-blocking). If the channel is full, it schedules a background write so the caller still returns immediately.

Queue: Channel<AlgoliaJob> with capacity 10,000, single reader, multiple writers, FullMode=Wait.

Worker: Drains whatever’s available and processes immediately (no artificial delays or coalescing windows).

Executor:

Loads IContent by ID via IContentService.

Builds per-culture buckets:

Variant doctypes → use CultureInfos and IsCulturePublished(culture).

Invariant doctypes → fan-out to all site languages from `ILanguageService` (`ILocalizationService` on Umbraco 13).

For each culture bucket:

Upsert: map to AlgoliaDocument, run enrichers, and SaveObjectsAsync in chunks (1,000).

Delete: use Key (Guid) per culture and DeleteObjectsAsync.

Index names are resolved as `<indexName>.<environment>.<culture>` and normalized to lowercase. `Environment` is optional; when omitted, the .NET host environment name is used.

---

## Public service

```csharp
public interface IAlgoliaIndexService
{
    /// Enqueue an update for a set of nodes (IDs). Non-blocking.
    Task UpdateByIdsAsync(int[] nodeId, CancellationToken ct = default);

    /// Enqueue a rebuild for all indexes, or a single base index (by name). Non-blocking.
    Task RebuildAsync(string? indexName = null, CancellationToken ct = default);
}
```

### Rebuild indexes API

For Umbraco 13, the package exposes a backoffice API endpoint for manually rebuilding Algolia indexes:

```http
POST /umbraco/backoffice/api/Algolia/RebuildIndexes
```

To rebuild one configured base index, pass its configured `IndexName` as a query string value:

```http
POST /umbraco/backoffice/api/Algolia/RebuildIndexes?indexName=SearchIndex
```

For Umbraco 17, 18, and 19, authorized backoffice users can call the versioned Management API endpoint.

```http
POST /umbraco/management/api/v{version}/algolia/rebuild-indexes
```

### Search service

```csharp
public interface IAlgoliaContentSearchService
{
    Task<AlgoliaContentSearchResult> SearchAsync(AlgoliaContentSearchRequest request, CancellationToken ct = default);
}

var result = await algoliaContentSearchService.SearchAsync(new AlgoliaContentSearchRequest
{
    IndexName = "SearchIndex",
    Culture = "en-US",
    Query = "umbraco",
    Page = 0,
    HitsPerPage = 20,
    UserToken = "anonymous-user-id"
}, ct);
```

The example above searches `searchindex.staging.en-us` when `Environment` is `staging`.
When `SearchCacheEnabled` is `true`, search responses are cached in memory for `SearchCacheDurationMinutes`.
`IncludeUserToken` defaults to `true` and sends `UserToken` to Algolia when provided. Use a pseudonymous token only; don't include personally identifiable information.
`VaryCacheByUserToken` controls whether cached search responses are unique per user token.

---

## Troubleshooting

- **No worker logs?** Ensure `builder.Services.AddVettvangurAlgolia()` runs.

---

# Extensibility

## Algolia Document Enricher

Use an **enricher** to add or tweak fields on the document that gets sent to Algolia.

### How to use

1) **Create an enricher**
```csharp
using Vettvangur.Algolia;
using Umbraco.Cms.Core.Models.PublishedContent;
using System.Linq;

public sealed class AncestorsEnricher : IAlgoliaDocumentEnricher
{
    // Optional: run order if you register multiple enrichers (lower runs first)
    public int Order => 100;

    public void Enrich(AlgoliaDocument doc, AlgoliaEnrichmentContext ctx)
    {
        var cul = ctx.Culture;
        var c = ctx.Content;

        // Add top-level Algolia attributes (must be JSON-serializable)
        doc.TryAddField("parentName", cul == null ? c.Parent?.Name : c.Parent?.Name(cul));
        doc.TryAddField("ancestors", c.Ancestors()
            .Select(a => cul == null ? a.Name : a.Name(cul))
            .ToArray());
    }
}
```

2) **Register it** (after `AddVettvangurAlgolia()`):
```csharp
// Program.cs / Composer
builder.Services.AddVettvangurAlgolia();
builder.Services.AddSingleton<IAlgoliaDocumentEnricher, AncestorsEnricher>();
```

That’s it—during indexing, your enricher runs **once per (node, culture)** right after the package maps the document, and before it’s pushed to the `<baseIndex>.<environment>.<culture>` index.

### Notes
- Put your custom fields at the top level with `doc.TryAddField(alias, value)`.
- Reserved metadata fields (`objectID`, `nodeId`, `contentTypeAlias`, `url`, `name`, `updateDate`, `updateDateUnixSecond`, `createDate`, `createDateUnixSecond`) can't be overwritten by custom fields.
- Use `ctx.Culture` with `Name(culture)`, `Url(culture)`, and `Value(alias, culture)` to stay language-correct.
- If you add multiple enrichers, `Order` controls who runs first; later enrichers can overwrite earlier fields.

---

## Property Transforms (`|unix`)

Index configuration supports **property transform directives**.  
A transform tells the indexer to **emit an additional derived field** in Algolia, while keeping the original property unchanged.

Currently supported transform:

- `|unix` – emits a Unix timestamp (seconds)
- `|unixms` – emits a Unix timestamp (milliseconds)

### Why this exists

Algolia sorting, filtering, and range queries work best with numeric fields.  
Umbraco date properties are typically indexed as strings (ISO format), which are not ideal for these operations.

Using `|unix` gives you **both**:
- the original date string (for display/debugging)
- a numeric timestamp (for filtering, sorting, and range queries)

---

### Configuration example

```json
{
  "Alias": "docAlias",
  "Properties": [
    "title",
    "date|unix",
    "summary"
  ]
}
```

## Custom Property Value Converters

You can plug into the mapping step and **transform individual property values** before they are sent to Algolia.  
This is useful for things like JSON strings, custom property editors, or shaping values for search (e.g., turning a picker into a small JSON object).

> ✅ **Included by default:** converters for **Media Picker** and **Content Picker** are already registered.  
> They output clean, JSON-serializable shapes (URL/name/etc. for media; id/url/name/etc. for content).

---

### When to create a converter

Create a converter if you need to:
- Parse a **JSON** string into a JSON object/array.
- Shape a **picker** (custom editor) into a specific structure for search.
- Normalize values (e.g., dates, numbers) or compute a derived value **per property**.

If you want to add **extra fields** that don’t belong to a single property, use the `IAlgoliaDocumentEnricher` hook instead.

---

### How it works

During mapping, for each whitelisted property the library:
1. Reads the published property through Umbraco's indexing API.
2. Runs every registered `IAlgoliaPropertyValueConverter` whose `CanHandle` returns `true` for that property.
3. Writes the **converted** (JSON-serializable) value as a top-level Algolia attribute.

On Umbraco 19, converters receive a space-separated string of values from invariant fields and fields matching the current index culture. Dates use ISO 8601 and numbers use invariant formatting. If no handler supports the editor, the input is the published property value as a string.

Converters run in ascending `Order` (lower first). If multiple converters modify the same value, **the last one wins**.

---

## Create your own converter

1) **Implement the interface**
```csharp
using System;
using Vettvangur.Algolia;
using Umbraco.Cms.Core.Models.PublishedContent;

public sealed class MyJsonAliasConverter : IAlgoliaPropertyValueConverter
{
    // Run after built-in converters (which default to Order = 0)
    public int Order => 100;

    // Only handle specific property aliases
    public bool CanHandle(AlgoliaPropertyContext ctx)
        => string.Equals(ctx.Property.Alias, "myJson", StringComparison.OrdinalIgnoreCase);

    public object? Convert(AlgoliaPropertyContext ctx, object? source)
    {
        if (source is not string s || string.IsNullOrWhiteSpace(s))
            return source;

        try
        {
            // Turn JSON text into a JSON object/array (Algolia-friendly shape)
            return System.Text.Json.JsonSerializer.Deserialize<object>(s);
        }
        catch
        {
            // If parsing fails, keep original
            return source;
        }
    }
}
```

2) **Register it** (after `AddVettvangurAlgolia()`)
```csharp
// Program.cs / Composer
builder.Services.AddVettvangurAlgolia();
builder.Services.AddSingleton<IAlgoliaPropertyValueConverter, MyJsonAliasConverter>();
```

That’s it—when the property is processed, your converter will run and the converted value will be sent to Algolia.

---

### Example: return only the media URL for a Media Picker

> Built-in **Media Picker** converter returns a rich object. If you prefer just the URL, add a converter with a higher `Order` to override the value.

```csharp
using System.Collections.Generic;
using System.Linq;
using Vettvangur.Algolia;
using Umbraco.Cms.Core.Models.PublishedContent;

public sealed class MediaUrlOnlyConverter : IAlgoliaPropertyValueConverter
{
    public int Order => 500; // run after the built-in

    public bool CanHandle(AlgoliaPropertyContext ctx)
        => string.Equals(ctx.Property.PropertyType.EditorAlias, "Umbraco.MediaPicker3", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ctx.Property.PropertyType.EditorAlias, "Umbraco.MediaPicker", StringComparison.OrdinalIgnoreCase);

    public object? Convert(AlgoliaPropertyContext ctx, object? source)
    {
        // If the built-in already resolved to IPublishedContent shape, just take the URL
        if (source is IPublishedContent media)
            return ctx.Culture == null ? media.Url() : media.Url(ctx.Culture);

        if (source is IEnumerable<IPublishedContent> many)
            return many.Select(m => ctx.Culture == null ? m.Url() : m.Url(ctx.Culture)).ToArray();

        // Otherwise, keep original (built-in converter may have already shaped it)
        return source;
    }
}
```

Register it the same way:
```csharp
builder.Services.AddSingleton<IAlgoliaPropertyValueConverter, MediaUrlOnlyConverter>();
```

---

### Notes & tips

- **Scope**: Converters are called on the background worker; keep them stateless and fast (no network I/O).
- **Culture**: Use `ctx.Culture` with `Name(culture)`, `Url(culture)`, and `Value(alias, culture)` for language-correct values.
- **Serializable values**: Return primitives/strings, arrays/lists, or dictionaries/POCOs that serialize cleanly to JSON.
- **Targeting**: Use `ctx.Property.Alias` for per-alias logic, or `ctx.Property.PropertyType.EditorAlias` for editor-based logic. You also get the `ctx.BaseIndexName` if you need index-specific behavior.

## Block List and Block Grid content pickers

Use `BlockContentPickers` to index properties from content selected by a Content Picker or MNTP inside a Block List or Block Grid block. The extracted values are added to the containing page's Algolia record.

```json
{
  "Alias": "article",
  "Properties": [ "title", "bodyText" ],
  "BlockContentPickers": [
    {
      "ContainerAlias": "content",
      "BlockAliases": [ "faqBlock" ],
      "PickerAliases": [ "faqItem" ],
      "ReferencedProperties": [ "question", "answer" ],
      "OutputAlias": "faqContent"
    }
  ]
}
```

- `ContainerAlias` is the page property using either Block List or Block Grid.
- `BlockAliases` limits processing to selected block element types.
- `PickerAliases` names the picker properties within those blocks.
- `ReferencedProperties` names the properties to extract from each selected content item.
- `OutputAlias` is the searchable Algolia attribute that receives the flattened text.

Multiple rules may be configured for a content type. Rich text is reduced to plain text, values are resolved for the indexed culture, and unresolved or unpublished referenced content is skipped.

When `BlockContentPickers` is configured, publishing a referenced content item also queues document pages that reference it for reindexing. This uses Umbraco's tracked content relations, which are automatically maintained for pickers in Block List and Block Grid values.


## License

MIT
