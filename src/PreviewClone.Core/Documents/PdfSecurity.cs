namespace PreviewClone.Core.Documents;

/// <summary>PDF permissions granted to users without the owner password.</summary>
[Flags]
public enum PdfPermissions
{
    /// <summary>Nothing is permitted.</summary>
    None = 0,

    /// <summary>Printing (possibly degraded).</summary>
    Print = 1 << 0,

    /// <summary>High-quality (full resolution) printing.</summary>
    PrintHighQuality = 1 << 1,

    /// <summary>Copying text and graphics.</summary>
    Copy = 1 << 2,

    /// <summary>Adding or modifying annotations.</summary>
    Annotate = 1 << 3,

    /// <summary>Filling form fields.</summary>
    FillForms = 1 << 4,

    /// <summary>Assembling: inserting, deleting, rotating pages.</summary>
    Assemble = 1 << 5,

    /// <summary>Modifying contents.</summary>
    Modify = 1 << 6,

    /// <summary>Extracting text for accessibility.</summary>
    ExtractForAccessibility = 1 << 7,

    /// <summary>Everything is permitted.</summary>
    All = Print | PrintHighQuality | Copy | Annotate | FillForms | Assemble | Modify | ExtractForAccessibility,
}

/// <summary>The security state of an open PDF.</summary>
/// <param name="IsEncrypted">Whether the file is encrypted.</param>
/// <param name="HasOpenPassword">Whether a user (open) password is required.</param>
/// <param name="HasOwnerPassword">Whether an owner (permissions) password is set.</param>
/// <param name="Permissions">The effective permissions for the current user.</param>
/// <param name="EncryptionMethod">The encryption method (e.g. <c>AES-256</c>, <c>RC4-128</c>), if encrypted.</param>
public sealed record PdfSecurityInfo(bool IsEncrypted, bool HasOpenPassword, bool HasOwnerPassword, PdfPermissions Permissions, string? EncryptionMethod)
{
    /// <summary>Gets the state of an unencrypted document (everything permitted).</summary>
    public static PdfSecurityInfo Unencrypted { get; } = new(false, false, false, PdfPermissions.All, null);

    /// <summary>Returns <see langword="true"/> when every flag of <paramref name="permission"/> is granted.</summary>
    /// <param name="permission">The permission(s) to test.</param>
    /// <returns>Whether the permission is granted.</returns>
    public bool Allows(PdfPermissions permission) => (Permissions & permission) == permission;

    /// <summary>
    /// Gets a value indicating whether edits must be locked (SPEC §4: once encrypted with restrictions, further edits are
    /// locked until decrypted).
    /// </summary>
    public bool IsEditLocked => IsEncrypted && !Allows(PdfPermissions.Modify | PdfPermissions.Assemble);
}

/// <summary>Options for encrypting a PDF with AES-256.</summary>
/// <param name="OpenPassword">The user (open) password, or <see langword="null"/> for none.</param>
/// <param name="OwnerPassword">The owner (permissions) password, or <see langword="null"/> for none.</param>
/// <param name="Allowed">The permissions granted without the owner password.</param>
public sealed record PdfEncryptionOptions(string? OpenPassword, string? OwnerPassword, PdfPermissions Allowed)
{
    /// <summary>Gets the only supported encryption method.</summary>
    public const string Method = "AES-256";

    /// <summary>Gets a value indicating whether at least one password is set (otherwise encryption is meaningless).</summary>
    public bool HasAnyPassword => !string.IsNullOrEmpty(OpenPassword) || !string.IsNullOrEmpty(OwnerPassword);

    /// <inheritdoc />
    public override string ToString() => $"{Method} (open password: {(string.IsNullOrEmpty(OpenPassword) ? "no" : "yes")}, owner password: {(string.IsNullOrEmpty(OwnerPassword) ? "no" : "yes")}, allowed: {Allowed})";
}
