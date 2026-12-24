namespace PreviewClone.Vault;

/// <summary>
/// Where the Vault layer keeps its files. The default root is <c>%AppData%\PreviewClone</c>: the Signature Vault lives in
/// <c>SignatureVault\</c> (<c>vault.bin</c>, <c>sync.bin</c>) and the personal-info profile in <c>PersonalInfo\profile.bin</c>.
/// Tests inject a temporary root.
/// </summary>
public sealed class VaultStorageOptions
{
    /// <summary>The default PBKDF2-SHA256 iteration count for the sync key (M3-DESIGN §7).</summary>
    public const int DefaultPbkdf2Iterations = 600_000;

    /// <summary>Initializes options rooted at <c>%AppData%\PreviewClone</c>.</summary>
    public VaultStorageOptions()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "PreviewClone"))
    {
    }

    /// <summary>Initializes options with an explicit root folder.</summary>
    /// <param name="rootFolder">The root folder (created on first write).</param>
    /// <exception cref="ArgumentException">The folder is blank.</exception>
    public VaultStorageOptions(string rootFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootFolder);
        RootFolder = Path.GetFullPath(rootFolder);
    }

    /// <summary>Gets the root folder.</summary>
    public string RootFolder { get; }

    /// <summary>Gets the Signature Vault folder.</summary>
    public string SignatureVaultFolder => Path.Combine(RootFolder, "SignatureVault");

    /// <summary>Gets the personal-info folder.</summary>
    public string PersonalInfoFolder => Path.Combine(RootFolder, "PersonalInfo");

    /// <summary>Gets how long sync tombstones are kept before they are pruned (default 400 days).</summary>
    public TimeSpan TombstoneRetention { get; init; } = TimeSpan.FromDays(400);

    /// <summary>
    /// Gets the PBKDF2 iteration count used when a new sync file is created (default 600 000; never less than
    /// <see cref="MinimumPbkdf2Iterations"/> in practice).
    /// </summary>
    public int Pbkdf2Iterations
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Pbkdf2Iterations), value, "The iteration count must be positive.");
    } = DefaultPbkdf2Iterations;

    /// <summary>Gets the minimum iteration count accepted in a sync file header (protects against downgraded files).</summary>
    public int MinimumPbkdf2Iterations
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MinimumPbkdf2Iterations), value, "The minimum must be positive.");
    } = DefaultPbkdf2Iterations;
}
