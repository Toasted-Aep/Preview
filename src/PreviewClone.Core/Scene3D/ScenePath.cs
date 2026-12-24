namespace PreviewClone.Core.Scene3D;

/// <summary>
/// Pure helpers for absolute USD prim paths (<c>/World/Chair/Seat</c>). Identifiers start with a letter or underscore and
/// continue with letters, digits or underscores (Unicode letters are accepted, as OpenUSD 24.03+ allows UTF-8 identifiers).
/// Property paths, variant selections and relative paths are not prim paths.
/// </summary>
public static class ScenePath
{
    /// <summary>The absolute root path (the pseudo-root).</summary>
    public const string Root = "/";

    /// <summary>The suffix used for duplicated prim names (<c>Chair_copy</c>, <c>Chair_copy2</c>, …).</summary>
    public const string CopySuffix = "_copy";

    /// <summary>Returns whether <paramref name="name"/> is a valid prim name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>Whether the name is a valid identifier.</returns>
    public static bool IsValidIdentifier(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var c in name[1..])
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns whether <paramref name="path"/> is <see cref="Root"/> or an absolute prim path.</summary>
    /// <param name="path">The path.</param>
    /// <returns>Whether the path is valid.</returns>
    public static bool IsValidPrimPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        if (path[^1] == '/')
        {
            return false;
        }

        foreach (var range in path.AsSpan(1).Split('/'))
        {
            if (!IsValidIdentifier(path.AsSpan(1)[range]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Throws when <paramref name="path"/> is not a valid prim path (the root is accepted only when allowed).</summary>
    /// <param name="path">The path.</param>
    /// <param name="paramName">The parameter name reported in the exception.</param>
    /// <param name="allowRoot">Whether <see cref="Root"/> is acceptable.</param>
    /// <returns>The path.</returns>
    /// <exception cref="ArgumentException">The path is invalid.</exception>
    public static string Validate(string? path, string paramName, bool allowRoot = false)
    {
        if (!IsValidPrimPath(path) || (!allowRoot && path == Root))
        {
            throw new ArgumentException($"'{path}' is not a valid absolute prim path.", paramName);
        }

        return path!;
    }

    /// <summary>Returns the parent path (<c>/A/B</c> → <c>/A</c>, <c>/A</c> → <c>/</c>), or <see langword="null"/> for the root.</summary>
    /// <param name="path">A valid prim path.</param>
    /// <returns>The parent path.</returns>
    public static string? GetParent(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path == Root)
        {
            return null;
        }

        var slash = path.LastIndexOf('/');
        return slash <= 0 ? Root : path[..slash];
    }

    /// <summary>Returns the last path element (<c>/A/B</c> → <c>B</c>; the root has an empty name).</summary>
    /// <param name="path">A valid prim path.</param>
    /// <returns>The name.</returns>
    public static string GetName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path == Root ? string.Empty : path[(path.LastIndexOf('/') + 1)..];
    }

    /// <summary>Appends a child name to a parent path.</summary>
    /// <param name="parent">The parent path.</param>
    /// <param name="name">The child name.</param>
    /// <returns>The child path.</returns>
    /// <exception cref="ArgumentException">The name is not a valid identifier.</exception>
    public static string Append(string parent, string name)
    {
        Validate(parent, nameof(parent), allowRoot: true);
        if (!IsValidIdentifier(name))
        {
            throw new ArgumentException($"'{name}' is not a valid prim name.", nameof(name));
        }

        return parent == Root ? Root + name : parent + "/" + name;
    }

    /// <summary>Returns whether <paramref name="path"/> lies below <paramref name="ancestor"/>.</summary>
    /// <param name="path">The candidate descendant.</param>
    /// <param name="ancestor">The ancestor.</param>
    /// <param name="includeSelf">Whether equal paths count.</param>
    /// <returns>Whether the path is a descendant.</returns>
    public static bool IsDescendantOf(string path, string ancestor, bool includeSelf = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(ancestor);
        if (path == ancestor)
        {
            return includeSelf;
        }

        if (ancestor == Root)
        {
            return path.Length > 1 && path[0] == '/';
        }

        return path.Length > ancestor.Length && path.StartsWith(ancestor, StringComparison.Ordinal) && path[ancestor.Length] == '/';
    }

    /// <summary>
    /// Returns the name for a duplicate of <paramref name="name"/> that no sibling uses yet: <c>&lt;name&gt;_copy</c>, then
    /// <c>&lt;name&gt;_copy2</c>, <c>&lt;name&gt;_copy3</c>, … (the native engine's duplicate rule).
    /// </summary>
    /// <param name="name">The source prim name.</param>
    /// <param name="existingSiblingNames">The names already used under the parent.</param>
    /// <returns>A free name.</returns>
    public static string MakeUniqueSiblingName(string name, IEnumerable<string> existingSiblingNames)
    {
        if (!IsValidIdentifier(name))
        {
            throw new ArgumentException($"'{name}' is not a valid prim name.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(existingSiblingNames);
        var taken = new HashSet<string>(existingSiblingNames, StringComparer.Ordinal);
        var candidate = name + CopySuffix;
        for (var n = 2; taken.Contains(candidate); n++)
        {
            candidate = name + CopySuffix + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return candidate;
    }
}
