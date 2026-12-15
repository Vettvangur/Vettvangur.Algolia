using Algolia.Search.Clients;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Globalization;
using Umbraco.Cms.Core.Models;
#if NET11_0_OR_GREATER
using Umbraco.Cms.Core.Search.Indexing;
using PropertyIndexingCollection = Umbraco.Cms.Core.Search.Indexing.Collection.PropertyValueHandlerCollection;
#else
using PropertyIndexingCollection = Umbraco.Cms.Core.PropertyEditors.PropertyEditorCollection;
#endif
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Infrastructure.Persistence.Querying;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;
namespace Vettvangur.Algolia;

internal sealed class AlgoliaIndexExecutor
{
	private readonly ILogger<AlgoliaIndexExecutor> _logger;
	private readonly ISearchClient _client;
	private readonly AlgoliaConfig _config;
	private readonly IReadOnlyList<IAlgoliaDocumentEnricher> _enrichers;
	private readonly IReadOnlyList<IAlgoliaPropertyValueConverter> _propConverters;
	private readonly IContentService _contentService;
	private readonly IServiceProvider _serviceProvider;
	private readonly PropertyIndexingCollection _propertyIndexing;
	private readonly IContentTypeService _contentTypeService;
	private readonly IPublishedUrlProvider _urlProvider;
	private readonly IUmbracoContextFactory _umbracoContextFactory;
	private readonly IScopeProvider _scopeProvider;
	private readonly IMemoryCache _cache;
	private readonly string _environment;

	public AlgoliaIndexExecutor(
		ILogger<AlgoliaIndexExecutor> logger,
		ISearchClient client,
		IOptions<AlgoliaConfig> config,
		IContentService contentService,
		IServiceProvider serviceProvider,
		PropertyIndexingCollection propertyIndexing,
		IContentTypeService contentTypeService,
		IPublishedUrlProvider urlProvider,
		IUmbracoContextFactory umbracoContextFactory,
		IScopeProvider scopeProvider,
		IMemoryCache cache,
		IHostEnvironment hostEnvironment,
		IEnumerable<IAlgoliaDocumentEnricher>? enrichers = null,
		IEnumerable<IAlgoliaPropertyValueConverter>? propConverters = null)
	{
		_logger = logger;
		_client = client;
		_config = config.Value;
		_enrichers = (enrichers ?? Array.Empty<IAlgoliaDocumentEnricher>())
			  .OrderBy(e => e.Order)
			  .ToList();
		_propConverters = (propConverters ?? Array.Empty<IAlgoliaPropertyValueConverter>())
						  .OrderBy(c => c.Order).ToList();
		_contentService = contentService;
		_serviceProvider = serviceProvider;
		_propertyIndexing = propertyIndexing;
		_contentTypeService = contentTypeService;
		_urlProvider = urlProvider;
		_umbracoContextFactory = umbracoContextFactory;
		_scopeProvider = scopeProvider;
		_cache = cache;
		_environment = string.IsNullOrWhiteSpace(_config.Environment) ? hostEnvironment.EnvironmentName : _config.Environment.Trim();
	}

	// ---------- Public API ----------

	public async Task RebuildAsync(string? indexName = null, CancellationToken ct = default)
	{
		_logger.LogInformation(indexName is null
			? "Starting full index rebuild"
			: "Starting index rebuild for {IndexName}", indexName);

		var indexes = string.IsNullOrEmpty(indexName) ? _config.Indexes : _config.Indexes.Where(x => x.IndexName.InvariantEquals(indexName));

		var allCultures = await GetAllCulturesAsync();

		var readProperty = CreatePropertyReader(allCultures);
		var documentsByIndexName = new Dictionary<string, List<AlgoliaDocument>>(StringComparer.OrdinalIgnoreCase);

		foreach (var index in indexes)
		{
			if (string.IsNullOrWhiteSpace(index.IndexName)) continue;

			var typeAliases = (index.ContentTypes ?? Enumerable.Empty<AlgoliaIndexContentType>())
				.Select(ct => ct.Alias)
				.Where(a => !string.IsNullOrWhiteSpace(a))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			foreach (var alias in typeAliases)
			{
				_logger.LogInformation("Building index for {ContentType}", alias);

				var contentType = _contentTypeService.Get(alias);

				if (contentType is null) continue;

				var entitiesForIndex = new List<IContent>();
				const int pageSize = 250;
				var page = 0;
				long total;
				var filter = new Query<IContent>(_scopeProvider.SqlContext).Where(x => !x.Trashed);

				do
				{
					var pageItems = _contentService.GetPagedOfType(contentType.Id, page, pageSize, out total, filter)
												   .Where(x => !x.Trashed);
					entitiesForIndex.AddRange(pageItems);
					page++;
				} while (entitiesForIndex.Count < total);

				_logger.LogInformation("Building index for {ContentType} with {Count} items", alias, entitiesForIndex.Count());

				var (entitiesToUpsertByCulture, entitiesToDeleteByCulture)
					= BuildPerCultureBuckets(entitiesForIndex, allCultures);

				foreach (var (culture, list) in entitiesToUpsertByCulture)
				{
					var indexNameWithCulture = ResolveIndexName(index.IndexName, culture);

					var documents = list
						.Select(x =>
						{
							var allowedProps =
								index.ContentTypes?
									.FirstOrDefault(ct => ct.Alias.Equals(x.ContentType.Alias, StringComparison.OrdinalIgnoreCase))
									?.Properties?
									.Where(p => !string.IsNullOrWhiteSpace(p))
									.Select(ConfiguredField.Parse)
									.Where(f => !string.IsNullOrWhiteSpace(f.Alias))
									.GroupBy(f => f.Alias, StringComparer.OrdinalIgnoreCase)
									.ToDictionary(g => g.Key, g => g.Last().Transform, StringComparer.OrdinalIgnoreCase);

							if (allowedProps == null || allowedProps.Count == 0)
							{
								allowedProps = x.Properties
									.Select(p => p.Alias)
									.Where(a => !string.IsNullOrWhiteSpace(a))
									.Distinct(StringComparer.OrdinalIgnoreCase)
									.ToDictionary(a => a, _ => AlgoliaFieldTransform.None, StringComparer.OrdinalIgnoreCase);
							}

							return MapAndEnrichForCulture(
								x,
								culture,
								index.IndexName,
								allowedProps,
								readProperty
							);
						})
						.OfType<AlgoliaDocument>()
						.ToList();

					if (!documentsByIndexName.TryGetValue(indexNameWithCulture, out var aggregatedDocuments))
					{
						aggregatedDocuments = new List<AlgoliaDocument>();
						documentsByIndexName[indexNameWithCulture] = aggregatedDocuments;
					}

					aggregatedDocuments.AddRange(documents);
				}

			}

		}

		foreach (var (finalIndexName, documents) in documentsByIndexName)
		{
			try
			{
				await _client.ReplaceAllObjectsAsync(
					indexName: finalIndexName,
					objects: documents,
					batchSize: 500,
					cancellationToken: ct
				);

				_logger.LogInformation("Rebuilt index {IndexName} with {Count} documents", finalIndexName, documents.Count);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex,
					"Failed to rebuild index {IndexName}",
					finalIndexName);
				throw;
			}
		}

		_logger.LogInformation(indexName is null
			? "Full index rebuild complete"
			: "Index rebuild for {IndexName} complete", indexName);
	}

	public async Task UpdateByIdsAsync(int[] ids, CancellationToken ct = default)
	{
		if (ids == null || ids.Length == 0) return;

		var entities = _contentService.GetByIds(ids).Where(x => !x.Trashed).ToList();
		if (entities.Count == 0) return;

		var allCultures = await GetAllCulturesAsync();

		var readProperty = CreatePropertyReader(allCultures);

		foreach (var index in _config.Indexes)
		{
			if (string.IsNullOrWhiteSpace(index.IndexName)) continue;

			var typeAliases = (index.ContentTypes ?? Enumerable.Empty<AlgoliaIndexContentType>())
				.Select(ct => ct.Alias)
				.Where(a => !string.IsNullOrWhiteSpace(a))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			if (typeAliases.Count == 0) continue;

			var entitiesForIndex = entities
				.Where(e => typeAliases.Contains(e.ContentType.Alias))
				.DistinctBy(e => e.Id)
				.ToList();

			if (entitiesForIndex.Count == 0) continue;

			var (entitiesToUpsertByCulture, entitiesToDeleteByCulture)
				= BuildPerCultureBuckets(entitiesForIndex, allCultures);

			foreach (var (culture, list) in entitiesToUpsertByCulture)
			{
				var distinct = list.DistinctBy(x => x.Id).ToList();
				if (distinct.Count == 0) continue;

				await UpsertByNodesByCultureAsync(distinct, culture, index, readProperty, ct);
			}

			foreach (var (culture, keySet) in entitiesToDeleteByCulture)
			{
				if (keySet.Count == 0) continue;

				await DeleteAsync(keySet, culture, index, ct);
			}
		}
	}

	private string ResolveIndexName(string indexName, string culture)
		=> AlgoliaIndexNameResolver.Resolve(indexName, culture, _environment);

	private static (
		Dictionary<string, List<IContent>> UpsertsByCulture,
		Dictionary<string, HashSet<string>> DeletesByCulture
	) BuildPerCultureBuckets(IEnumerable<IContent> entitiesForIndex, IEnumerable<string> allCultures)
	{
		var upserts = new Dictionary<string, List<IContent>>(StringComparer.OrdinalIgnoreCase);
		var deletes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

		foreach (var e in entitiesForIndex)
		{
			if (e.ContentType.Variations.VariesByCulture())
			{
				var cultures = (e.CultureInfos?.Values.Select(ci => ci.Culture) ?? Enumerable.Empty<string>())
							   .Where(c => !string.IsNullOrWhiteSpace(c));

				foreach (var cul in cultures)
				{
					if (e.IsCulturePublished(cul))
						AddList(upserts, cul, e);
					else
						AddSet(deletes, cul, e.Key.ToString());
				}
			}
			else
			{
				foreach (var cul in allCultures)
				{
					if (string.IsNullOrWhiteSpace(cul)) continue;

					if (e.Published)
						AddList(upserts, cul, e);
					else
						AddSet(deletes, cul, e.Key.ToString());
				}
			}
		}

		return (upserts, deletes);

		// --- local helpers ---
		static void AddList(Dictionary<string, List<IContent>> dict, string culture, IContent item)
		{
			if (!dict.TryGetValue(culture, out var list))
				dict[culture] = list = new List<IContent>();
			list.Add(item);
		}

		static void AddSet(Dictionary<string, HashSet<string>> dict, string culture, string key)
		{
			if (!dict.TryGetValue(culture, out var set))
				dict[culture] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			set.Add(key);
		}
	}

	private async Task UpsertByNodesByCultureAsync(IEnumerable<IContent> nodes, string culture, AlgoliaIndex index, Func<AlgoliaPropertyContext, object?> readProperty, CancellationToken ct)
	{
		var docs = new List<AlgoliaDocument>();

		foreach (var node in nodes)
		{
			var allowedProps =
				index.ContentTypes?
					.FirstOrDefault(ct => ct.Alias.Equals(node.ContentType.Alias, StringComparison.OrdinalIgnoreCase))
					?.Properties?
					.Where(p => !string.IsNullOrWhiteSpace(p))
					.Select(ConfiguredField.Parse)
					.Where(f => !string.IsNullOrWhiteSpace(f.Alias))
					.GroupBy(f => f.Alias, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => g.Last().Transform, StringComparer.OrdinalIgnoreCase);

			if (allowedProps == null || allowedProps.Count == 0)
			{
				allowedProps = node.Properties
					.Select(p => p.Alias)
					.Where(a => !string.IsNullOrWhiteSpace(a))
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.ToDictionary(a => a, _ => AlgoliaFieldTransform.None, StringComparer.OrdinalIgnoreCase);
			}

			AlgoliaDocument? doc = null;

			try
			{
				doc = MapAndEnrichForCulture(node, culture, index.IndexName, allowedProps, readProperty);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex,
					"Failed to map/enrich node {Id} for culture {Culture}", node.Id, culture);
			}
			if (doc == null) continue;
			docs.Add(doc);
		}

		if (docs.Count == 0) return;

		var indexName = ResolveIndexName(index.IndexName, culture);
		_logger.LogDebug("Save {Count} objects to {IndexName}", docs.Count, indexName);

		var resp = await _client.SaveObjectsAsync(
			indexName: indexName,
			objects: docs,
			batchSize: 1000,
			waitForTasks: true,
			options: null,
			cancellationToken: ct);
	}

	public async Task DeleteAsync(IEnumerable<string> nodeKeys, string culture, AlgoliaIndex index, CancellationToken ct = default)
	{
		if (string.IsNullOrWhiteSpace(culture)) return;

		var indexName = ResolveIndexName(index.IndexName, culture);

		_logger.LogDebug("Delete {Count} objects from {IndexName}", nodeKeys.Count(), indexName);

		await _client.DeleteObjectsAsync(
			indexName: indexName,
			objectIDs: nodeKeys,
			batchSize: 1000,
			waitForTasks: false,
			options: null,
			cancellationToken: ct);
	}

	private AlgoliaDocument? MapDocument(
	IContent c,
	string? culture,
	string baseIndexName,
	Dictionary<string, AlgoliaFieldTransform> allowedProps,
	Func<AlgoliaPropertyContext, object?> readProperty)
	{
		using var contextReference = _umbracoContextFactory.EnsureUmbracoContext();

		var variesByCulture = c.ContentType.Variations.VariesByCulture();
		var name = variesByCulture && culture != null ? c.GetCultureName(culture) ?? "" : c.Name ?? "";
		if (string.IsNullOrEmpty(name)) return null;

		var url = variesByCulture && culture != null ? _urlProvider.GetUrl(c.Id, culture: culture) : _urlProvider.GetUrl(c.Id);

		var doc = new AlgoliaDocument
		{
			ObjectID = c.Key.ToString(),
			NodeId = c.Id,
			ContentTypeAlias = c.ContentType.Alias,
			Url = url,
			Name = name,
			UpdateDate = c.UpdateDate,
			CreateDate = c.CreateDate,
			Data = new Dictionary<string, object>()
		};

		foreach (var kvp in allowedProps)
		{
			var alias = kvp.Key;
			var transform = kvp.Value;

			var prop = c.Properties.FirstOrDefault(x => x.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
			if (prop is null) continue;

			var propCulture = prop.PropertyType.Variations.VariesByCulture() ? culture : null;

			var ctx = new AlgoliaPropertyContext(c, prop, propCulture, culture, baseIndexName);
			var converted = ConvertProperty(ctx, readProperty(ctx));

			if (HasIndexableValue(converted))
				doc.TryAddField(alias, converted!);

			if (HasIndexableValue(converted) && transform != AlgoliaFieldTransform.None)
			{
				var unixValue = transform switch
				{
					AlgoliaFieldTransform.UnixSeconds => TryToUnix(converted, unixMilliseconds: false),
					AlgoliaFieldTransform.UnixMilliseconds => TryToUnix(converted, unixMilliseconds: true),
					_ => null
				};

				if (unixValue is not null)
				{
					var derivedAlias = $"{alias}Unix";

					doc.TryAddField(derivedAlias, unixValue);
				}
			}
		}

		return doc;
	}

	private AlgoliaDocument? MapAndEnrichForCulture(
		IContent content,
		string? culture,
		string baseIndexName,
		Dictionary<string, AlgoliaFieldTransform> allowedProps,
		Func<AlgoliaPropertyContext, object?> readProperty)
	{
		var doc = MapDocument(content, culture, baseIndexName, allowedProps, readProperty);
		if (doc is null || _enrichers.Count == 0) return doc;

		var ctx = new AlgoliaEnrichmentContext(
			Content: content,
			Culture: culture,
			BaseIndexName: baseIndexName,
			AllowedPropertyAliases: allowedProps
		);

		foreach (var enricher in _enrichers)
			enricher.Enrich(doc, ctx);

		doc.RemoveReservedFields();

		return doc;
	}

	private object? ConvertProperty(AlgoliaPropertyContext ctx, object? value)
	{
		foreach (var c in _propConverters)
		{
			if (c.CanHandle(ctx))
				value = c.Convert(ctx, value);
		}
		return value;
	}

	private static bool HasIndexableValue(object? value)
		=> value switch
		{
			null => false,
			string s => !string.IsNullOrWhiteSpace(s),
			_ => true
		};

	private Func<AlgoliaPropertyContext, object?> CreatePropertyReader(string[] cultures)
	{
#if NET11_0_OR_GREATER
		return ReadPropertyValue;
#else
		var contentTypes = _cache.GetOrCreate("umbraco:contenttypes:byKey", entry =>
		{
			entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
			return _contentTypeService.GetAll().ToDictionary(x => x.Key);
		})!;
		return ctx => ReadPropertyValue(ctx.Property, ctx.PropCulture, cultures, contentTypes);
#endif
	}

#if NET11_0_OR_GREATER
	private object? ReadPropertyValue(AlgoliaPropertyContext ctx)
	{
		var handler = _propertyIndexing.GetPropertyValueHandler(ctx.Property.PropertyType);
		if (handler is null)
			return ctx.Property.GetValue(ctx.PropCulture, published: true)?.ToString();

		// An invariant block can contain fields for several cultures on a variant page.
		var fields = handler.GetIndexFields(ctx.Property, ctx.PropCulture, null, true, ctx.Content)
			.Where(field => field.Segment is null && (field.Culture is null ||
				string.Equals(field.Culture, ctx.NodeCulture, StringComparison.OrdinalIgnoreCase)));

		return string.Join(' ', fields.SelectMany(field => GetValues(field.Value)));
	}

	private static IEnumerable<string> GetValues(IndexValue value)
	{
		foreach (var text in value.TextsR1 ?? []) yield return text;
		foreach (var text in value.TextsR2 ?? []) yield return text;
		foreach (var text in value.TextsR3 ?? []) yield return text;
		foreach (var text in value.Texts ?? []) yield return text;
		foreach (var keyword in value.Keywords ?? []) yield return keyword;
		foreach (var number in value.Integers ?? []) yield return number.ToString(CultureInfo.InvariantCulture);
		foreach (var number in value.Decimals ?? []) yield return number.ToString(CultureInfo.InvariantCulture);
		foreach (var date in value.DateTimeOffsets ?? []) yield return date.ToString("O", CultureInfo.InvariantCulture);
	}
#else
	private object? ReadPropertyValue(IProperty property, string? culture, IEnumerable<string> availableCultures, IDictionary<Guid, IContentType> contentTypeDictionary)
	{
		var propertyEditor = _propertyIndexing.FirstOrDefault(p => p.Alias == property.PropertyType.PropertyEditorAlias);
		if (propertyEditor == null)
		{
			return default;
		}

		var indexValues  = propertyEditor.PropertyIndexValueFactory.GetIndexValues(
			property,
			culture,
			null,
			true,
			availableCultures,
			contentTypeDictionary);

		if (indexValues == null || !indexValues.Any()) return new KeyValuePair<string, object>(property.Alias, string.Empty);

		var indexValue = indexValues.First();

		string returnValue;
#if NET10_0_OR_GREATER
		returnValue = indexValue.Values.FirstOrDefault()?.ToString() ?? "";
#else
		returnValue = indexValue.Value.FirstOrDefault()?.ToString() ?? "";
#endif

		return returnValue;
	}
#endif

	private async Task<string[]> GetAllCulturesAsync()
	{
		return await _cache.GetOrCreateAsync("umbraco:languages:all", async entry =>
		{
			entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);

			// Use the target framework's supported API rather than assembly-name reflection.
#if NET10_0_OR_GREATER
			var languages = await _serviceProvider.GetRequiredService<ILanguageService>().GetAllAsync();
#else
			var languages = _serviceProvider.GetRequiredService<ILocalizationService>().GetAllLanguages();
#endif
			return languages
				.Select(language => language.IsoCode)
				.Where(isoCode => !string.IsNullOrWhiteSpace(isoCode))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}) ?? Array.Empty<string>();
	}

	internal readonly record struct ConfiguredField(string Alias, AlgoliaFieldTransform Transform)
	{
		public static ConfiguredField Parse(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
				return new ConfiguredField(string.Empty, AlgoliaFieldTransform.None);

			var parts = raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

			var alias = parts[0];

			if (parts.Length < 2)
				return new ConfiguredField(alias, AlgoliaFieldTransform.None);

			return parts[1].ToLowerInvariant() switch
			{
				"unix" => new ConfiguredField(alias, AlgoliaFieldTransform.UnixSeconds),
				"unixms" => new ConfiguredField(alias, AlgoliaFieldTransform.UnixMilliseconds),
				_ => new ConfiguredField(alias, AlgoliaFieldTransform.None)
			};
		}
	}

	private static object? TryToUnix(object? value, bool unixMilliseconds)
	{
		if (value is null) return null;

		DateTimeOffset dto;

		switch (value)
		{
			case DateTimeOffset d:
				dto = d;
				break;

			case DateTime dt:
				// treat unspecified as local, otherwise preserve kind
				dto = dt.Kind switch
				{
					DateTimeKind.Utc => new DateTimeOffset(dt, TimeSpan.Zero),
					DateTimeKind.Local => new DateTimeOffset(dt),
					_ => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local))
				};
				break;

			case string s when !string.IsNullOrWhiteSpace(s):
				// accepts ISO strings etc.
				if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dto) &&
					!DateTimeOffset.TryParse(s, out dto))
				{
					return null;
				}
				break;

			default:
				return null;
		}

		return unixMilliseconds
			? dto.ToUnixTimeMilliseconds()
			: dto.ToUnixTimeSeconds();
	}

}
