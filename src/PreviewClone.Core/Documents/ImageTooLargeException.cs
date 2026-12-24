using System.Globalization;

namespace PreviewClone.Core.Documents;

/// <summary>
/// A picture does not fit into memory: its pixels are over <see cref="ImageBufferLimit"/>, or the PC has too little free
/// memory for them. Opening, editing, saving and exporting throw this instead of an <see cref="OverflowException"/> or
/// <see cref="OutOfMemoryException"/>, so that the caller can report it and the open document stays as it was. The message is
/// written for the user.
/// </summary>
public sealed class ImageTooLargeException : Exception
{
    /// <summary>Initializes an exception with a general message.</summary>
    public ImageTooLargeException()
        : this("The picture is too large for the available memory.")
    {
    }

    /// <summary>Initializes an exception.</summary>
    /// <param name="message">The message shown to the user.</param>
    public ImageTooLargeException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception with a cause.</summary>
    /// <param name="message">The message shown to the user.</param>
    /// <param name="innerException">The cause.</param>
    public ImageTooLargeException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets a value indicating whether free memory was the problem (closing other files can help), not the limit.</summary>
    public bool IsOutOfMemory { get; private init; }

    /// <summary>Creates the exception for a picture whose pixels are over <see cref="ImageBufferLimit"/>.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="format">The pixel format it needs.</param>
    /// <returns>The exception.</returns>
    public static ImageTooLargeException OverLimit(int width, int height, PixelFormatKind format)
    {
        var bytes = (double)width * height * format.BytesPerPixel();
        return new ImageTooLargeException(string.Create(
            CultureInfo.CurrentCulture,
            $"A picture of {width:N0} × {height:N0} pixels with {format.BitsPerChannel()} bits per channel needs {Size(bytes)} of memory in one piece. The largest possible size is {Size(ImageBufferLimit.MaxBytes)}."));
    }

    /// <summary>Creates the exception for a picture that needs more memory than is free.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="bytes">The bytes that could not be allocated, or 0 when unknown.</param>
    /// <param name="cause">The cause.</param>
    /// <returns>The exception.</returns>
    public static ImageTooLargeException NotEnoughMemory(int width, int height, long bytes, OutOfMemoryException cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
        var need = bytes > 0 ? $" ({Size(bytes)} more is needed)" : string.Empty;
        return new ImageTooLargeException(
            string.Create(CultureInfo.CurrentCulture, $"There is not enough free memory for this picture of {width:N0} × {height:N0} pixels{need}. Close other files or apps and try again."),
            cause)
        {
            IsOutOfMemory = true,
        };
    }

    /// <summary>Creates the exception for work on a picture that ran out of memory at an unknown place (a codec, a copy).</summary>
    /// <param name="cause">The cause.</param>
    /// <returns>The exception.</returns>
    public static ImageTooLargeException NotEnoughMemory(OutOfMemoryException cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
        return new ImageTooLargeException("There is not enough free memory for this picture. Close other files or apps and try again.", cause) { IsOutOfMemory = true };
    }

    private static string Size(double bytes) => bytes switch
    {
        >= 1024d * 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024d * 1024 * 1024):0.0} GB"),
        >= 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024 * 1024):0.0} MB"),
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024:0.0} KB"),
    };
}
