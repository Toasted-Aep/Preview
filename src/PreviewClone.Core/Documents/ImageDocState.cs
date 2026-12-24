using System.Collections.ObjectModel;
using PreviewClone.Core.Color;

namespace PreviewClone.Core.Documents;

/// <summary>The persistent content model of an image document (one or more frames).</summary>
public sealed class ImageDocState : MediaPayload
{
    private string? _sourceFormatId;
    private bool _sourceHasAlpha;
    private ColorProfileInfo _sourceProfile = ColorProfileInfo.Srgb;
    private ColorProfileInfo? _softProofProfile;
    private bool _isHdrContent;
    private double _peakHeadroom = 1.0;
    private GpuAdjustmentStack _adjustments = GpuAdjustmentStack.Identity;
    private SelectionMask? _activeSelection;
    private GainMapImage? _gainMap;
    private int _loopCount;
    private bool _isDepthReduced;
    private FileOnlyContent _fileOnlyContent;
    private double _dpiX = ImageFrameBuffer.DefaultDpi;
    private double _dpiY = ImageFrameBuffer.DefaultDpi;

    /// <summary>Initializes an empty image state.</summary>
    public ImageDocState()
    {
    }

    /// <summary>Initializes an image state with frames; the resolution is taken from the first frame.</summary>
    /// <param name="frames">The frames (EXIF-normalised).</param>
    public ImageDocState(IEnumerable<ImageFrameBuffer> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        foreach (var frame in frames)
        {
            Frames.Add(frame ?? throw new ArgumentException("Frames must not contain null.", nameof(frames)));
        }

        if (Frames.Count > 0)
        {
            _dpiX = Frames[0].DpiX;
            _dpiY = Frames[0].DpiY;
        }
    }

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Image;

    /// <summary>Gets the frames (GIF frames / TIFF pages), EXIF-normalised.</summary>
    public ObservableCollection<ImageFrameBuffer> Frames { get; } = [];

    /// <summary>Gets or sets the source format (a <c>WellKnownFormatIds</c> value), or <see langword="null"/> when unsaved.</summary>
    public string? SourceFormatId
    {
        get => _sourceFormatId;
        set => SetProperty(ref _sourceFormatId, value);
    }

    /// <summary>Gets or sets a value indicating whether the source image had meaningful alpha.</summary>
    public bool SourceHasAlpha
    {
        get => _sourceHasAlpha;
        set => SetProperty(ref _sourceHasAlpha, value);
    }

    /// <summary>Gets or sets the source colour profile.</summary>
    public ColorProfileInfo SourceProfile
    {
        get => _sourceProfile;
        set => SetProperty(ref _sourceProfile, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>
    /// Gets or sets how often an animation plays (animated GIF / WebP): 0 repeats forever, 1 plays once. Save writes it back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int LoopCount
    {
        get => _loopCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            SetProperty(ref _loopCount, value);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the file holds 16 bits per channel while <see cref="Frames"/> hold 8, because the
    /// picture is too large to be edited with 16 (<see cref="ImageBufferLimit"/>). The file on disk is then worth more than the
    /// document: it is never saved over with these pixels (see <see cref="PreviewClone.Core.Versioning.ReducedDepthPolicy"/>).
    /// </summary>
    public bool IsDepthReduced
    {
        get => _isDepthReduced;
        set => SetProperty(ref _isDepthReduced, value);
    }

    /// <summary>
    /// Gets or sets the picture data that the file holds and this document does not (layers, extra channels, an animation).
    /// Like <see cref="IsDepthReduced"/>, it protects the file from being saved over
    /// (<see cref="PreviewClone.Core.Versioning.ProtectedFilePolicy"/>); a document saved to a new file has none.
    /// </summary>
    public FileOnlyContent FileOnlyContent
    {
        get => _fileOnlyContent;
        set => SetProperty(ref _fileOnlyContent, value);
    }

    /// <summary>Gets or sets the soft-proof target profile, or <see langword="null"/>.</summary>
    public ColorProfileInfo? SoftProofProfile
    {
        get => _softProofProfile;
        set => SetProperty(ref _softProofProfile, value);
    }

    /// <summary>Gets or sets a value indicating whether the content is HDR (values above SDR white).</summary>
    public bool IsHdrContent
    {
        get => _isHdrContent;
        set => SetProperty(ref _isHdrContent, value);
    }

    /// <summary>Gets or sets the content's peak headroom (linear multiple of SDR white; 1 for SDR).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public double PeakHeadroom
    {
        get => _peakHeadroom;
        set => SetProperty(ref _peakHeadroom, value >= 1.0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Headroom must be finite and at least 1."));
    }

    /// <summary>Gets or sets the Adjust Color stack.</summary>
    public GpuAdjustmentStack Adjustments
    {
        get => _adjustments;
        set => SetProperty(ref _adjustments, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>
    /// Gets or sets the gain map of the first frame (M2; Ultra HDR / ISO 21496-1), or <see langword="null"/>. Kept so the
    /// renderer can apply it at the current headroom and Save can re-mux it losslessly.
    /// </summary>
    public GainMapImage? GainMap
    {
        get => _gainMap;
        set => SetProperty(ref _gainMap, value);
    }

    /// <summary>Gets or sets the active pixel selection, or <see langword="null"/>.</summary>
    public SelectionMask? ActiveSelection
    {
        get => _activeSelection;
        set => SetProperty(ref _activeSelection, value);
    }

    /// <summary>Gets or sets the horizontal print resolution in pixels per inch.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double DpiX
    {
        get => _dpiX;
        set => SetProperty(ref _dpiX, RequireDpi(value));
    }

    /// <summary>Gets or sets the vertical print resolution in pixels per inch.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double DpiY
    {
        get => _dpiY;
        set => SetProperty(ref _dpiY, RequireDpi(value));
    }

    /// <summary>Gets the width of the first frame, or 0 when there are no frames.</summary>
    public int PixelWidth => Frames.Count > 0 ? Frames[0].Width : 0;

    /// <summary>Gets the height of the first frame, or 0 when there are no frames.</summary>
    public int PixelHeight => Frames.Count > 0 ? Frames[0].Height : 0;

    /// <summary>Gets a value indicating whether the image has more than one frame.</summary>
    public bool IsMultiFrame => Frames.Count > 1;

    private static double RequireDpi(double value)
        => value > 0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Resolution must be positive and finite.");
}
