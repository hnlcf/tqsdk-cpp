using System.Text.Json.Serialization;

namespace TqSdk.Layout;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PageLayout))]
internal partial class LayoutJsonContext : JsonSerializerContext;
