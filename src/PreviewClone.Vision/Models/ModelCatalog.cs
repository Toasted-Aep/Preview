using System.Globalization;
using System.Text.Json;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.Vision.Models;

/// <summary>What a catalog model is used for by the ONNX tier.</summary>
public enum ModelRole
{
    /// <summary>Salient-object / matting model: image in, one-channel subject mask out.</summary>
    Cutout,

    /// <summary>SAM-class image encoder (image in, image embeddings out).</summary>
    SamEncoder,

    /// <summary>SAM-class prompt decoder (standard SAM ONNX decoder inputs, <c>masks</c> logits out).</summary>
    SamDecoder,
}

/// <summary>One catalog model.</summary>
/// <param name="Descriptor">The validated descriptor (permissive licence, HTTPS, SHA-256).</param>
/// <param name="Role">How the ONNX tier uses it.</param>
/// <param name="Homepage">The project page shown in the consent sheet, if any.</param>
public sealed record ModelCatalogEntry(ModelDescriptor Descriptor, ModelRole Role, Uri? Homepage);

/// <summary>
/// The model catalog shipped with the app (M3-DESIGN §2 <c>models.catalog.json</c>): name, licence, URL, size and SHA-256 per
/// model. Entries that fail validation (e.g. a non-permissive licence such as RMBG's non-commercial terms, a non-HTTPS URL or a
/// malformed hash) are rejected and listed in <see cref="Rejected"/> instead of being offered.
/// </summary>
public sealed class ModelCatalog
{
    /// <summary>The manifest name of the embedded default catalog.</summary>
    public const string EmbeddedResourceName = "PreviewClone.Vision.models.catalog.json";

    private ModelCatalog(IReadOnlyList<ModelCatalogEntry> entries, IReadOnlyList<string> rejected)
    {
        Entries = entries;
        Rejected = rejected;
    }

    /// <summary>Gets the valid entries.</summary>
    public IReadOnlyList<ModelCatalogEntry> Entries { get; }

    /// <summary>Gets one message per rejected entry.</summary>
    public IReadOnlyList<string> Rejected { get; }

    /// <summary>Gets an empty catalog.</summary>
    public static ModelCatalog Empty { get; } = new([], []);

    /// <summary>Loads the catalog embedded in this library.</summary>
    /// <returns>The catalog.</returns>
    public static ModelCatalog LoadEmbedded()
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException("The embedded model catalog is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Loads the catalog for <paramref name="options"/>: the explicit file, else <c>Assets\models.catalog.json</c>
    /// next to the executable, else the embedded catalog. An unreadable file falls back to the embedded catalog.</summary>
    /// <param name="options">The options.</param>
    /// <returns>The catalog.</returns>
    public static ModelCatalog Load(VisionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var path = options.CatalogPath ?? Path.Combine(AppContext.BaseDirectory, "Assets", "models.catalog.json");
        if (File.Exists(path))
        {
            try
            {
                return Parse(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return LoadEmbedded();
            }
        }

        return LoadEmbedded();
    }

    /// <summary>Parses catalog JSON.</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The catalog.</returns>
    /// <exception cref="InvalidDataException">The document is not a catalog.</exception>
    public static ModelCatalog Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The model catalog is not valid JSON.", ex);
        }

        using (document)
        {
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The model catalog has no 'models' array.");
            }

            var entries = new List<ModelCatalogEntry>();
            var rejected = new List<string>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var element in models.EnumerateArray())
            {
                var label = element.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : $"#{index.ToString(CultureInfo.InvariantCulture)}";
                index++;
                try
                {
                    var entry = ParseEntry(element);
                    if (!ids.Add(entry.Descriptor.Id))
                    {
                        rejected.Add($"{label}: duplicate id.");
                        continue;
                    }

                    entries.Add(entry);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException or InvalidDataException)
                {
                    rejected.Add($"{label}: {ex.Message}");
                }
            }

            return new ModelCatalog(entries, rejected);
        }
    }

    /// <summary>Finds an entry by id (case-insensitive).</summary>
    /// <param name="modelId">The id.</param>
    /// <returns>The entry, or <see langword="null"/>.</returns>
    public ModelCatalogEntry? Find(string modelId)
        => Entries.FirstOrDefault(e => string.Equals(e.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns the first entry with a role.</summary>
    /// <param name="role">The role.</param>
    /// <returns>The entry, or <see langword="null"/>.</returns>
    public ModelCatalogEntry? FirstWithRole(ModelRole role) => Entries.FirstOrDefault(e => e.Role == role);

    private static ModelCatalogEntry ParseEntry(JsonElement e)
    {
        var input = e.GetProperty("input");
        var spec = new ModelInputSpec(
            input.GetProperty("width").GetInt32(),
            input.GetProperty("height").GetInt32(),
            ReadFloats(input.GetProperty("mean")),
            ReadFloats(input.GetProperty("std")),
            input.TryGetProperty("layout", out var layout) ? Enum.Parse<TensorLayout>(layout.GetString() ?? "Nchw", ignoreCase: true) : TensorLayout.Nchw,
            input.TryGetProperty("order", out var order) ? Enum.Parse<ChannelOrder>(order.GetString() ?? "Rgb", ignoreCase: true) : ChannelOrder.Rgb,
            input.TryGetProperty("letterbox", out var letterbox) && letterbox.GetBoolean());
        var descriptor = new ModelDescriptor(
            e.GetProperty("id").GetString()!,
            e.GetProperty("name").GetString()!,
            Enum.Parse<VisionCapability>(e.GetProperty("capability").GetString()!, ignoreCase: true),
            e.GetProperty("licence").GetString()!,
            new Uri(e.GetProperty("uri").GetString()!, UriKind.Absolute),
            e.GetProperty("sizeBytes").GetInt64(),
            e.GetProperty("sha256").GetString()!,
            spec);
        var role = e.TryGetProperty("role", out var roleElement)
            ? Enum.Parse<ModelRole>(roleElement.GetString()!, ignoreCase: true)
            : ModelRole.Cutout;
        if (role == ModelRole.Cutout && descriptor.Capability != VisionCapability.ForegroundExtraction
            || role is ModelRole.SamEncoder or ModelRole.SamDecoder && descriptor.Capability != VisionCapability.ObjectExtraction)
        {
            throw new InvalidDataException($"Role {role} does not match capability {descriptor.Capability}.");
        }

        Uri? homepage = e.TryGetProperty("homepage", out var home) && Uri.TryCreate(home.GetString(), UriKind.Absolute, out var h) ? h : null;
        return new ModelCatalogEntry(descriptor, role, homepage);
    }

    private static float[] ReadFloats(JsonElement array)
        => array.EnumerateArray().Select(v => v.GetSingle()).ToArray();
}
