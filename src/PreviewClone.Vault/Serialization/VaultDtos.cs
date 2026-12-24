using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;

namespace PreviewClone.Vault.Serialization;

/// <summary>The decrypted content of <c>vault.bin</c>.</summary>
internal sealed class VaultFileDto
{
    /// <summary>The current format number.</summary>
    public const int CurrentFormat = 1;

    /// <summary>Gets or sets the format number.</summary>
    public int Format { get; set; } = CurrentFormat;

    /// <summary>Gets or sets the live signatures.</summary>
    public List<SignatureDto> Signatures { get; set; } = [];

    /// <summary>Gets or sets the deletion tombstones.</summary>
    public List<TombstoneDto> Tombstones { get; set; } = [];

    /// <summary>Gets or sets the entry hashes at the last successful sync (three-way merge base).</summary>
    public Dictionary<Guid, string> SyncBase { get; set; } = [];
}

/// <summary>The decrypted payload of the sync file (no merge base: that is per machine).</summary>
internal sealed class SyncPayloadDto
{
    /// <summary>Gets or sets the format number.</summary>
    public int Format { get; set; } = VaultFileDto.CurrentFormat;

    /// <summary>Gets or sets the live signatures.</summary>
    public List<SignatureDto> Signatures { get; set; } = [];

    /// <summary>Gets or sets the deletion tombstones.</summary>
    public List<TombstoneDto> Tombstones { get; set; } = [];
}

/// <summary>A deleted signature (kept so the deletion syncs).</summary>
internal sealed record TombstoneDto
{
    /// <summary>Gets the signature id.</summary>
    public Guid Id { get; init; }

    /// <summary>Gets when it was deleted.</summary>
    public DateTimeOffset DeletedAt { get; init; }
}

/// <summary>
/// A stored <see cref="VectorSignature"/>. Strokes are flat <c>x, y, pressure</c> triplets; outlines are the start point
/// followed by <c>c1x, c1y, c2x, c2y, x, y</c> per cubic segment (contiguous, closed).
/// </summary>
internal sealed record SignatureDto
{
    /// <summary>Gets the id.</summary>
    public Guid Id { get; init; }

    /// <summary>Gets the name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Gets the capture time.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the last modification time.</summary>
    public DateTimeOffset ModifiedAt { get; init; }

    /// <summary>Gets the source.</summary>
    public SignatureSource Source { get; init; }

    /// <summary>Gets the stroke width at pressure 1.</summary>
    public double StrokeWidth { get; init; }

    /// <summary>Gets the baseline.</summary>
    public double Baseline { get; init; }

    /// <summary>Gets the bounds as <c>x, y, width, height</c>.</summary>
    public double[] Bounds { get; init; } = [];

    /// <summary>Gets the strokes.</summary>
    public List<double[]> Strokes { get; init; } = [];

    /// <summary>Gets the outlines.</summary>
    public List<double[]> Outlines { get; init; } = [];
}

/// <summary>The cached sync configuration (<c>sync.bin</c>, DPAPI-protected): never the passphrase, only the derived key.</summary>
internal sealed class SyncConfigDto
{
    /// <summary>Gets or sets the format number.</summary>
    public int Format { get; set; } = 1;

    /// <summary>Gets or sets the sync folder.</summary>
    public string Folder { get; set; } = "";

    /// <summary>Gets or sets the PBKDF2 salt of the sync file.</summary>
    public byte[] Salt { get; set; } = [];

    /// <summary>Gets or sets the PBKDF2 iteration count of the sync file.</summary>
    public int Iterations { get; set; }

    /// <summary>Gets or sets the PBKDF2-derived master key.</summary>
    public byte[] MasterKey { get; set; } = [];
}

/// <summary>The decrypted content of <c>profile.bin</c>.</summary>
internal sealed class PersonalInfoFileDto
{
    /// <summary>Gets or sets the format number.</summary>
    public int Format { get; set; } = 1;

    /// <summary>Gets or sets the profile.</summary>
    public PersonalInfoProfile Profile { get; set; } = PersonalInfoProfile.Empty;
}

/// <summary>Source-generated JSON metadata for the Vault files (trimming-safe, camelCase, enums as strings).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    WriteIndented = false)]
[JsonSerializable(typeof(VaultFileDto))]
[JsonSerializable(typeof(SyncPayloadDto))]
[JsonSerializable(typeof(SyncConfigDto))]
[JsonSerializable(typeof(PersonalInfoFileDto))]
[JsonSerializable(typeof(SignatureDto))]
internal sealed partial class VaultJsonContext : JsonSerializerContext;
