using System.Collections.ObjectModel;
using PreviewClone.App.Scene3D;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Core.Session;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// Milestone 4 shell state for 3D documents (M4-DESIGN §6/§8): the 3D sidebar modes (Object Hierarchy, Cameras) replace the
/// 2D ones while a 3D document is active, the subtitle reports the format and edit state, Import 3D Scene and the 3D Save /
/// Save As routing through the document's <see cref="IScene3DSession"/>.
/// </summary>
internal sealed partial class ShellViewModel
{
    private SidebarMode _last2DSidebarMode = SidebarMode.Thumbnails;
    private SidebarMode _last3DSidebarMode = SidebarMode.ObjectHierarchy;

    /// <summary>Gets the visible rows of the Object Hierarchy sidebar.</summary>
    public ObservableCollection<PrimRow> HierarchyRows { get; } = [];

    /// <summary>Gets the cards of the Cameras sidebar.</summary>
    public ObservableCollection<CameraCard> CameraCards { get; } = [];

    /// <summary>Gets a value indicating whether the active document is a 3D scene.</summary>
    public bool Is3D => _document?.Kind == DocumentKind.Scene3D;

    /// <summary>Gets the 3D view of the active document, or <see langword="null"/>.</summary>
    public Scene3DDocumentView? Scene3DView => Scene3DDocumentView.Get(_document, _engines, _preferences, _logger);

    /// <summary>Gets the extensions the 3D engine opens (Import 3D Scene).</summary>
    public IReadOnlyList<string> Scene3DExtensions => _engines.Scene3DEngine?.SupportedExtensions.ToArray() ?? [];

    /// <summary>Returns whether a sidebar mode belongs to 3D documents.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>Whether it is a 3D mode.</returns>
    public static bool Is3DSidebarMode(SidebarMode mode) => mode is SidebarMode.ObjectHierarchy or SidebarMode.Cameras;

    /// <summary>File › Import 3D Scene…: opens USD/USDZ/PLY/STL/glTF/VDB files.</summary>
    /// <returns>A task.</returns>
    public async Task Import3DAsync()
    {
        if (Host is null || Scene3DExtensions.Count == 0)
        {
            return;
        }

        var files = await Host.PickFilesToOpenAsync(Scene3DExtensions).ConfigureAwait(true);
        if (files.Count > 0)
        {
            await OpenFilesAsync(files, groupImages: false).ConfigureAwait(true);
        }
    }

    /// <summary>Re-reads the 3D status (subtitle, command availability) after the scene or its edit state changed.</summary>
    public void Refresh3DState()
    {
        OnPropertyChanged(nameof(Subtitle));
        NotifyCommands();
    }

    /// <summary>Maps a requested sidebar mode to one that applies to the active document kind.</summary>
    private SidebarMode CoerceSidebarMode(SidebarMode mode)
    {
        if (mode == SidebarMode.Hidden)
        {
            return mode;
        }

        if (Is3D)
        {
            return Is3DSidebarMode(mode) ? mode : _last3DSidebarMode;
        }

        return Is3DSidebarMode(mode) ? _last2DSidebarMode : mode;
    }

    /// <summary>Remembers the mode chosen for the current document kind.</summary>
    private void RememberSidebarMode(SidebarMode mode)
    {
        if (mode == SidebarMode.Hidden)
        {
            return;
        }

        if (Is3DSidebarMode(mode))
        {
            _last3DSidebarMode = mode;
        }
        else
        {
            _last2DSidebarMode = mode;
        }
    }

    /// <summary>Switches the sidebar between its 2D and 3D modes when the active document kind changes.</summary>
    private void SyncSidebarModeToDocumentKind()
    {
        var current = Session.SidebarMode;
        if (current == SidebarMode.Hidden || _document is null)
        {
            return;
        }

        var coerced = CoerceSidebarMode(current);
        if (coerced != current)
        {
            Session.SidebarMode = coerced;
        }
    }

    /// <summary>The title-block subtitle of a 3D document.</summary>
    private string Subtitle3D(string edited)
        => (Scene3DView?.StatusText ?? Scene3DDocumentView.FormatLabel((_document?.Payload as Scene3DState)?.SourceFormat ?? Format3D.Usd, false))
           + (Scene3DView?.Session.IsForked == true ? string.Empty : edited); // "Edited copy" already says it is edited

    /// <summary>Edit › Select All for a 3D document: the top-level objects.</summary>
    private void SelectAll3D()
    {
        if (Scene3DView is not { } view)
        {
            return;
        }

        var snapshot = view.Snapshot;
        var roots = snapshot.Prims.Where(p => p.ParentPath == ScenePath.Root).ToArray();
        var top = roots.Length == 1 ? snapshot.Prims.Where(p => p.ParentPath == roots[0].Path).ToArray() : roots;
        view.Select((top.Length > 0 ? top : roots).Where(p => p.TypeName is not ("Material" or "Shader" or "Scope" or "GeomSubset")).Select(p => p.Path));
    }

    /// <summary>Shows the Export sheet's 3D page (M4-DESIGN §9) for the active 3D document.</summary>
    /// <param name="initialTarget">The target to preselect (usd, image, sequence, movie, pdf, spatial), or <see langword="null"/>.</param>
    /// <returns>A task completing when the sheet and any export it started have finished.</returns>
    public async Task Export3DAsync(string? initialTarget)
    {
        if (_document is not { Kind: DocumentKind.Scene3D } doc || Host?.XamlRoot is not { } root)
        {
            return;
        }

        if (Scene3DView is not { } view || _engines.Scene3DExportService is not { } export)
        {
            await ShowMessageAsync("Export isn’t available.", "The 3D engine or its export service is not installed in this build.").ConfigureAwait(true);
            return;
        }

        using var inUse = _work.BeginWork(doc); // closing waits for the export
        if (await Views.Export3DSheet.ShowAsync(root, Host, export, view, _engines.Scene3DRendererFactory, _logger, initialTarget).ConfigureAwait(true) is { } result)
        {
            Host.ShowExported(Path.GetFileName(result.OutputPath), result.Files);
        }
    }

    /// <summary>
    /// Saves a 3D document through its session (M4-DESIGN §1 edit policy): single-file USD in place; imports, forked copies
    /// and Save As ask for a USD/USDA/USDC/USDZ path (".usdz" by default for imports, the original extension otherwise).
    /// When another program changed the file, the user chooses Save As, Overwrite or Cancel.
    /// </summary>
    /// <param name="doc">The document.</param>
    /// <param name="saveAs">Whether to ask for a new path.</param>
    /// <returns>The outcome; failures are reported here.</returns>
    private async Task<DocumentSaveOutcome> Save3DAsync(PreviewDocument doc, bool saveAs)
    {
        if (Host is null)
        {
            return DocumentSaveOutcome.Cancelled;
        }

        if (Scene3DDocumentView.Get(doc, _engines, _preferences, _logger) is not { } view)
        {
            await ShowMessageAsync($"“{doc.DisplayName}” couldn’t be saved.", "The 3D engine is not available.").ConfigureAwait(true);
            return DocumentSaveOutcome.Failed;
        }

        var outcome = DocumentSaveOutcome.Failed;
        try
        {
            outcome = await Write3DAsync(doc, view, saveAs, overwrite: false).ConfigureAwait(true);
        }
        catch (Scene3DSaveConflictException ex)
        {
            _logger.LogWarning(ex, "{Document} was changed by another program; asking how to save.", doc.DisplayName);
            outcome = DocumentSaveOutcome.Cancelled;
            if (Host?.XamlRoot is { } root && await Views.Sheets.ResolveSaveConflictAsync(root, doc.DisplayName).ConfigureAwait(true) is { } overwrite)
            {
                outcome = DocumentSaveOutcome.Failed;
                try
                {
                    outcome = await Write3DAsync(doc, view, saveAs: !overwrite, overwrite).ConfigureAwait(true);
                }
                catch (Exception retry) when (retry is not OutOfMemoryException)
                {
                    await ReportFailureAsync($"“{doc.DisplayName}” couldn’t be saved.", retry).ConfigureAwait(true);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync($"“{doc.DisplayName}” couldn’t be saved.", ex).ConfigureAwait(true);
        }

        RefreshState();
        return outcome;
    }

    /// <summary>Writes a 3D document in place, or to a path the user picks.</summary>
    /// <returns>Saved, cancelled in the picker, or closed while a question was open.</returns>
    private async Task<DocumentSaveOutcome> Write3DAsync(PreviewDocument doc, Scene3DDocumentView view, bool saveAs, bool overwrite)
    {
        if (!Session.IsOpen(doc))
        {
            return DocumentSaveOutcome.DocumentClosed;
        }

        var session = view.Session;
        var format = view.Snapshot.StageInfo.SourceFormat;
        var savePoint = doc.UndoStack.GetCurrentSavePoint(); // an edit made while the file is being written keeps the document edited
        if (!saveAs && doc.FilePath is not null && Scene3DEditPolicy.IsUsd(format) && !Scene3DEditPolicy.SaveRequiresSaveAs(session.EditPolicy, session.IsForked))
        {
            await session.SaveAsync(overwrite).ConfigureAwait(true);
        }
        else
        {
            var extension = Scene3DEditPolicy.IsUsd(format) && !session.IsForked && doc.FilePath is { } current
                ? Path.GetExtension(current)
                : Scene3DEditPolicy.DefaultSaveAsExtension(format);
            var path = Host is { } host
                ? await host.PickSavePathAsync(Path.GetFileNameWithoutExtension(doc.DisplayName), extension, $"{extension.TrimStart('.').ToUpperInvariant()} scene").ConfigureAwait(true)
                : null;
            if (path is null)
            {
                return DocumentSaveOutcome.Cancelled;
            }

            if (!Session.IsOpen(doc))
            {
                return DocumentSaveOutcome.DocumentClosed;
            }

            var target = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".usda" => UsdFileFormat.Usda,
                ".usdc" => UsdFileFormat.Usdc,
                ".usdz" => UsdFileFormat.Usdz,
                _ => UsdFileFormat.Usd,
            };
            savePoint = doc.UndoStack.GetCurrentSavePoint();
            await session.SaveAsAsync(path, new UsdSaveOptions(target)).ConfigureAwait(true);
        }

        doc.UndoStack.MarkSaved(savePoint);
        _reportedConflicts.Remove(doc);
        return DocumentSaveOutcome.Saved;
    }

    /// <summary>Tells the user, once per conflict, that Auto-Save left a file alone because another program changed it.</summary>
    private void OnAutoSaveFailed(object? sender, AutoSaveEventArgs e)
    {
        if (e.Result.Error is Scene3DSaveConflictException)
        {
            if (_reportedConflicts.TryGetValue(e.Document, out _))
            {
                return;
            }

            _reportedConflicts.Add(e.Document, new object());
            AutoSaveConflict?.Invoke(this, $"Auto-Save left “{e.Document.DisplayName}” alone because another program changed the file. Choose Save to keep your version.");
        }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<PreviewDocument, object> _reportedConflicts = new();

    /// <summary>Raised when Auto-Save stopped because another program changed a file, with the notice to show.</summary>
    public event EventHandler<string>? AutoSaveConflict;

    // -----------------------------------------------------------------------------------------------------------------
    // Opening
    // -----------------------------------------------------------------------------------------------------------------
    private Opening? _opening;

    /// <summary>Gets the name of the file that is being opened, or <see langword="null"/> (the window shows progress with Cancel).</summary>
    public string? OpeningFileName => _opening?.FileName;

    /// <summary>Stops opening the current file (large 3D files are checked in a separate process first, which can take a while).</summary>
    public void CancelOpening() => _opening?.Cancel();

    private Opening BeginOpening(string path)
    {
        var opening = new Opening(this, Path.GetFileName(path));
        _opening = opening;
        OnPropertyChanged(nameof(OpeningFileName));
        return opening;
    }

    /// <summary>One file being opened; disposing it takes the progress away.</summary>
    private sealed class Opening(ShellViewModel owner, string fileName) : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();

        public string FileName { get; } = fileName;

        public CancellationToken Token => _cancel.Token;

        public void Cancel() => _cancel.Cancel();

        public void Dispose()
        {
            if (ReferenceEquals(owner._opening, this))
            {
                owner._opening = null;
                owner.OnPropertyChanged(nameof(OpeningFileName));
            }
        }
    }
}
