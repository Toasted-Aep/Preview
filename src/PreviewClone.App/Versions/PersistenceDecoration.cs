using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App.Versions;

/// <summary>Wraps the registered <see cref="IDocumentPersistenceService"/> with the App's own decorators.</summary>
internal static class PersistenceDecoration
{
    /// <summary>
    /// Wraps the last non-keyed <see cref="IDocumentPersistenceService"/> registration. Call after the Export layer
    /// registered persistence and <b>before</b> <c>AddPreviewCloneVersioning()</c>, whose decorator must stay outermost (the
    /// Auto-Save coordinator relies on it and on its per-document save gate).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="wrap">Creates the decorator around the inner service.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection Decorate(IServiceCollection services, Func<IServiceProvider, IDocumentPersistenceService, IDocumentPersistenceService> wrap)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(wrap);
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var original = services[i];
            if (original.ServiceType != typeof(IDocumentPersistenceService) || original.IsKeyedService)
            {
                continue;
            }

            Func<IServiceProvider, IDocumentPersistenceService> inner = original switch
            {
                { ImplementationInstance: IDocumentPersistenceService instance } => _ => instance,
                { ImplementationFactory: { } factory } => sp => (IDocumentPersistenceService)factory(sp),
                { ImplementationType: { } type } => sp => (IDocumentPersistenceService)ActivatorUtilities.CreateInstance(sp, type),
                _ => throw new InvalidOperationException("The IDocumentPersistenceService registration cannot be decorated."),
            };
            services[i] = ServiceDescriptor.Describe(typeof(IDocumentPersistenceService), sp => wrap(sp, inner(sp)), original.Lifetime);
            break;
        }

        return services;
    }
}
