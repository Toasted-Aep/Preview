using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Interop;
using PreviewClone.App.Logging;
using PreviewClone.App.Overlay;
using PreviewClone.App.QuickLook;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;

namespace PreviewClone.App;

/// <summary>
/// Application entry point and composition root: DI container, logging (Debug + rolling file log), preferences,
/// unhandled-exception logging, command-line files and the <see cref="WindowManager"/>.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan s_moreFiles = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan s_mostTimeToEnd = TimeSpan.FromSeconds(3);
    private readonly CommandLineOptions _options;
    private readonly SingleInstance _instance;
    private readonly RollingFileLoggerProvider _fileLogger;
    private readonly ILogger _logger;
    private DispatcherQueueTimer? _requestTimer;
    private bool _isQuitting;

    /// <summary>Initializes the singleton application object.</summary>
    /// <param name="options">The command line.</param>
    /// <param name="instance">This start's place among all starts of the App.</param>
    internal App(CommandLineOptions options, SingleInstance instance)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        if (_options.Theme is { } theme)
        {
            // '--theme light|dark' forces the theme (screenshot tests).
            RequestedTheme = theme;
            ForcedTheme = theme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;
        }

        InitializeComponent();
        // Test switch '--data-root <folder>': settings, logs, the Version Store, downloaded models and (unless --vault-root is
        // given) the Signature Vault / personal information live under that folder, so verification runs never touch the
        // user's real data. '--clipboard-capture <folder>' writes Copy / Copy Subject results there instead of the clipboard.
        var dataRoot = _options.Switches.GetValueOrDefault("data-root");
        var paths = string.IsNullOrWhiteSpace(dataRoot) ? AppPaths.Default : new AppPaths(dataRoot);
        _fileLogger = new RollingFileLoggerProvider(paths.LogsFolder, ConfiguredLogLevel());
        var vaultRoot = _options.Switches.GetValueOrDefault("vault-root") ?? (string.IsNullOrWhiteSpace(dataRoot) ? null : Path.Combine(paths.Root, "Vault"));
        Services = ConfigureServices(paths, _fileLogger, vaultRoot, isolated: !string.IsNullOrWhiteSpace(dataRoot), simulateArm64: _options.Switches.ContainsKey("3d-simulate-arm64"));
        if (_options.Switches.GetValueOrDefault("clipboard-capture") is { Length: > 0 } capture)
        {
            Ai.ClipboardWriter.CaptureFolder = Path.GetFullPath(capture);
        }

        if (_options.Switches.ContainsKey("3d-preview-unavailable"))
        {
            // Test switch '--3d-preview-unavailable': Version History draws 3D versions as on a PC without the 3D renderer.
            Versions.Scene3DPreviewRenderer.SimulatedUnavailableReason = "The 3D renderer was turned off for this run (--3d-preview-unavailable).";
        }

        if (_options.Switches.GetValueOrDefault("image-buffer-limit") is { Length: > 0 } limit && long.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var maxBytes) && maxBytes > 0)
        {
            // Test switch '--image-buffer-limit <bytes>': pictures over this size count as too large for memory, so that the
            // behaviour at the limit (268 megapixels with 16 bits per channel) can be checked with small ones.
            ImageBufferLimit.SetProcessLimit(maxBytes);
        }

        _logger = Services.GetRequiredService<ILogger<App>>();
        UnhandledException += OnUnhandledException;
        UiThread.UnhandledCallbackException = ex => _logger.LogError(ex, "A queued UI callback failed.");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => _logger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception (terminating: {Terminating}).", e.IsTerminating);
        if (Environment.GetEnvironmentVariable("PREVIEWCLONE_FIRSTCHANCE") == "1")
        {
            // Diagnostics switch: native XAML fail-fasts (stowed 0xC000027B) bypass every handler above, so log each
            // first-chance managed exception with its stack to find the throwing call.
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => _logger.LogWarning("First-chance {Type}: {Message}\n{Stack}", e.Exception.GetType().Name, e.Exception.Message, Environment.StackTrace);
        }
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _logger.LogError(e.Exception, "Unobserved task exception.");
            e.SetObserved();
        };
    }

    /// <summary>Gets the theme forced with <c>--theme</c>, or <see langword="null"/> to follow the system.</summary>
    public static ElementTheme? ForcedTheme { get; private set; }

    /// <summary>Gets the current application instance.</summary>
    public static new App Current => (App)Application.Current;

    /// <summary>Gets the root service provider (composition root).</summary>
    public IServiceProvider Services { get; }

    /// <inheritdoc />
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        UiThread.Initialize(DispatcherQueue.GetForCurrentThread());
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown; // Quick Look goes on without a window
        var files = ActivationFiles.Get(_options.Files, _logger);
        _logger.LogInformation("Preview Clone starting ({Files} file(s), theme {Theme}).", files.Count, _options.Theme?.ToString() ?? "system");
        try
        {
            await Services.GetRequiredService<IPreferencesStore>().LoadAsync();
            await Services.GetRequiredService<ShellStateStore>().LoadAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Loading settings failed; using defaults.");
        }

        try
        {
            var glassMonitor = Services.GetRequiredService<GlassPolicyMonitor>();
            ApplyGlassTestSwitches(glassMonitor);
            glassMonitor.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The glass policy monitor could not start; capsules use solid brushes.");
        }

        try
        {
            LogCompositionRoot();
            var windows = Services.GetRequiredService<WindowManager>();
            var quickLook = Services.GetRequiredService<QuickLookBackgroundHost>();
            windows.LastWindowClosed += (_, _) => OnNothingLeft();
            quickLook.Stopped += (_, _) => OnNothingLeft();
            if (_instance.IsElected)
            {
                quickLook.Allow();
                if (_options.Switches.ContainsKey("quick-look"))
                {
                    _instance.CommandHandler = quickLook.RunCommandAsync;
                }
            }

            // Several files selected in Explorer can start the App once for each: they belong together.
            files = [.. files.Concat(_instance.Take().SelectMany(r => r.Files)).Distinct(StringComparer.OrdinalIgnoreCase)];
            _instance.OnArrival(() => UiThread.Post(OnRequests)); // the first file can wait for its password as long as it likes
            if (files.Count > 0 || !SingleInstance.IsBackgroundStart(_options))
            {
                await windows.OpenStartupAsync(files, _options.Switches);
            }
            else if (!quickLook.IsRunning)
            {
                OnNothingLeft(); // Windows started the App at sign-in, but Quick Look is switched off
                return;
            }

            StartVersionMaintenance();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // OnLaunched is async void: an escaping exception would fail fast through the dispatcher (0xC000027B).
            _logger.LogError(ex, "Opening the startup files failed.");
            if (Services.GetRequiredService<WindowManager>().Windows.Count == 0)
            {
                End(); // nothing would ever end this process
            }
        }
    }

    /// <summary>Gets the command line.</summary>
    internal CommandLineOptions Options => _options;

    /// <summary>Closes all windows, asking about unsaved changes, and ends the App, Quick Look included.</summary>
    /// <returns><see langword="false"/> when the user wants to keep a window.</returns>
    internal async Task<bool> QuitAsync()
    {
        const int MostRounds = 100;
        if (_isQuitting)
        {
            return true;
        }

        _isQuitting = true;
        try
        {
            // Quick Look is asked twice: while a window waits for an answer, the user can open it again and mark something up.
            // And what is marked up there can go to a new window while Quick Look is asked for the second time.
            var windows = Services.GetRequiredService<WindowManager>();
            var isAgreed = await AskAllAsync();
            for (var round = 0; isAgreed && windows.Windows.Count > 0 && round < MostRounds; round++)
            {
                await Task.Delay(50); // a window that is closing already needs a moment
                isAgreed = await AskAllAsync();
            }

            if (!isAgreed || !_instance.TryEnd())
            {
                return StayOpen(); // the user goes on, or opened another file while a window was asking
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Quitting: not every window could ask about its changes.");
            if (Services.GetRequiredService<WindowManager>().HasWindows)
            {
                return StayOpen();
            }
        }

        try
        {
            _logger.LogInformation("Quitting.");
            _requestTimer?.Stop();
            _instance.Release();
            Services.GetRequiredService<QuickLookBackgroundHost>().Dispose();
            if (Services.GetService<PreviewClone.Versioning.VersionTracker>() is { } tracker)
            {
                await tracker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); // versions that are being written
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Quitting: something did not end cleanly.");
        }

        End();
        return true;

        async Task<bool> AskAllAsync()
        {
            var quickLook = Services.GetRequiredService<QuickLookBackgroundHost>();
            return await quickLook.RequestCloseAsync() && await Services.GetRequiredService<WindowManager>().CloseAllAsync() && await quickLook.RequestCloseAsync();
        }

        bool StayOpen()
        {
            _isQuitting = false;
            OnRequests(); // what came in the meantime
            return false;
        }
    }

    /// <summary>
    /// Ends the process. Everything is saved by now. What follows is Windows taking the window system and the graphics driver apart,
    /// which has taken 15 seconds at times; "no process is left" must not depend on that.
    /// </summary>
    private void End()
    {
        _fileLogger.Flush();
        new Thread(() =>
        {
            Thread.Sleep(s_mostTimeToEnd);
            _logger.LogWarning("Windows needs too long to end the App; ending it now.");
            _fileLogger.Flush();
            NativeMethods.TerminateProcess(-1, 0);
        }) { IsBackground = true, Name = "End" }.Start();
        Exit();
    }

    /// <summary>The last window was closed, or Quick Look was switched off.</summary>
    private void OnNothingLeft()
    {
        if (!_isQuitting && !Services.GetRequiredService<WindowManager>().HasWindows && !Services.GetRequiredService<QuickLookBackgroundHost>().IsRunning)
        {
            UiThread.Post(() => _ = QuitAsync()); // after the window has gone
        }
    }

    /// <summary>Another start handed its files over. More can follow at once, one start for each selected file.</summary>
    private void OnRequests()
    {
        if (_requestTimer is null)
        {
            _requestTimer = UiThread.Queue.CreateTimer();
            _requestTimer.IsRepeating = false;
            _requestTimer.Interval = s_moreFiles;
            _requestTimer.Tick += (_, _) => UiThread.Run(async () =>
            {
                if (_isQuitting)
                {
                    return; // they stay in the queue until it is clear whether the App ends
                }

                var requests = _instance.Take();
                var files = requests.SelectMany(r => r.Files).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (files.Length > 0 || requests.Any(r => !r.IsBackground))
                {
                    await Services.GetRequiredService<WindowManager>().OpenActivationAsync(files);
                }
            });
        }

        _requestTimer.Start();
    }

    /// <summary>The M3 ports the composition root must register exactly once (logged at start-up as evidence).</summary>
    private static readonly Type[] CompositionPorts =
    [
        typeof(IVisionService),
        typeof(ITextLayerProvider),
        typeof(IModelManager),
        typeof(PreviewClone.Core.Abstractions.Forms.IFormFieldService),
        typeof(PreviewClone.Core.Abstractions.Forms.IPersonalInfoStore),
        typeof(PreviewClone.Core.Abstractions.Signatures.ISignatureVault),
        typeof(PreviewClone.Core.Abstractions.Signatures.ISignatureCapture),
        typeof(PreviewClone.Core.Abstractions.Persistence.IDocumentPersistenceService),
        typeof(PreviewClone.Core.Abstractions.Persistence.IVersionStore),
        typeof(PreviewClone.Core.Abstractions.Persistence.IVersionTracker),
        typeof(PreviewClone.Core.Abstractions.Persistence.IAutoSaveCoordinator),
    ];

    private static string _registrationSummary = string.Empty;

    /// <summary>
    /// Logs which implementation each Milestone 3 port resolved to, how often it was registered and the persistence decorator
    /// chain (the Versioning decorator must wrap the redaction guard and the Export service exactly once).
    /// </summary>
    private void LogCompositionRoot()
    {
        try
        {
            var resolved = string.Join(", ", CompositionPorts.Select(t => $"{t.Name}={Services.GetService(t)?.GetType().Name ?? "none"}"));
            var chain = new List<string>();
            object? link = Services.GetService<PreviewClone.Core.Abstractions.Persistence.IDocumentPersistenceService>();
            while (link is not null && chain.Count < 8)
            {
                chain.Add(link.GetType().Name);
                link = link.GetType().GetProperty("Inner")?.GetValue(link);
            }

            _logger.LogInformation("Composition root: registrations [{Registrations}]; resolved [{Resolved}]; persistence chain {Chain}.", _registrationSummary, resolved, string.Join(" → ", chain));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The composition-root report failed.");
        }
    }

    /// <summary>Runs the Version Store retention once at start-up (M3-DESIGN §8), off the UI thread; failures are only logged.</summary>
    private void StartVersionMaintenance()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            // Working copies of 3D scenes are deleted with their document; a crash leaves them.
            if (PreviewClone.Scene3D.Scene3DTempFolders.Sweep() is > 0 and var folders)
            {
                _logger.LogInformation("Removed {Count} leftover 3D working folder(s).", folders);
            }

            if (Services.GetService<AppPaths>() is { } folder)
            {
                QuickLook.Viewers.FontSpecimenView.Sweep(folder.TempFolder);
            }
        });

        if (Services.GetService<PreviewClone.Versioning.VersionTracker>() is not { } tracker)
        {
            return;
        }

        var tempVersions = Services.GetService<AppPaths>() is { } paths ? Path.Combine(paths.TempFolder, "Versions") : null;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                SweepVersionTempCopies(tempVersions);
                var report = await tracker.RunMaintenanceAsync().ConfigureAwait(false);
                _logger.LogInformation("Version Store maintenance at start-up: {Versions} version(s), {Blobs} blob(s), {Bytes} bytes freed.", report.Removed.Count, report.BlobsRemoved, report.BytesFreed);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Version Store maintenance at start-up failed.");
            }
        });
    }

    /// <summary>
    /// Deletes decompressed Version History preview copies left in %TEMP% by a crash or kill (older than an hour, so a
    /// browser open in another instance keeps its copies; files still in use are skipped).
    /// </summary>
    private void SweepVersionTempCopies(string? root)
    {
        if (root is null || !Directory.Exists(root))
        {
            return;
        }

        var removed = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddHours(-1))
                {
                    Directory.Delete(folder, recursive: true);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "A Version History temporary copy is still in use: {Folder}.", folder);
            }
        }

        if (removed > 0)
        {
            _logger.LogInformation("Removed {Count} leftover Version History temporary folder(s).", removed);
        }
    }

    private static LogLevel ConfiguredLogLevel()
        => Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("PREVIEWCLONE_LOGLEVEL"), ignoreCase: true, out var level) ? level : LogLevel.Information;

    private static ServiceProvider ConfigureServices(AppPaths paths, RollingFileLoggerProvider fileLogger, string? vaultRoot = null, bool isolated = false, bool simulateArm64 = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        if (isolated)
        {
            services.AddSingleton(new PreviewClone.Versioning.VersionStoreOptions { RootDirectory = Path.Combine(paths.Root, "Versions") });
            services.AddSingleton(new PreviewClone.Vision.VisionOptions { ModelsDirectory = Path.Combine(paths.Root, "Models") });
        }

        services.AddLogging(builder =>
        {
            builder.AddDebug();
            builder.AddProvider(fileLogger);
            // PREVIEWCLONE_LOGLEVEL=Debug|Trace raises the verbosity for diagnostics.
            builder.SetMinimumLevel(ConfiguredLogLevel());
        });
        services.AddSingleton<IPreferencesStore>(sp =>
        {
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Preferences");
            return new JsonPreferencesStore(paths.SettingsFile, (message, ex) => log.LogWarning(ex, "{Message}", message));
        });

        services
            .AddPreviewCloneOverlay()
            .AddPreviewClonePdf()
            .AddPreviewCloneImaging()
            .AddPreviewCloneRendering()
            .AddPreviewCloneMetadata()
            .AddPreviewCloneExport();

        // M3-DESIGN §8: staged redactions are never auto-saved. The guard wraps the Export persistence service and must be
        // added before AddPreviewCloneVersioning(), whose decorator (and per-document save gate) stays outermost.
        Versions.AutoSaveRedactionGuard.Decorate(services);

        // Auto-Save of single-file USD scenes goes through the document's 3D session (M4-DESIGN §1).
        Versions.PersistenceDecoration.Decorate(services, static (sp, inner) => new Scene3D.Scene3DPersistenceService(
            inner,
            () => sp.GetService<PreviewClone.Core.Abstractions.Scene3D.IScene3DEngine>()));
        if (!string.IsNullOrWhiteSpace(vaultRoot))
        {
            // Test switch '--vault-root <folder>': the Signature Vault and the personal information profile live in that folder
            // (screenshot runs never touch the user's real vault or profile).
            services.AddSingleton(new PreviewClone.Vault.VaultStorageOptions(vaultRoot));
        }

        services
            .AddPreviewCloneVision()
            .AddPreviewCloneVersioning()
            .AddPreviewCloneVault();

        // Milestone 4 (ARCHITECTURE §10): the managed scene layer and the 3D renderers on the shared Rendering device.
        // 3D exports that use the current renderer get the same OpenUSD Storm frame source as the viewport (M4-DESIGN §9).
        if (simulateArm64)
        {
            // Test switch '--3d-simulate-arm64': the x64 build behaves as the ARM64 build (no native 3D engine; M4-DESIGN §0).
            services.AddSingleton(PreviewClone.Scene3D.Scene3DEngineOptions.Default with { SimulateArm64 = true });
        }

        services.AddSingleton(new PreviewClone.Scene3D.Export.Scene3DExportServiceOptions
        {
            ConfigureRenderer = static (renderer, session) => Scene3D.RendererBridge.ConnectForExport(renderer, session),
        });
        services
            .AddPreviewCloneScene3D()
            .AddPreviewCloneRendering3D();

        // App-owned registrations; TryAdd so the integrator / engines can supply their own first.
        services.TryAddSingleton<IDocumentEngineRegistry>(sp => new DocumentEngineRegistry(sp.GetServices<IDocumentEngine>()));
        services.TryAddSingleton<IAlphaGuardrail>(sp => new AlphaGuardrail(sp.GetService<IImageCodecRegistry>()));
        services.AddSingleton<IOverlayPresenterFactory, Win2DOverlayPresenterFactory>();
        services.AddSingleton<IOverlayRasterizer, Win2DOverlayRasterizer>(); // image markup is burned in on Save / Export
        services.TryAddSingleton<IOverlayPresenterFactory, NullOverlayPresenterFactory>();
        services.TryAddSingleton<IOverlaySceneGraphFactory, InMemoryOverlaySceneGraphFactory>();
        services.AddSingleton<EngineServices>();
        services.AddSingleton<ShellStateStore>();
        services.AddSingleton<DocumentService>();
        services.AddSingleton<BatchActionCatalog>();
        services.AddSingleton<GlassPolicyMonitor>();
        services.AddSingleton(sp => new AppearanceService(sp.GetRequiredService<IPreferencesStore>(), sp.GetRequiredService<ILogger<AppearanceService>>(), Current._options.Switches.GetValueOrDefault("windows-mode-key")));
        services.AddSingleton<Hdr.HdrStatusBoard>();
        services.AddSingleton<WindowManager>();
        services.AddSingleton<QuickLookBackgroundHost>();
        services.AddSingleton<Versions.VersioningShell>();
        // M3-DESIGN §2/§9: one readiness cache + consent/download flow shared by every window.
        services.AddSingleton(sp => new Ai.AiShell(
            sp.GetRequiredService<IVisionService>(),
            sp.GetService<IModelManager>(),
            sp.GetService<PreviewClone.Vision.Models.ModelManager>(),
            sp.GetRequiredService<IPreferencesStore>(),
            sp.GetRequiredService<ILogger<Ai.AiShell>>()));

        _registrationSummary = string.Join(", ", CompositionPorts.Select(t => $"{t.Name}×{services.Count(d => d.ServiceType == t)}"));
        try
        {
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        }
        catch (AggregateException ex)
        {
            // An engine registration is incomplete: keep the shell usable (the failing service resolves to an error later).
            System.Diagnostics.Debug.WriteLine($"DI validation failed: {ex}");
            using var bootstrap = services.BuildServiceProvider();
            bootstrap.GetService<ILoggerFactory>()?.CreateLogger<App>().LogError(ex, "Service registration validation failed; continuing without validation.");
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = true });
        }
    }

    /// <summary>
    /// Applies the glass screenshot/test switches: <c>--no-transparency</c> forces the transparency-off fallback (solid chrome)
    /// and <c>--glass-intensity &lt;0..1&gt;</c> overrides the Liquid Glass Intensity preference for this run only.
    /// </summary>
    private void ApplyGlassTestSwitches(GlassPolicyMonitor monitor)
    {
        if (_options.Switches.ContainsKey("no-transparency"))
        {
            monitor.TransparencyOverride = false;
        }

        if (_options.Switches.TryGetValue("glass-intensity", out var raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var intensity))
        {
            monitor.IntensityOverride = Math.Clamp(intensity, 0.0, 1.0);
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        _logger.LogCritical(e.Exception, "Unhandled UI exception: {Message}", e.Message);
        _fileLogger.Flush();

        // Keep the app alive for recoverable UI-thread exceptions; the log has the details.
        e.Handled = e.Exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    }
}
