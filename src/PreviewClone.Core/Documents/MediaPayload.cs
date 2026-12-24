namespace PreviewClone.Core.Documents;

/// <summary>
/// The persistent content of a document (what Save writes). Ephemeral view state never lives here (SPEC §10); see
/// <see cref="DocumentViewState"/>.
/// </summary>
public abstract class MediaPayload : ObservableModel
{
    /// <summary>Gets the document kind this payload belongs to.</summary>
    public abstract DocumentKind Kind { get; }
}
