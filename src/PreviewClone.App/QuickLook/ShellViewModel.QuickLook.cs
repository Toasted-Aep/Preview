using PreviewClone.App.Services;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.App.ViewModels;

/// <summary>What Quick Look needs of a window's documents: showing one at a time, and handing it to a full window.</summary>
internal sealed partial class ShellViewModel
{
    /// <summary>Shows a document that was just opened, instead of the one before. A look at a file is no reason to keep a version of it.</summary>
    /// <param name="document">The document, or <see langword="null"/> to show none.</param>
    /// <returns>A task for the release of the document before.</returns>
    internal async Task ShowOnlyAsync(PreviewDocument? document)
    {
        var before = Session.Tabs.ToArray();
        if (document is not null)
        {
            var group = new DocumentGroup();
            group.Add(document);
            Session.AddGroup(group);
        }

        foreach (var group in before)
        {
            Session.RemoveGroup(group.GroupId);
        }

        foreach (var old in before.SelectMany(g => g.Items).ToArray())
        {
            await DisposeDocumentAsync(old).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Writes the changes to the file; the file as it was stays in the Version Store. Versions are kept only for this moment: with
    /// Auto-Save a file would otherwise be written while the user can still press Cancel.
    /// </summary>
    /// <returns>Whether everything is written. The user can refuse, for example when the file has to become a PNG.</returns>
    /// <param name="document">The document. It must be the one that is shown.</param>
    /// <param name="asCopy">Whether the user chooses a new file.</param>
    internal async Task<bool> SaveInPlaceAsync(PreviewDocument document, bool asCopy = false)
    {
        if (!ReferenceEquals(document, _document))
        {
            return false; // never write another file than the one the user means
        }

        RegisterVersioning(document);
        try
        {
            await SaveActiveDocumentAsync(asCopy).ConfigureAwait(true);
            return !document.IsDirty;
        }
        finally
        {
            UnregisterVersioning(document);
        }
    }

    /// <summary>Turns the picture and saves it at once. The file as it was stays in the Version Store.</summary>
    /// <param name="right">Whether to the right.</param>
    /// <returns>Whether the file was written.</returns>
    internal async Task<bool> RotateAndSaveAsync(bool right)
    {
        if (_document is not { } document)
        {
            return false;
        }

        await ExecuteBatchAsync(right ? BatchActionNames.RotateRight : BatchActionNames.RotateLeft).ConfigureAwait(true);
        return await SaveInPlaceAsync(document).ConfigureAwait(true);
    }

    /// <summary>Gives the documents away as they are, with their engine, changes and undo steps.</summary>
    /// <returns>The documents, or <see langword="null"/> without any.</returns>
    internal DocumentGroup? Release()
    {
        if (Session.ActiveGroup is not { } group)
        {
            return null;
        }

        foreach (var document in group.Items)
        {
            UnregisterVersioning(document);
        }

        Session.RemoveGroup(group.GroupId);
        return group;
    }

    /// <summary>Takes documents that another window released.</summary>
    /// <param name="group">The documents.</param>
    internal void Adopt(DocumentGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        foreach (var document in group.Items)
        {
            RegisterVersioning(document);
        }

        Session.AddGroup(group);
        var paths = group.Items.Select(d => d.FilePath).OfType<string>().ToArray();
        _shellState.Update(s => s with
        {
            RecentPaths = paths.Concat(s.RecentPaths.Where(p => !paths.Contains(p, StringComparer.OrdinalIgnoreCase))).Take(20).ToArray(),
        });
    }
}
