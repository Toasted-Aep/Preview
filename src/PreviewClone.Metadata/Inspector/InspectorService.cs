using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// Inspector hub: resolves which <see cref="IInspectorSectionProvider"/>s apply to a document and returns their tabs
/// in SPEC order (General, More Info, Keywords, Annotations, Crop, then the 3D editors). When two providers claim the
/// same tab the first registered wins.
/// </summary>
public sealed class InspectorService
{
    private readonly IReadOnlyList<IInspectorSectionProvider> _providers;

    /// <summary>Initializes a new instance of the <see cref="InspectorService"/> class.</summary>
    /// <param name="providers">The registered section providers.</param>
    public InspectorService(IEnumerable<IInspectorSectionProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers
            .GroupBy(p => p.Tab)
            .Select(g => g.First())
            .OrderBy(p => p.Tab)
            .ToArray();
    }

    /// <summary>Gets every provider (one per tab) in SPEC order.</summary>
    public IReadOnlyList<IInspectorSectionProvider> Providers => _providers;

    /// <summary>Returns the providers that apply to <paramref name="document"/>, in SPEC order.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The applicable providers.</returns>
    public IReadOnlyList<IInspectorSectionProvider> GetApplicableProviders(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _providers.Where(p => p.AppliesTo(document)).ToArray();
    }

    /// <summary>Returns the tabs applicable to <paramref name="document"/>, in SPEC order.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The tabs.</returns>
    public IReadOnlyList<InspectorTab> GetTabs(PreviewDocument document)
        => GetApplicableProviders(document).Select(p => p.Tab).ToArray();

    /// <summary>Builds the fields of one tab, or an empty list when the tab does not apply to the document.</summary>
    /// <param name="document">The document.</param>
    /// <param name="tab">The tab.</param>
    /// <param name="viewState">The view state; defaults to the document's.</param>
    /// <returns>The fields.</returns>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, InspectorTab tab, DocumentViewState? viewState = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var provider = _providers.FirstOrDefault(p => p.Tab == tab);
        return provider is not null && provider.AppliesTo(document)
            ? provider.Build(document, viewState ?? document.ViewState)
            : [];
    }
}
