using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Interaction;

/// <summary>One markup surface: a PDF page or an image frame, with the mapper between its document space and the screen.</summary>
/// <param name="PageIndex">The page (or frame) index.</param>
/// <param name="PageId">The PDF page identifier, or <see langword="null"/> for images.</param>
/// <param name="Mapper">The document ↔ screen mapper of this surface.</param>
/// <param name="DocumentBounds">The surface bounds in document units (page effective box / image rectangle), or <see langword="null"/>.</param>
public sealed record OverlayPageContext(int PageIndex, Guid? PageId, IDocumentCoordinateMapper Mapper, RectD? DocumentBounds = null);

/// <summary>Resolves the markup surfaces visible on screen (the App implements it over its page layout).</summary>
public interface IOverlayPageResolver
{
    /// <summary>Returns the surface of a page, or <see langword="null"/> when the page is not laid out.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The surface.</returns>
    OverlayPageContext? GetPage(int pageIndex);

    /// <summary>Returns the surface under a screen point, or <see langword="null"/> when the point is outside every page.</summary>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The surface.</returns>
    OverlayPageContext? HitTestPage(PointD screen);
}

/// <summary>A resolver for a single surface (an image, or one PDF page).</summary>
public sealed class SingleSurfacePageResolver : IOverlayPageResolver
{
    /// <summary>Initializes the resolver.</summary>
    /// <param name="context">The only surface.</param>
    /// <param name="restrictToBounds">
    /// Whether <see cref="HitTestPage"/> only accepts points inside <see cref="OverlayPageContext.DocumentBounds"/>.
    /// </param>
    public SingleSurfacePageResolver(OverlayPageContext context, bool restrictToBounds = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
        RestrictToBounds = restrictToBounds;
    }

    /// <summary>Gets the surface.</summary>
    public OverlayPageContext Context { get; }

    /// <summary>Gets a value indicating whether hit testing is restricted to the document bounds.</summary>
    public bool RestrictToBounds { get; }

    /// <summary>Creates a resolver for a mapper on page (frame) 0.</summary>
    /// <param name="mapper">The mapper.</param>
    /// <returns>The resolver.</returns>
    public static SingleSurfacePageResolver For(IDocumentCoordinateMapper mapper) => new(new OverlayPageContext(0, null, mapper));

    /// <inheritdoc />
    public OverlayPageContext? GetPage(int pageIndex) => pageIndex == Context.PageIndex ? Context : null;

    /// <inheritdoc />
    public OverlayPageContext? HitTestPage(PointD screen)
    {
        if (RestrictToBounds && Context.DocumentBounds is { } bounds && !bounds.Contains(Context.Mapper.ToDocument(screen)))
        {
            return null;
        }

        return Context;
    }
}

/// <summary>A resolver backed by delegates (the App's continuous-scroll page layout).</summary>
/// <param name="getPage">Returns the surface of a page index.</param>
/// <param name="hitTestPage">Returns the surface under a screen point.</param>
public sealed class DelegatePageResolver(Func<int, OverlayPageContext?> getPage, Func<PointD, OverlayPageContext?> hitTestPage) : IOverlayPageResolver
{
    private readonly Func<int, OverlayPageContext?> _getPage = getPage ?? throw new ArgumentNullException(nameof(getPage));
    private readonly Func<PointD, OverlayPageContext?> _hitTestPage = hitTestPage ?? throw new ArgumentNullException(nameof(hitTestPage));

    /// <inheritdoc />
    public OverlayPageContext? GetPage(int pageIndex) => _getPage(pageIndex);

    /// <inheritdoc />
    public OverlayPageContext? HitTestPage(PointD screen) => _hitTestPage(screen);
}
