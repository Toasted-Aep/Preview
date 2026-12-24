using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Export.Internal;

/// <summary>
/// Keeps Save, Save As and Export from replacing a file that holds more than the document, such as layers or 16 bits per channel
/// (<see cref="ProtectedFilePolicy"/>). This is the last gate: the App already asks for another file.
/// </summary>
internal static class ProtectedOriginal
{
    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>Refuses a write that would replace the document's own protected file.</summary>
    /// <param name="document">The document that is written.</param>
    /// <param name="target">The file about to be written.</param>
    /// <param name="identity">Recognises the file under another path, or <see langword="null"/>.</param>
    /// <exception cref="InvalidOperationException">The target is the protected file. The message is written for the user.</exception>
    public static void ThrowIfTarget(PreviewDocument document, string target, IFileIdentityService? identity)
    {
        if (IsTarget(document, target, identity))
        {
            throw new InvalidOperationException(ProtectedFilePolicy.OverwriteRefusal(document));
        }
    }

    /// <summary>Returns whether <paramref name="target"/> is the document's own file and that file has to be kept.</summary>
    /// <param name="document">The document.</param>
    /// <param name="target">The file about to be written.</param>
    /// <param name="identity">Recognises the file under another path, or <see langword="null"/>.</param>
    /// <returns>Whether the write would lose picture data. <see langword="false"/> when the file is gone.</returns>
    public static bool IsTarget(PreviewDocument document, string target, IFileIdentityService? identity)
        => ProtectedFilePolicy.ProtectsFile(document)
            && File.Exists(document.FilePath)
            && IsSameFile(document.FilePath, target, identity);

    private static bool IsSameFile(string original, string target, IFileIdentityService? identity)
    {
        if (string.Equals(Normalize(original), Normalize(target), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A short name, a junction, a mapped drive or a hard link: compare the files themselves.
        return identity is not null
            && File.Exists(target)
            && identity.TryGetIdentity(original) is { } first
            && identity.TryGetIdentity(target) is { } second
            && first == second;
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase) ? @"\\" + full[ExtendedUncPrefix.Length..]
            : full.StartsWith(ExtendedPrefix, StringComparison.Ordinal) ? full[ExtendedPrefix.Length..]
            : full;
    }
}
