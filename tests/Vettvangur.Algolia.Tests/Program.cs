using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
#if NET11_0_OR_GREATER
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Web;
using Vettvangur.Algolia.Converters;
using Umbraco.Cms.Core.Search.Indexing;
using Umbraco.Cms.Core.Search.Indexing.Collection;
#endif
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Infrastructure.Serialization;
using Vettvangur.Algolia;

// Offline executable regression tests: no database, application startup, or Algolia calls.
var executorType = typeof(IAlgoliaIndexService).Assembly.GetType("Vettvangur.Algolia.AlgoliaIndexExecutor", true)!;
var executor = RuntimeHelpers.GetUninitializedObject(executorType);
var languages = new ILanguage[] { Mock.Of<ILanguage>(language => language.IsoCode == "is-IS"), Mock.Of<ILanguage>(language => language.IsoCode == "en-US") };
#if NET10_0_OR_GREATER
var languageService = new Mock<ILanguageService>();
languageService.Setup(service => service.GetAllAsync())
    .ReturnsAsync(languages);
#else
var languageService = new Mock<ILocalizationService>();
languageService.Setup(service => service.GetAllLanguages()).Returns(languages);
#endif
using var services = new ServiceCollection().AddSingleton(languageService.Object).BuildServiceProvider();
using var cache = new MemoryCache(new MemoryCacheOptions());
SetField("_serviceProvider", services);
SetField("_cache", cache);
var culturesMethod = executorType.GetMethod("GetAllCulturesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
var cultures = await (Task<string[]>)culturesMethod.Invoke(executor, null)!;
Assert(cultures.SequenceEqual(new[] { "is-IS", "en-US" }), "Typed language service returns configured cultures.");
await (Task<string[]>)culturesMethod.Invoke(executor, null)!;
#if NET10_0_OR_GREATER
languageService.Verify(service => service.GetAllAsync(), Times.Once);
#else
languageService.Verify(service => service.GetAllLanguages(), Times.Once);
#endif
Console.WriteLine("PASS: configured cultures are resolved asynchronously and cached.");

#if NET10_0_OR_GREATER
var helper = new DefaultShortStringHelper(new DefaultShortStringHelperConfig());
var nestedPropertyType = new PropertyType(helper, "Umbraco.TextBox", ValueStorageType.Nvarchar, "content") { SupportsPublishing = true };
var blockType = new ContentType(helper, -1) { Key = Guid.NewGuid(), Alias = "textBlock" };
blockType.AddPropertyType(nestedPropertyType);
var textEditor = new Mock<IDataEditor>();
textEditor.SetupGet(editor => editor.Alias).Returns("Umbraco.TextBox");
var editors = new List<IDataEditor> { textEditor.Object };
var collection = new PropertyEditorCollection(new DataEditorCollection(() => editors));
var serializer = new SystemTextJsonSerializer(new DefaultJsonSerializerEncoderFactory());
var readMethod = executorType.GetMethod("ReadPropertyValue", BindingFlags.NonPublic | BindingFlags.Instance)!;
var variant = MakeProperty("is-IS", "Variant text");
var invariant = MakeProperty(null, "Invariant text");

#if NET11_0_OR_GREATER
var contentTypeService = new Mock<IContentTypeService>();
contentTypeService.Setup(service => service.GetMany(It.IsAny<IEnumerable<Guid>>())).Returns([blockType]);
var content = Mock.Of<IContent>(c => c.ContentType.Variations == ContentVariation.Culture);
var handlers = new List<IPropertyValueHandler>();
var handlerCollection = new PropertyValueHandlerCollection(() => handlers);
using var handlerServices = new ServiceCollection()
    .AddLogging()
    .AddSingleton<Umbraco.Cms.Core.Serialization.IJsonSerializer>(serializer)
    .AddSingleton(contentTypeService.Object)
    .AddSingleton(Mock.Of<IElementService>())
    .AddSingleton(collection)
    .AddSingleton(handlerCollection)
    .AddSingleton(Options.Create(new IndexingSettings()))
    .BuildServiceProvider();
foreach (var name in new[] { "PlainStringPropertyValueHandler", "BlockListPropertyValueHandler", "MultipleDocumentPickerPropertyValueHandler" })
{
    var type = typeof(SystemTextJsonSerializer).Assembly.GetType($"Umbraco.Cms.Infrastructure.Search.PropertyValueHandlers.{name}", true)!;
    handlers.Add((IPropertyValueHandler)ActivatorUtilities.CreateInstance(handlerServices, type));
}
var custom = new Mock<IPropertyValueHandler>();
custom.Setup(h => h.CanHandle(It.Is<IPropertyType>(p => p.PropertyEditorAlias == "Test.Custom"))).Returns(true);
handlers.Add(custom.Object);
SetField("_propertyIndexing", handlerCollection);

object? Read(IProperty property, string? culture) =>
    readMethod.Invoke(executor, [new AlgoliaPropertyContext(content, property, culture, "is-IS", "SearchIndex")]);

Assert(Read(variant, "is-IS") as string == "Variant text", "Variant block text.");
Assert(Read(invariant, null) as string == "Invariant text", "Invariant block text.");
Console.WriteLine("PASS: Umbraco 19 handlers extract published variant and invariant block text.");

var keys = new[] { Guid.NewGuid(), Guid.NewGuid() };
var picker = new Property(new PropertyType(helper, Constants.PropertyEditors.Aliases.MultipleDocumentPicker, ValueStorageType.Ntext, "pages") { SupportsPublishing = true });
picker.SetValue(System.Text.Json.JsonSerializer.Serialize(keys));
picker.PublishValues();
var pickerContext = new AlgoliaPropertyContext(content, picker, null, "is-IS", "SearchIndex");
var contextFactory = new Mock<IUmbracoContextFactory>();
var contentCache = new Mock<IPublishedContentCache>();
var mediaCache = new Mock<IPublishedMediaCache>();
var context = Mock.Of<IUmbracoContext>(c => c.Content == contentCache.Object && c.Media == mediaCache.Object);
contextFactory.Setup(f => f.EnsureUmbracoContext()).Returns(() => new UmbracoContextReference(context, false, Mock.Of<IUmbracoContextAccessor>()));
var pickerConverter = new ContentPickerConverter(contextFactory.Object, NullLogger<ContentPickerConverter>.Instance);
Assert(pickerConverter.CanHandle(pickerContext), "Multiple document picker is recognized.");
pickerConverter.Convert(pickerContext, Read(picker, null));
foreach (var key in keys) contentCache.Verify(c => c.GetById(key), Times.Once);

var media = new Property(new PropertyType(helper, Constants.PropertyEditors.Aliases.SingleMediaPicker, ValueStorageType.Ntext, "image") { SupportsPublishing = true });
media.SetValue(System.Text.Json.JsonSerializer.Serialize(new[] { new { mediaKey = keys[0] } }));
media.PublishValues();
media.SetValue(System.Text.Json.JsonSerializer.Serialize(new[] { new { mediaKey = keys[1] } }));
var mediaContext = pickerContext with { Property = media };
var mediaConverter = new MediaPickerConverter(contextFactory.Object, NullLogger<MediaPickerConverter>.Instance);
Assert(mediaConverter.CanHandle(mediaContext), "Single media picker is recognized.");
mediaConverter.Convert(mediaContext, null);
mediaCache.Verify(c => c.GetById(keys[0]), Times.Once);
mediaCache.Verify(c => c.GetById(keys[1]), Times.Never);
Console.WriteLine("PASS: document and media pickers resolve published selections.");

var customProperty = new Property(new PropertyType(helper, "Test.Custom", ValueStorageType.Ntext, "custom"));
custom.Setup(h => h.GetIndexFields(customProperty, null, null, true, content)).Returns([
    new IndexField("custom", new IndexValue { Texts = ["Shared"] }, null, null),
    new IndexField("custom", new IndexValue { Texts = ["English"] }, "en-US", null),
    new IndexField("custom", new IndexValue { TextsR1 = ["Title"], Texts = ["Body"], Keywords = ["Tag"],
        Integers = [42], Decimals = [1.25m] }, "is-is", null)
]);
Assert(Read(customProperty, null) as string == "Shared Title Body Tag 42 1.25", "Only shared and matching fields are indexed.");
var date = DateTimeOffset.FromUnixTimeSeconds(1700000000);
custom.Setup(h => h.GetIndexFields(customProperty, null, null, true, content)).Returns([
    new IndexField("custom", new IndexValue { DateTimeOffsets = [date] }, null, null)
]);
var toUnix = executorType.GetMethod("TryToUnix", BindingFlags.NonPublic | BindingFlags.Static)!;
Assert((long?)toUnix.Invoke(null, [Read(customProperty, null), false]) == date.ToUnixTimeSeconds(), "Date transform.");
var unhandled = new Property(new PropertyType(helper, "Test.Unhandled", ValueStorageType.Ntext, "unhandled") { SupportsPublishing = true });
unhandled.SetValue("Published");
unhandled.PublishValues();
unhandled.SetValue("Draft");
Assert(Read(unhandled, null) as string == "Published", "Fallback only reads the published value.");
Console.WriteLine("PASS: custom fields retain shared and matching language values and support Unix dates.");
#else
var contentTypes = new Dictionary<Guid, IContentType> { [blockType.Key] = blockType };
var textFactory = new Mock<IPropertyIndexValueFactory>();
textFactory.Setup(factory => factory.GetIndexValues(
        It.IsAny<IProperty>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
        It.IsAny<IEnumerable<string>>(), It.IsAny<IDictionary<Guid, IContentType>>()))
    .Returns((IProperty property, string? culture, string? segment, bool published,
        IEnumerable<string> availableCultures, IDictionary<Guid, IContentType> dictionary) =>
        new[] { new IndexValue { FieldName = property.Alias, Culture = culture, Values = new[] { property.GetValue(culture, segment, published) } } });
textEditor.SetupGet(editor => editor.PropertyIndexValueFactory).Returns(textFactory.Object);
var indexingOptions = new Mock<IOptionsMonitor<IndexingSettings>>();
indexingOptions.SetupGet(options => options.CurrentValue).Returns(new IndexingSettings());
var blockFactoryType = typeof(BlockListPropertyEditor).Assembly.GetType("Umbraco.Cms.Core.PropertyEditors.BlockValuePropertyIndexValueFactory", true)!;
var blockFactory = (IPropertyIndexValueFactory)Activator.CreateInstance(blockFactoryType, collection, serializer, indexingOptions.Object)!;
var blockEditor = new Mock<IDataEditor>();
blockEditor.SetupGet(editor => editor.Alias).Returns("Umbraco.BlockList");
blockEditor.SetupGet(editor => editor.PropertyIndexValueFactory).Returns(blockFactory);
editors.Add(blockEditor.Object);
SetField("_propertyIndexing", collection);

// The actual Umbraco factory mutates shared block metadata when indexing a variant parent.
blockFactory.GetIndexValues(variant, "is-IS", null, true, cultures, contentTypes).ToList();
Assert(nestedPropertyType.Variations == ContentVariation.Culture, "Fixture reproduces metadata promotion.");
try
{
    blockFactory.GetIndexValues(invariant, null, null, true, Array.Empty<string>(), contentTypes).ToList();
    throw new InvalidOperationException("Legacy empty-culture case should reproduce the crash.");
}
catch (NullReferenceException)
{
    Console.WriteLine("PASS: legacy empty-culture case reproduces the real Umbraco block extraction crash.");
}

var value = readMethod.Invoke(executor, new object?[] { invariant, null, cultures, contentTypes });
Assert(value?.ToString()?.Contains("Invariant text", StringComparison.Ordinal) == true, "Invariant text survives variant-first indexing.");
Console.WriteLine("PASS: corrected cultures preserve invariant block text after variant indexing.");

// Verify reverse processing order as well.
nestedPropertyType.Variations = ContentVariation.Nothing;
value = readMethod.Invoke(executor, new object?[] { invariant, null, cultures, contentTypes });
Assert(value?.ToString()?.Contains("Invariant text", StringComparison.Ordinal) == true, "Invariant-first text.");
value = readMethod.Invoke(executor, new object?[] { variant, "is-IS", cultures, contentTypes });
Assert(value?.ToString()?.Contains("Variant text", StringComparison.Ordinal) == true, "Variant text after invariant indexing.");
Console.WriteLine("PASS: invariant-first and variant-second block extraction retain their text.");

#endif

Property MakeProperty(string? culture, string text)
{
    var key = Guid.NewGuid();
    var json = System.Text.Json.JsonSerializer.Serialize(new
    {
        layout = new Dictionary<string, object>(),
        contentData = new[] { new { contentTypeKey = blockType.Key, key, values = new[] { new { editorAlias = "Umbraco.TextBox", alias = "content", culture = (string?)null, segment = (string?)null, value = text } } } },
        settingsData = Array.Empty<object>(),
        expose = new[] { new { contentKey = key, culture, segment = (string?)null } }
    });
    var propertyType = new PropertyType(helper, "Umbraco.BlockList", ValueStorageType.Ntext, "content2")
    {
        SupportsPublishing = true,
        Variations = culture is null ? ContentVariation.Nothing : ContentVariation.Culture
    };
    var property = new Property(propertyType);
    property.SetValue(json, culture);
    property.PublishValues(culture ?? "*");
    return property;
}
#endif

void SetField(string name, object value)
{
    executorType.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(executor, value);
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
