using System.Collections.ObjectModel;

namespace PreviewClone.Core.Documents;

/// <summary>The persistent content model of a 3D scene (Milestone 4: data only, no engine yet).</summary>
public sealed class Scene3DState : MediaPayload
{
    private Format3D _sourceFormat;
    private bool _isMultiLayerUsd;
    private bool _hasGaussianSplats;
    private bool _hasVolumetrics;
    private UpAxis _stageUpAxis = UpAxis.Y;
    private double _metersPerUnit = 0.01;

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Scene3D;

    /// <summary>Gets or sets the source format.</summary>
    public Format3D SourceFormat
    {
        get => _sourceFormat;
        set => SetProperty(ref _sourceFormat, value);
    }

    /// <summary>Gets or sets a value indicating whether the stage composes several layers (edits auto-fork).</summary>
    public bool IsMultiLayerUsd
    {
        get => _isMultiLayerUsd;
        set => SetProperty(ref _isMultiLayerUsd, value);
    }

    /// <summary>Gets or sets a value indicating whether the scene contains 3D Gaussian splats.</summary>
    public bool HasGaussianSplats
    {
        get => _hasGaussianSplats;
        set => SetProperty(ref _hasGaussianSplats, value);
    }

    /// <summary>Gets or sets a value indicating whether the scene contains volumes (OpenVDB).</summary>
    public bool HasVolumetrics
    {
        get => _hasVolumetrics;
        set => SetProperty(ref _hasVolumetrics, value);
    }

    /// <summary>Gets the user cameras.</summary>
    public ObservableCollection<CameraPrimSpec> UserCameras { get; } = [];

    /// <summary>Gets or sets the stage up axis.</summary>
    public UpAxis StageUpAxis
    {
        get => _stageUpAxis;
        set => SetProperty(ref _stageUpAxis, value);
    }

    /// <summary>Gets or sets the stage's metres per unit (USD default 0.01).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double MetersPerUnit
    {
        get => _metersPerUnit;
        set => SetProperty(ref _metersPerUnit, value > 0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Metres per unit must be positive and finite."));
    }
}
