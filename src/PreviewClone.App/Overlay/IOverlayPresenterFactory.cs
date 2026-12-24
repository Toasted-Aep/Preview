namespace PreviewClone.App.Overlay;

/// <summary>Creates one <see cref="IOverlayPresenter"/> per canvas (window). Registered in DI by the integrator.</summary>
public interface IOverlayPresenterFactory
{
    /// <summary>Creates a presenter.</summary>
    /// <returns>The presenter.</returns>
    IOverlayPresenter Create();
}

/// <summary>The default factory: creates <see cref="NullOverlayPresenter"/> instances.</summary>
public sealed class NullOverlayPresenterFactory : IOverlayPresenterFactory
{
    /// <inheritdoc />
    public IOverlayPresenter Create() => new NullOverlayPresenter();
}
