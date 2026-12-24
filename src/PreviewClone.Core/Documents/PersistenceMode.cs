namespace PreviewClone.Core.Documents;

/// <summary>How edits to a document reach its file (SPEC §1 direct-on-file workflow, §8 persistence).</summary>
public enum PersistenceMode
{
    /// <summary>Edits stay in memory until the user saves explicitly (Windows default).</summary>
    ExplicitSave,

    /// <summary>
    /// Edits are saved silently, protected by local snapshots in the Version Store (Milestone 3, M3-DESIGN §8): the document
    /// saves 5 s after the last edit, on window deactivation and on close (no "Save changes?" prompt); every flush is preceded
    /// by a pre-save snapshot; Ctrl+S stores a manual version; Undo still works within the session. Documents with staged
    /// redactions, read-only documents and documents without a file fall back to explicit save (see <c>AutoSaveEligibility</c>);
    /// encrypted PDFs keep their password.
    /// </summary>
    AutoSaveWithLocalSnapshots,

    /// <summary>The first edit forks the document into an unsaved copy (multi-layer USD, non-USD 3D imports).</summary>
    CopyOnEditForked,

    /// <summary>The document cannot be modified (locked file, encrypted PDF without edit permission, ...).</summary>
    ReadOnly,
}
