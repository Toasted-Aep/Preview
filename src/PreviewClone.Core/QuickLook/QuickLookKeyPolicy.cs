namespace PreviewClone.Core.QuickLook;

/// <summary>The keys Quick Look can react to outside its own window.</summary>
public enum QuickLookKey
{
    /// <summary>Any other key.</summary>
    Other,

    /// <summary>The space bar.</summary>
    Space,

    /// <summary>The letter Y.</summary>
    Y,

    /// <summary>Escape.</summary>
    Escape,
}

/// <summary>The modifier keys that are down.</summary>
[Flags]
public enum QuickLookModifiers
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Ctrl.</summary>
    Control = 1,

    /// <summary>Alt.</summary>
    Alt = 2,

    /// <summary>Shift.</summary>
    Shift = 4,

    /// <summary>The Windows key.</summary>
    Windows = 8,
}

/// <summary>What the Quick Look window shows.</summary>
public enum QuickLookPresentation
{
    /// <summary>It is closed.</summary>
    Closed,

    /// <summary>A floating window.</summary>
    Windowed,

    /// <summary>Full screen.</summary>
    FullScreen,
}

/// <summary>What Quick Look looks like when a key is pressed.</summary>
/// <param name="Presentation">What it shows.</param>
/// <param name="IsEditing">Whether Markup or Trim is active; its changes must not get lost through a key.</param>
/// <param name="SinceTyping">The time since a character was typed in the same window, or <see langword="null"/>.</param>
/// <param name="CameFromWindow">Whether full screen was entered from the floating window, to which Escape then goes back.</param>
public readonly record struct QuickLookKeyContext(QuickLookPresentation Presentation, bool IsEditing = false, TimeSpan? SinceTyping = null, bool CameFromWindow = false);

/// <summary>Decides what a key does in Explorer, on the desktop and in file dialogs. It never sees which character was typed.</summary>
public static class QuickLookKeyPolicy
{
    /// <summary>So long after a character, a space still belongs to the name that is being typed to find a file.</summary>
    public static readonly TimeSpan TypeToFindTime = TimeSpan.FromMilliseconds(700);

    /// <summary>Returns whether a key can mean something, so that all others pass without any further question.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifiers.</param>
    /// <param name="presentation">What Quick Look shows.</param>
    /// <returns><see langword="true"/> for a possible trigger.</returns>
    public static bool IsCandidate(QuickLookKey key, QuickLookModifiers modifiers, QuickLookPresentation presentation) => (key, modifiers) switch
    {
        (QuickLookKey.Space, QuickLookModifiers.None or QuickLookModifiers.Alt) => true,
        (QuickLookKey.Y, QuickLookModifiers.Control or (QuickLookModifiers.Control | QuickLookModifiers.Alt)) => true,
        (QuickLookKey.Escape, QuickLookModifiers.None) => presentation != QuickLookPresentation.Closed,
        _ => false,
    };

    /// <summary>Returns what Quick Look shows after a key, or <see langword="null"/> when the key is not for Quick Look.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifiers.</param>
    /// <param name="context">What Quick Look looks like now.</param>
    /// <returns>The new presentation; the same one is never returned.</returns>
    public static QuickLookPresentation? Decide(QuickLookKey key, QuickLookModifiers modifiers, QuickLookKeyContext context)
    {
        if (context.IsEditing || !IsCandidate(key, modifiers, context.Presentation))
        {
            return null;
        }

        if (key == QuickLookKey.Escape)
        {
            return context is { Presentation: QuickLookPresentation.FullScreen, CameFromWindow: true } ? QuickLookPresentation.Windowed : QuickLookPresentation.Closed;
        }

        if (key == QuickLookKey.Space && modifiers == QuickLookModifiers.None && context.Presentation == QuickLookPresentation.Closed && context.SinceTyping < TypeToFindTime)
        {
            return null;
        }

        if (modifiers.HasFlag(QuickLookModifiers.Alt))
        {
            return context.Presentation == QuickLookPresentation.FullScreen ? QuickLookPresentation.Closed : QuickLookPresentation.FullScreen;
        }

        return context.Presentation == QuickLookPresentation.Closed ? QuickLookPresentation.Windowed : QuickLookPresentation.Closed;
    }
}
