using System.Text.Json.Serialization;
using LANCommander.Plugins.Epic.Jobs;
using LANCommander.Plugins.Epic.Storage;

namespace LANCommander.Plugins.Epic;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EpicPluginSettings))]
[JsonSerializable(typeof(List<StoredEpicAccount>))]
[JsonSerializable(typeof(Dictionary<string, EpicImportRecord>))]
[JsonSerializable(typeof(Dictionary<string, EpicTestMark>))]
[JsonSerializable(typeof(List<EpicImportJobSnapshot>))]
internal sealed partial class EpicJsonContext : JsonSerializerContext;
