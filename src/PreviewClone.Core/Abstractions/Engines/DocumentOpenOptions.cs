using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>Options for <see cref="IDocumentEngine.OpenAsync"/>.</summary>
/// <param name="Password">The open password for encrypted documents.</param>
/// <param name="PersistenceOverride">Forces a persistence mode (e.g. read-only); the preference default when <see langword="null"/>.</param>
public sealed record DocumentOpenOptions(string? Password = null, PersistenceMode? PersistenceOverride = null)
{
    /// <summary>Gets the default options.</summary>
    public static DocumentOpenOptions Default { get; } = new();

    /// <summary>
    /// Gets the folder that relative references of the file are looked up in instead of the file's own folder, or
    /// <see langword="null"/>. It is meant for a temporary copy of a document (a Version History preview) whose textures and
    /// layers are still next to the original. Only valid together with a <see cref="PersistenceMode.ReadOnly"/> override: nothing is
    /// written into the folder, and references that are refused for the original stay refused. Engines without external
    /// references ignore it.
    /// </summary>
    public string? RelativeAssetFolder { get; init; }

    /// <inheritdoc />
    public override string ToString() => $"DocumentOpenOptions {{ Password = {(Password is null ? "null" : "***")}, PersistenceOverride = {PersistenceOverride?.ToString() ?? "null"} }}";
}
