namespace PreviewClone.Core.Documents;

/// <summary>What "100 %" (Actual Size) means for images and PDFs (Settings → Images / PDF).</summary>
public enum ScaleMode
{
    /// <summary>One image pixel (or one PDF point) equals one screen point (DIP).</summary>
    PixelPerPoint,

    /// <summary>The document is shown at its physical print size (using its DPI, or 72 pt/in for PDFs).</summary>
    PhysicalSize,
}
