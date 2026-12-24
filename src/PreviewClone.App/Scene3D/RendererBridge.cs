using System.Collections.Concurrent;
using System.Numerics;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering3D;
using PreviewClone.Scene3D;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// The only place where the App touches the concrete 3D types (M4-DESIGN §5 Storm hookup, documented in the scene3d and
/// renderer handoffs): it connects a native document's OpenUSD Storm frames to the D3D12 viewport renderer, runs the
/// one-time Storm probe and hands the Photoreal environment to the renderer. Everything else goes through Core ports.
/// </summary>
internal static class RendererBridge
{
    private static readonly ConcurrentDictionary<EnvironmentPreset, Lazy<string>> s_environmentMaps = new();
    private static readonly Lazy<string> s_environmentFolder = new(Scene3DTempFolders.Create); // swept at a later start
    private static Task<Scene3DEngineCapabilities>? s_stormProbe;

    /// <summary>Raised on a worker thread once the Storm probe has finished (the renderer menus re-evaluate availability).</summary>
    public static event EventHandler? StormProbeCompleted;

    /// <summary>Starts the one-time OpenUSD Storm probe of the engine (no-op when it ran or the engine is not native).</summary>
    /// <param name="engine">The 3D engine.</param>
    /// <param name="logger">The logger.</param>
    public static void ProbeStorm(IScene3DEngine engine, ILogger logger)
    {
        if (s_stormProbe is not null || engine is not Scene3DEngine native || !native.Capabilities.NativeUsdAvailable)
        {
            return;
        }

        s_stormProbe = native.ProbeStormAsync();
        s_stormProbe.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                {
                    logger.LogInformation(t.Exception, "The OpenUSD Storm probe failed.");
                }

                StormProbeCompleted?.Invoke(null, EventArgs.Empty);
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// Connects an offline export renderer to a session's Storm frame source (the export service's
    /// <c>ConfigureRenderer</c> hook); Storm counts as available once the one-time probe succeeded.
    /// </summary>
    /// <param name="renderer">The export renderer.</param>
    /// <param name="session">The exported session.</param>
    public static void ConnectForExport(IScene3DRenderer renderer, IScene3DSession session)
    {
        var probe = s_stormProbe;
        var capabilities = probe is { IsCompletedSuccessfully: true } ? probe.Result : null;
        ConnectCore(renderer, session, capabilities, EnvironmentPreset.Studio);
    }

    /// <summary>
    /// Connects (or disconnects) the Storm frame source of <paramref name="session"/> to the viewport renderer and sets the
    /// Photoreal environment. A non-native document (managed import) gets no Storm frames, with the reason.
    /// </summary>
    /// <param name="renderer">The viewport renderer.</param>
    /// <param name="session">The document's session, or <see langword="null"/> to disconnect.</param>
    /// <param name="engine">The engine (Storm capability).</param>
    /// <param name="photorealEnvironment">The environment of Photoreal mode (Settings › 3D › Default environment).</param>
    public static void Connect(IScene3DRenderer renderer, IScene3DSession? session, IScene3DEngine? engine, EnvironmentPreset photorealEnvironment)
        => ConnectCore(renderer, session, engine?.Capabilities, photorealEnvironment);

    private static void ConnectCore(IScene3DRenderer renderer, IScene3DSession? session, Scene3DEngineCapabilities? capabilities, EnvironmentPreset photorealEnvironment)
    {
        if (renderer is not D3D12Scene3DRenderer d3d)
        {
            return;
        }

        d3d.PhotorealEnvironment = photorealEnvironment;
        if (session is not Scene3DSession scene)
        {
            d3d.SetExternalFrameProvider(null, session is null ? null : "OpenUSD Storm needs the native 3D engine.");
            return;
        }

        if (!scene.IsNative)
        {
            d3d.SetExternalFrameProvider(null, "OpenUSD Storm renders USD stages; this imported file has not been converted to a stage yet.");
            return;
        }

        if (capabilities is not { StormAvailable: true })
        {
            d3d.SetExternalFrameProvider(null, scene.StormUnavailableReason ?? capabilities?.Reason ?? "OpenUSD Storm is not available on this PC (it needs OpenGL 4.5).");
            return;
        }

        d3d.SetExternalFrameProvider(async (request, ct) =>
        {
            var frame = await scene.RenderStormFrameAsync(
                new StormFrameRequest(request.Width, request.Height, request.Camera, request.TimeCode, Vector4.Zero, null, request.View, request.Projection, EnvironmentFor(request.Environment)),
                ct).ConfigureAwait(false);
            return frame is null ? null : new ExternalFrame(frame.Width, frame.Height, frame.Rgba16F);
        });
    }

    /// <summary>
    /// A lighting preset for Storm: its map (written once per process) and key light. <see langword="null"/> (the stage's lights,
    /// or a head light without any) for <see cref="EnvironmentPreset.StageLights"/> and when the map cannot be written.
    /// </summary>
    private static StormEnvironment? EnvironmentFor(EnvironmentPreset preset)
    {
        if (preset == EnvironmentPreset.StageLights)
        {
            return null;
        }

        try
        {
            var map = s_environmentMaps.GetOrAdd(preset, static p => new Lazy<string>(() =>
            {
                var path = Path.Combine(s_environmentFolder.Value, $"{p}.hdr".ToLowerInvariant());
                File.WriteAllBytes(path, EnvironmentMap.ToRadianceHdr(p));
                return path;
            })).Value;
            return EnvironmentMap.KeyLight(preset) is { } key ? new StormEnvironment(map, key.Direction, key.Irradiance) : new StormEnvironment(map);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // Storm falls back to its head light
        }
    }
}
