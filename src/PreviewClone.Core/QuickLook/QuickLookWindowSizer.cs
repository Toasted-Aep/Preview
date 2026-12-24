using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.QuickLook;

/// <summary>
/// The size of the Quick Look window, in DIP. Every file gets a window of its own shape until the user resizes the window; from then
/// on it keeps the user's size, whatever file comes, until Quick Look is closed.
/// </summary>
public sealed class QuickLookWindowSizer
{
    /// <summary>The height of the title bar above the content.</summary>
    public const double TitleBarHeight = 44;

    /// <summary>The largest part of the work area a new window takes.</summary>
    public const double LargestShare = 0.78;

    /// <summary>The smallest window: the buttons of the title bar need it.</summary>
    public static readonly SizeD Smallest = new(460, 320);

    /// <summary>Gets the size the user gave the window, or <see langword="null"/>.</summary>
    public SizeD? UserSize { get; private set; }

    /// <summary>Remembers a size the user dragged the window to.</summary>
    /// <param name="size">The size.</param>
    public void OnUserResized(SizeD size) => UserSize = size;

    /// <summary>Forgets the user's size: Quick Look was closed.</summary>
    public void Reset() => UserSize = null;

    /// <summary>Returns the size of the window for a file.</summary>
    /// <param name="content">The natural size of the content, for example the pixels of a picture; empty when it has none.</param>
    /// <param name="workArea">The work area of the screen.</param>
    /// <param name="canGrow">Whether small content is enlarged to a comfortable size (pages and scenes, but not pictures).</param>
    /// <param name="keepsShape">Whether content that is too large is made smaller as a whole (pictures); text and tables scroll instead.</param>
    /// <returns>The size of the window with its title bar.</returns>
    public SizeD GetSize(SizeD content, SizeD workArea, bool canGrow = false, bool keepsShape = true)
    {
        var most = new SizeD(Math.Max(Smallest.Width, workArea.Width * LargestShare), Math.Max(Smallest.Height, workArea.Height * LargestShare));
        if (UserSize is { } user)
        {
            return new SizeD(Math.Clamp(user.Width, Smallest.Width, Math.Max(Smallest.Width, workArea.Width)), Math.Clamp(user.Height, Smallest.Height, Math.Max(Smallest.Height, workArea.Height)));
        }

        if (!(content.Width > 0) || !(content.Height > 0) || !double.IsFinite(content.Width) || !double.IsFinite(content.Height))
        {
            return new SizeD(Math.Min(most.Width, 860), Math.Min(most.Height, 640));
        }

        if (!keepsShape)
        {
            return new SizeD(Math.Clamp(content.Width, Smallest.Width, most.Width), Math.Clamp(content.Height + TitleBarHeight, Smallest.Height, most.Height));
        }

        var fit = Math.Min(most.Width / content.Width, (most.Height - TitleBarHeight) / content.Height);
        var scale = canGrow ? fit : Math.Min(1, fit);
        return new SizeD(Math.Clamp(content.Width * scale, Smallest.Width, most.Width), Math.Clamp((content.Height * scale) + TitleBarHeight, Smallest.Height, most.Height));
    }
}
