using Microsoft.UI.Xaml;

namespace PreviewClone.App.Glass;

/// <summary>Maps each window's <see cref="XamlRoot"/> to its <see cref="IGlassSurfaceHost"/> so capsules find it on load.</summary>
public static class GlassHosts
{
    private static readonly List<(WeakReference<XamlRoot> Root, IGlassSurfaceHost Host)> Entries = [];
    private static readonly Lock Gate = new();

    /// <summary>Associates a host with a window root.</summary>
    /// <param name="root">The window's XAML root.</param>
    /// <param name="host">The host.</param>
    public static void Register(XamlRoot root, IGlassSurfaceHost host)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(host);
        lock (Gate)
        {
            Prune();
            Entries.Add((new WeakReference<XamlRoot>(root), host));
        }
    }

    /// <summary>Removes the association of <paramref name="host"/>.</summary>
    /// <param name="host">The host.</param>
    public static void Unregister(IGlassSurfaceHost host)
    {
        lock (Gate)
        {
            Entries.RemoveAll(e => ReferenceEquals(e.Host, host));
            Prune();
        }
    }

    /// <summary>Returns the host of the window that owns <paramref name="root"/>, or <see langword="null"/>.</summary>
    /// <param name="root">The element's XAML root.</param>
    /// <returns>The host.</returns>
    public static IGlassSurfaceHost? Find(XamlRoot? root)
    {
        if (root is null)
        {
            return null;
        }

        lock (Gate)
        {
            foreach (var (weak, host) in Entries)
            {
                if (weak.TryGetTarget(out var candidate)
                    && (ReferenceEquals(candidate, root) || ReferenceEquals(candidate.Content, root.Content)))
                {
                    return host;
                }
            }
        }

        return null;
    }

    private static void Prune() => Entries.RemoveAll(e => !e.Root.TryGetTarget(out _));
}
