namespace PreviewClone.Core.Documents;

/// <summary>Ephemeral view state of an image document.</summary>
public sealed class ImageViewState : DocumentViewState
{
    private double _activeHdrHeadroom = 1.0;
    private bool _softProofEnabled;

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Image;

    /// <summary>
    /// Gets or sets the HDR headroom currently applied (1 = SDR). Driven by the foreground-gated ramp (Milestone 2).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public double ActiveHdrHeadroom
    {
        get => _activeHdrHeadroom;
        set => SetProperty(ref _activeHdrHeadroom, value >= 1.0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Headroom must be finite and at least 1."));
    }

    /// <summary>Gets or sets a value indicating whether soft proofing is shown.</summary>
    public bool SoftProofEnabled
    {
        get => _softProofEnabled;
        set => SetProperty(ref _softProofEnabled, value);
    }
}
