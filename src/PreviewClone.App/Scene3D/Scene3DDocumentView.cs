using System.Numerics;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// The view model of one open 3D document (M4-DESIGN §6/§8), shared by the canvas viewport, the 3D toolbar, the Object
/// Hierarchy / Cameras sidebar and the Inspector: the session, the orbit camera, the animation clock, the renderer,
/// environment and appearance choices, the selection and every viewer-side edit (eye toggles, camera locks, new cameras,
/// stage reorientation) as undoable <see cref="Scene3DCommand"/>s on the document's stack. One instance per document, kept
/// for the document's lifetime; every member is used on the UI thread (session events are marshalled to it).
/// </summary>
internal sealed partial class Scene3DDocumentView : ObservableObject
{
    private const double InitialYawDegrees = 35;
    private const double InitialPitchDegrees = 22;
    private static readonly ConditionalWeakTable<PreviewDocument, Scene3DDocumentView> s_views = new();

    private readonly IPreferencesStore _preferences;
    private readonly IScene3DEngine _engine;
    private readonly ILogger _logger;
    private CameraState? _viewportCamera;
    private bool _framed;
    private bool _warningsDismissed;
    private bool _timeBusy;
    private double? _pendingTime;
    private EnvironmentPreset _environment;
    private bool _clicked;

    private Scene3DDocumentView(PreviewDocument document, IScene3DSession session, IScene3DEngine engine, IPreferencesStore preferences, ILogger logger)
    {
        Document = document;
        Session = session;
        _engine = engine;
        _preferences = preferences;
        _logger = logger;
        ViewState = document.GetViewState<Scene3DViewState>();
        var snapshot = session.Snapshot;
        Orbit = new OrbitCameraController(snapshot.StageInfo.UpAxis);
        Clock = snapshot.StageInfo.HasTimeRange ? AnimationClock.FromStage(snapshot.StageInfo) : null;
        if (Clock is not null && session.TimeCode >= Clock.StartTimeCode && session.TimeCode <= Clock.EndTimeCode)
        {
            Clock.Scrub(session.TimeCode);
        }

        _environment = preferences.Current.Default3DEnvironment;
        ViewState.ActiveRenderer = preferences.Current.Default3DRenderer;
        WasForked = session.IsForked;
        session.Changed += OnSessionChanged;
        ViewState.SelectedPrimPaths.CollectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised on the UI thread after the scene changed (edit, undo, time change, fork).</summary>
    public event EventHandler<SceneChange>? SceneChanged;

    /// <summary>Raised when anything that affects the rendered frame changed (camera, time, appearance, renderer, environment).</summary>
    public event EventHandler? FrameInvalidated;

    /// <summary>Raised when the selection changed.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised once when the first edit forked the document into an edited copy.</summary>
    public event EventHandler? Forked;

    /// <summary>Raised when navigation left a scene camera for the free viewport camera, with the camera's name.</summary>
    public event EventHandler<string>? LeftCamera;

    /// <summary>Gets the document.</summary>
    public PreviewDocument Document { get; }

    /// <summary>Gets the session.</summary>
    public IScene3DSession Session { get; }

    /// <summary>Gets the document's 3D view state.</summary>
    public Scene3DViewState ViewState { get; }

    /// <summary>Gets the current snapshot.</summary>
    public SceneSnapshot Snapshot => Session.Snapshot;

    /// <summary>Gets the orbit camera of the viewport.</summary>
    public OrbitCameraController Orbit { get; }

    /// <summary>Gets the animation clock, or <see langword="null"/> when the stage has no time range (renewed when the file is read again).</summary>
    public AnimationClock? Clock { get; private set; }

    /// <summary>Gets the current time code.</summary>
    public double TimeCode => Clock?.CurrentTimeCode ?? Session.TimeCode;

    /// <summary>Gets a value indicating whether the stage is animated (the scrubber is shown).</summary>
    public bool HasAnimation => Clock?.HasAnimation == true;

    /// <summary>Gets a value indicating whether the document had forked when last observed.</summary>
    public bool WasForked { get; private set; }

    /// <summary>Gets the engine capabilities.</summary>
    public Scene3DEngineCapabilities Capabilities => _engine.Capabilities;

    /// <summary>Gets or sets the renderer backend of this document.</summary>
    public RendererBackend3D Backend
    {
        get => ViewState.ActiveRenderer;
        set
        {
            if (ViewState.ActiveRenderer != value)
            {
                ViewState.ActiveRenderer = value;
                OnPropertyChanged();
                Invalidate();
            }
        }
    }

    /// <summary>Gets or sets the appearance settings (Exposure, Gamma, Photoreal, Shadow Distance).</summary>
    public Viewport3DSettings Appearance
    {
        get => ViewState.Appearance;
        set
        {
            if (ViewState.Appearance != value)
            {
                ViewState.Appearance = value;
                OnPropertyChanged();
                Invalidate();
            }
        }
    }

    /// <summary>Gets or sets the lighting environment of this document.</summary>
    public EnvironmentPreset Environment
    {
        get => _environment;
        set
        {
            if (SetProperty(ref _environment, value))
            {
                Invalidate();
            }
        }
    }

    /// <summary>Gets the environment used for the frame (Photoreal uses the default environment, M4-DESIGN §5).</summary>
    public EnvironmentPreset EffectiveEnvironment => Appearance.PhotorealRendering ? _preferences.Current.Default3DEnvironment : _environment;

    /// <summary>Gets a value indicating whether the ground grid is drawn.</summary>
    public bool ShowGrid => _preferences.Current.Scene3DShowGrid;

    /// <summary>Gets the active camera path (<see cref="Scene3DViewState.ViewportPerspectiveCameraPath"/> for the free camera).</summary>
    public string ActiveCameraPath => ViewState.ActiveCameraPath;

    /// <summary>Gets the active scene camera, or <see langword="null"/> for the viewport perspective.</summary>
    public SceneCamera? ActiveCamera => ViewState.IsViewportCameraActive ? null : Snapshot.Cameras.FirstOrDefault(c => c.Path == ViewState.ActiveCameraPath);

    /// <summary>Gets a value indicating whether navigation is locked (looking through a locked camera).</summary>
    public bool IsCameraLocked => Orbit.IsLocked;

    /// <summary>Gets the selected prim paths.</summary>
    public IReadOnlyList<string> Selection => ViewState.SelectedPrimPaths;

    /// <summary>Gets the stage and session warnings still to show (empty once dismissed).</summary>
    public IReadOnlyList<string> VisibleWarnings => _warningsDismissed ? [] : Session.Warnings;

    /// <summary>Gets the status line of the title block (format, then "x64 engine unavailable", "View only" or "Edited copy").</summary>
    public string StatusText
    {
        get
        {
            var state = Document.Payload as Scene3DState;
            var format = FormatLabel(state?.SourceFormat ?? Snapshot.StageInfo.SourceFormat, state?.HasGaussianSplats == true);
            string? mode = Session.EditPolicy == Scene3DEditMode.ViewOnly && !_engine.Capabilities.NativeUsdAvailable
                ? "x64 engine unavailable"
                : Scene3DEditPolicy.GetSubtitle(Session.EditPolicy, Session.IsForked);
            return mode is null ? format : $"{format} — {mode}";
        }
    }

    /// <summary>Returns the view of <paramref name="document"/>, creating it on first use.</summary>
    /// <param name="document">The document (any kind).</param>
    /// <param name="engines">The engine services.</param>
    /// <param name="preferences">The preferences.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The view, or <see langword="null"/> when the document is not an open 3D document of the registered engine.</returns>
    public static Scene3DDocumentView? Get(PreviewDocument? document, EngineServices engines, IPreferencesStore preferences, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(engines);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(logger);
        if (document is not { Kind: DocumentKind.Scene3D } || document.IsDisposed)
        {
            return null;
        }

        if (s_views.TryGetValue(document, out var existing))
        {
            return existing;
        }

        if (engines.Scene3DEngine is not { } engine)
        {
            return null;
        }

        IScene3DSession session;
        try
        {
            session = engine.GetSession(document);
        }
        catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogWarning(ex, "The 3D document {Name} has no engine session.", document.DisplayName);
            return null;
        }

        var view = new Scene3DDocumentView(document, session, engine, preferences, logger);
        s_views.AddOrUpdate(document, view);
        return view;
    }

    /// <summary>Returns the view of <paramref name="document"/> when it was already created.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The view, or <see langword="null"/>.</returns>
    public static Scene3DDocumentView? Existing(PreviewDocument? document)
        => document is not null && s_views.TryGetValue(document, out var view) && !document.IsDisposed ? view : null;

    /// <summary>Returns the display label of a 3D format.</summary>
    /// <param name="format">The format.</param>
    /// <param name="splats">Whether the scene holds Gaussian splats.</param>
    /// <returns>The label.</returns>
    public static string FormatLabel(Format3D format, bool splats) => format switch
    {
        Format3D.Usd => "USD scene",
        Format3D.Usda => "USDA scene",
        Format3D.Usdc => "USDC scene",
        Format3D.Usdz => "USDZ scene",
        Format3D.Ply => splats ? "PLY Gaussian splats" : "PLY mesh",
        Format3D.Stl => "STL mesh",
        Format3D.Vdb => "OpenVDB volume",
        Format3D.Gltf => "glTF scene",
        _ => "3D scene",
    };

    /// <summary>Raises <see cref="FrameInvalidated"/> (the viewport renders a new frame).</summary>
    public void Invalidate() => FrameInvalidated?.Invoke(this, EventArgs.Empty);

    /// <summary>Hides the stage warnings until the document is reopened.</summary>
    public void DismissWarnings()
    {
        _warningsDismissed = true;
        OnPropertyChanged(nameof(VisibleWarnings));
    }

    /// <summary>Frames the whole scene the first time the document is shown.</summary>
    /// <param name="aspect">The viewport aspect ratio.</param>
    public void EnsureFramed(double aspect)
    {
        if (_framed || !(aspect > 0))
        {
            return;
        }

        _framed = true;
        var bounds = SceneBounds();
        if (bounds.IsFinite)
        {
            Orbit.SetSceneBounds(bounds);
            var wasLocked = Orbit.IsLocked;
            Orbit.IsLocked = false;

            // Start from an elevated three-quarter view (35° around, 22° above) rather than straight on.
            Orbit.Orbit(-InitialYawDegrees * Math.PI / 180.0 / Orbit.OrbitRadiansPerPixel, InitialPitchDegrees * Math.PI / 180.0 / Orbit.OrbitRadiansPerPixel);
            Orbit.FrameBounds(bounds, aspect);
            Orbit.IsLocked = wasLocked;
        }
    }

    /// <summary>
    /// Called after the session read the file again (an in-place restore or Revert To): the selection is cleared, warnings show
    /// again, the animation clock follows the file's time range (keeping the session's time), and the viewport camera stays where
    /// it is unless the restored scene is out of its view, in which case it is framed again.
    /// </summary>
    public void OnReloadedFromDisk()
    {
        var snapshot = Snapshot;
        Orbit.UpAxis = snapshot.StageInfo.UpAxis;
        ViewState.SelectedPrimPaths.Clear();
        _pivots.Clear();
        _clicked = false;
        _warningsDismissed = false;
        Clock?.Pause();
        Clock = snapshot.StageInfo.HasTimeRange ? AnimationClock.FromStage(snapshot.StageInfo) : null;
        if (Clock is not null && Session.TimeCode >= Clock.StartTimeCode && Session.TimeCode <= Clock.EndTimeCode)
        {
            Clock.Scrub(Session.TimeCode);
        }

        ViewState.Animation = Clock?.ToPlayback() ?? AnimationPlayback.Stopped;
        var bounds = SceneBounds();
        if (bounds.IsFinite)
        {
            Orbit.SetSceneBounds(bounds);
            if (ViewState.IsViewportCameraActive && !IsInView(bounds))
            {
                _framed = false; // framed again on the next frame
            }
        }

        if (!ViewState.IsViewportCameraActive && ActiveCamera is null)
        {
            LookThrough(null); // the camera looked through is not in the restored scene
        }

        WasForked = Session.IsForked;
        OnPropertyChanged(nameof(Clock));
        OnPropertyChanged(nameof(HasAnimation));
        OnPropertyChanged(nameof(VisibleWarnings));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsCameraLocked));
        Invalidate();
    }

    /// <summary>Zoom to Fit (Ctrl+0): frames every visible object.</summary>
    /// <param name="aspect">The viewport aspect ratio.</param>
    /// <returns>Whether the camera moved.</returns>
    public bool FrameAll(double aspect) => Frame(SceneBounds(), aspect);

    /// <summary>Zoom to Selection (Ctrl+3): frames the selected objects (everything when nothing is selected).</summary>
    /// <param name="aspect">The viewport aspect ratio.</param>
    /// <returns>Whether the camera moved.</returns>
    public bool FrameSelection(double aspect)
        => Selection.Count == 0 ? FrameAll(aspect) : Frame(BoundsOf(Selection), aspect);

    /// <summary>Frames one prim (double-click).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="aspect">The viewport aspect ratio.</param>
    /// <returns>Whether the camera moved.</returns>
    public bool FramePrim(string primPath, double aspect) => Frame(BoundsOf([primPath]), aspect);

    /// <summary>Called after a navigation gesture moved the camera: leaves a look-through camera for the free viewport camera.</summary>
    public void OnNavigated()
    {
        if (!ViewState.IsViewportCameraActive)
        {
            // An unlocked scene camera is not authored by navigation: the view continues as the free perspective camera.
            var left = ScenePath.GetName(ViewState.ActiveCameraPath);
            ViewState.ActiveCameraPath = Scene3DViewState.ViewportPerspectiveCameraPath;
            _viewportCamera = null;
            OnPropertyChanged(nameof(ActiveCameraPath));
            LeftCamera?.Invoke(this, left);
        }

        Invalidate();
    }

    /// <summary>Looks through a scene camera, or returns to the free viewport camera.</summary>
    /// <param name="cameraPath">The camera path, or <see langword="null"/> / the viewport path for the free camera.</param>
    public void LookThrough(string? cameraPath)
    {
        if (cameraPath is null || cameraPath == Scene3DViewState.ViewportPerspectiveCameraPath)
        {
            if (!ViewState.IsViewportCameraActive)
            {
                ViewState.ActiveCameraPath = Scene3DViewState.ViewportPerspectiveCameraPath;
                Orbit.IsLocked = false;
                if (_viewportCamera is { } saved)
                {
                    Orbit.Camera = saved;
                }

                _viewportCamera = null;
            }
        }
        else if (Snapshot.Cameras.FirstOrDefault(c => c.Path == cameraPath) is { } camera)
        {
            if (ViewState.IsViewportCameraActive)
            {
                _viewportCamera = Orbit.Camera;
            }

            ViewState.ActiveCameraPath = camera.Path;
            ApplyCamera(camera);
        }

        OnPropertyChanged(nameof(ActiveCameraPath));
        OnPropertyChanged(nameof(IsCameraLocked));
        Invalidate();
    }

    /// <summary>Starts or pauses playback (Space; Alt-click Play plays once).</summary>
    /// <param name="once">Whether to play once instead of looping.</param>
    public void TogglePlay(bool once = false)
    {
        if (Clock is null)
        {
            return;
        }

        if (Clock.IsPlaying && !once)
        {
            Clock.Pause();
        }
        else
        {
            Clock.Play(once);
        }

        SyncPlayback();
    }

    /// <summary>Moves the animation to a time code (scrubber).</summary>
    /// <param name="timeCode">The time code.</param>
    public void Scrub(double timeCode)
    {
        if (Clock?.Scrub(timeCode) == true)
        {
            RequestTime(Clock.CurrentTimeCode);
        }

        SyncPlayback();
    }

    /// <summary>Advances a playing clock (animation timer).</summary>
    /// <param name="elapsed">The wall-clock time since the last tick.</param>
    /// <returns>Whether the clock is still playing.</returns>
    public bool Tick(TimeSpan elapsed)
    {
        if (Clock is not { IsPlaying: true })
        {
            return false;
        }

        if (Clock.Advance(elapsed))
        {
            RequestTime(Clock.CurrentTimeCode);
        }

        if (!Clock.IsPlaying)
        {
            SyncPlayback();
        }

        return Clock.IsPlaying;
    }

    /// <summary>Replaces the selection.</summary>
    /// <param name="paths">The selected prim paths.</param>
    public void Select(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = paths.Distinct(StringComparer.Ordinal).ToList();
        var current = ViewState.SelectedPrimPaths;
        if (current.SequenceEqual(list, StringComparer.Ordinal))
        {
            return;
        }

        current.Clear();
        foreach (var path in list)
        {
            current.Add(path);
        }

        Invalidate();
    }

    /// <summary>Adds or removes one prim from the selection (Shift-click).</summary>
    /// <param name="path">The prim path.</param>
    public void ToggleSelection(string path)
    {
        if (!ViewState.SelectedPrimPaths.Remove(path))
        {
            ViewState.SelectedPrimPaths.Add(path);
        }

        Invalidate();
    }

    /// <summary>
    /// Resolves a viewport click to the prim to select (M4-DESIGN §7): the top-most ancestor below the prim that encloses the
    /// scene (<see cref="SceneSelection.FindEnclosingRoot"/>); a second click on the same object drills down one level.
    /// </summary>
    /// <param name="pickedPath">The picked prim path.</param>
    /// <param name="adds">Whether the click adds to the selection (Shift): it then never drills down.</param>
    /// <returns>The prim to select.</returns>
    public string ResolveClickSelection(string pickedPath, bool adds = false)
    {
        var path = SceneSelection.ResolveClick(pickedPath, SceneSelection.FindEnclosingRoot(Snapshot), Selection, drillDown: _clicked && !adds);
        _clicked |= !adds;
        return path;
    }

    /// <summary>Toggles a prim's visibility as one undoable edit (Object Hierarchy eye).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>A task.</returns>
    public Task ToggleVisibilityAsync(string primPath)
    {
        var before = Snapshot.FindPrim(primPath)?.Visibility ?? PrimVisibility.Inherited;
        var after = before == PrimVisibility.Invisible ? PrimVisibility.Inherited : PrimVisibility.Invisible;
        return ExecuteAsync(new SetVisibilityEdit(primPath, before, after));
    }

    /// <summary>Locks or unlocks a scene camera as one undoable edit.</summary>
    /// <param name="cameraPath">The camera path.</param>
    /// <param name="locked">The new lock state.</param>
    /// <returns>A task.</returns>
    public Task SetCameraLockedAsync(string cameraPath, bool locked)
    {
        if (Snapshot.Cameras.FirstOrDefault(c => c.Path == cameraPath) is not { } camera || camera.IsLocked == locked)
        {
            return Task.CompletedTask;
        }

        return ExecuteAsync(new SetCameraEdit(camera, camera with { IsLocked = locked }));
    }

    /// <summary>Adds a Standard or Immersive camera at the current viewpoint (Cameras sidebar "+").</summary>
    /// <param name="kind">The camera kind.</param>
    /// <param name="aspect">The viewport aspect ratio (the film back and resolution follow it).</param>
    /// <returns>The new camera path.</returns>
    public async Task<string> AddCameraAtViewpointAsync(CameraKind kind, double aspect)
    {
        aspect = aspect > 0 && double.IsFinite(aspect) ? Math.Clamp(aspect, 0.2, 5.0) : 16.0 / 9.0;
        var camera = Orbit.Camera;
        var baseName = kind == CameraKind.Immersive ? "ImmersiveCamera" : "Camera";
        // Under the default prim (or its Cameras group), so that scenes which reference this file include the camera.
        var path = SceneSelection.MakeCameraPath(Snapshot, baseName);
        var vertical = SceneCamera.DefaultVerticalApertureMm;
        var focal = vertical / (2.0 * Math.Tan(camera.VerticalFovRadians * 0.5));
        var width = 1920;
        var height = Math.Max(1, (int)Math.Round(width / aspect));
        var distance = Math.Max(camera.Distance, 1e-4f);
        var scene = new SceneCamera(path)
        {
            Kind = kind,
            FocalLengthMm = focal,
            VerticalApertureMm = vertical,
            HorizontalApertureMm = vertical * width / height,
            ClippingNear = Math.Max(camera.Near, 1e-5f),
            ClippingFar = float.IsFinite(camera.Far) ? Math.Max(camera.Far, camera.Near * 2f) : 1_000_000.0,
            FocusDistance = distance,
            ResolutionWidth = width,
            ResolutionHeight = height,
            ConvergenceDistance = kind == CameraKind.Immersive ? distance : 0,
        };
        await ExecuteAsync(new AddCameraEdit(scene, camera.GetCameraToWorld())).ConfigureAwait(true);
        return path;
    }

    /// <summary>Reorients the stage to Y-up or Z-up as one undoable edit (Inspector › General).</summary>
    /// <param name="upAxis">The new up axis.</param>
    /// <returns>A task.</returns>
    public Task ReorientStageAsync(UpAxis upAxis)
    {
        var before = Snapshot.StageInfo.UpAxis;
        return before == upAxis ? Task.CompletedTask : ExecuteAsync(new ReorientStageEdit(before, upAxis));
    }

    /// <summary>Runs an edit as one command on the document's undo stack.</summary>
    /// <param name="edit">The edit.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">The document is view-only (the message says why).</exception>
    public async Task ExecuteAsync(Scene3DEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (Session.EditPolicy == Scene3DEditMode.ViewOnly)
        {
            throw new InvalidOperationException(_engine.Capabilities.Reason is { Length: > 0 } reason
                ? $"This 3D document is view only: {reason}."
                : "This 3D document is view only.");
        }

        await Document.UndoStack.ExecuteAsync(new Scene3DCommand(Session, edit)).ConfigureAwait(true);
        CheckForked();
    }

    /// <summary>Returns the world bounds of the given prims (and their descendants) at the current time.</summary>
    /// <param name="paths">The prim paths.</param>
    /// <returns>The bounds.</returns>
    public BoundingBox3D BoundsOf(IReadOnlyCollection<string> paths)
    {
        var snapshot = Snapshot;
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prim in snapshot.Prims)
        {
            foreach (var path in paths)
            {
                if (ScenePath.IsDescendantOf(prim.Path, path, includeSelf: true))
                {
                    expanded.Add(prim.Path);
                    break;
                }
            }
        }

        foreach (var path in paths)
        {
            expanded.Add(path);
        }

        try
        {
            return snapshot.ComputeWorldBounds(TimeCode, expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Computing selection bounds failed.");
            return BoundingBox3D.Empty;
        }
    }

    /// <summary>Returns the world bounds of the whole visible scene at the current time.</summary>
    /// <returns>The bounds.</returns>
    public BoundingBox3D SceneBounds()
    {
        try
        {
            return Snapshot.ComputeWorldBounds(TimeCode);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Computing scene bounds failed.");
            return BoundingBox3D.Empty;
        }
    }

    /// <summary>Returns the world matrix of a prim at the current time (identity when unknown).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>The matrix.</returns>
    public Matrix4x4 WorldOf(string primPath)
    {
        try
        {
            return Snapshot.Transforms.GetWorld(primPath, TimeCode);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "No world transform for {Path}.", primPath);
            return Matrix4x4.Identity;
        }
    }

    /// <summary>Returns whether the centre of <paramref name="bounds"/> lies inside the viewport camera's field of view, in front of it.</summary>
    private bool IsInView(BoundingBox3D bounds)
    {
        var camera = Orbit.Camera;
        var forward = camera.Target - camera.Position;
        if (forward.LengthSquared() < 1e-12f)
        {
            return false;
        }

        var toCentre = bounds.Center - camera.Position;
        var distance = toCentre.Length();
        if (distance < 1e-6f)
        {
            return true;
        }

        var cosine = Vector3.Dot(Vector3.Normalize(forward), toCentre / distance);
        var halfAngle = Math.Min(camera.VerticalFovRadians, 2.5f) * 0.75f; // a little wider than half the vertical field of view
        return cosine >= MathF.Cos(halfAngle);
    }

    private bool Frame(BoundingBox3D bounds, double aspect)
    {
        if (!bounds.IsFinite || !(aspect > 0))
        {
            return false;
        }

        if (!ViewState.IsViewportCameraActive && Orbit.IsLocked)
        {
            return false; // A locked camera ignores navigation.
        }

        if (Orbit.SceneBounds.IsEmpty)
        {
            Orbit.SetSceneBounds(SceneBounds());
        }

        var moved = Orbit.FrameBounds(bounds, aspect);
        if (moved)
        {
            OnNavigated();
        }

        return moved;
    }

    private void ApplyCamera(SceneCamera camera)
    {
        try
        {
            Orbit.IsLocked = false;
            Orbit.LookThrough(camera, WorldOf(camera.Path));
            Orbit.IsLocked = camera.IsLocked;
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Cannot look through {Camera}.", camera.Path);
        }
    }

    private void RequestTime(double timeCode)
    {
        if (_timeBusy)
        {
            _pendingTime = timeCode;
            Invalidate();
            return;
        }

        _ = SetTimeAsync(timeCode);
    }

    private async Task SetTimeAsync(double timeCode)
    {
        _timeBusy = true;
        try
        {
            double? next = timeCode;
            while (next is { } t)
            {
                _pendingTime = null;
                try
                {
                    await Session.SetTimeAsync(t).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(ex, "Setting the 3D time code {Time} failed.", t);
                }

                next = _pendingTime;
            }
        }
        finally
        {
            _timeBusy = false;
        }

        if (ActiveCamera is { } camera)
        {
            ApplyCamera(camera); // An animated camera follows the time.
        }

        Invalidate();
    }

    private void SyncPlayback()
    {
        if (Clock is not null)
        {
            ViewState.Animation = Clock.ToPlayback();
        }

        OnPropertyChanged(nameof(Clock));
        Invalidate();
    }

    private void CheckForked()
    {
        if (!WasForked && Session.IsForked)
        {
            WasForked = true;
            Document.PersistenceMode = Scene3DEditPolicy.GetPersistenceMode(Session.EditPolicy, true);
            OnPropertyChanged(nameof(StatusText));
            Forked?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnSessionChanged(object? sender, SceneChange change) => UiThread.Post(() =>
    {
        if (Document.IsDisposed)
        {
            return;
        }

        ForgetPivots(change);
        var snapshot = Snapshot;
        if (change.Has(SceneChangeKind.Stage) && Orbit.UpAxis != snapshot.StageInfo.UpAxis)
        {
            Orbit.UpAxis = snapshot.StageInfo.UpAxis;
            if (Document.Payload is Scene3DState state)
            {
                state.StageUpAxis = snapshot.StageInfo.UpAxis;
            }
        }

        if (change.Has(SceneChangeKind.Topology) || change.Has(SceneChangeKind.Stage) || change.Has(SceneChangeKind.Visibility) || change.Has(SceneChangeKind.Geometry))
        {
            var bounds = SceneBounds();
            if (bounds.IsFinite)
            {
                Orbit.SetSceneBounds(bounds);
            }
        }

        if (change.Has(SceneChangeKind.Cameras) && ActiveCamera is { } camera)
        {
            ApplyCamera(camera); // Lock toggles and camera edits apply to the look-through view at once.
        }
        else if (change.Has(SceneChangeKind.Cameras) && !ViewState.IsViewportCameraActive)
        {
            LookThrough(null); // The active camera was removed (undo of Add Camera).
        }

        // Selected prims that no longer exist (undo of a duplicate) leave the selection.
        var stale = Selection.Where(p => snapshot.FindPrim(p) is null && snapshot.FindMaterial(p) is null).ToArray();
        foreach (var path in stale)
        {
            ViewState.SelectedPrimPaths.Remove(path);
        }

        CheckForked();
        OnPropertyChanged(nameof(IsCameraLocked));
        OnPropertyChanged(nameof(StatusText));
        SceneChanged?.Invoke(this, change);
        Invalidate();
    });
}
