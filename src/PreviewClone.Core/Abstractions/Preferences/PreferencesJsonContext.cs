using System.Text.Json.Serialization;

namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>Source-generated (trimming/AOT-safe) JSON metadata for the preferences file.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(PreviewPreferences))]
internal sealed partial class PreferencesJsonContext : JsonSerializerContext
{
}
