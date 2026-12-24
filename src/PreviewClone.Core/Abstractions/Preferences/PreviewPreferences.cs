using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>Whether the App is light or dark (Settings › General › Appearance).</summary>
public enum AppAppearance
{
    /// <summary>Like Windows, and changing with it.</summary>
    System,

    /// <summary>Always light.</summary>
    Light,

    /// <summary>Always dark.</summary>
    Dark,
}

/// <summary>The user preferences (Settings window: General, Images, PDF, 3D). Immutable; use <c>with</c> to change.</summary>
public sealed record PreviewPreferences
{
    /// <summary>The current schema version written to disk.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The default Liquid Glass intensity.</summary>
    public const float DefaultLiquidGlassIntensity = 0.5f;

    private const char ProgramSeparator = '|'; // no file name contains it

    private readonly float _liquidGlassIntensity = DefaultLiquidGlassIntensity;

    // One text instead of a list: records compare lists by reference, and equal preferences must be equal.
    private readonly string _quickLookExcludedPrograms = string.Empty;

    /// <summary>Gets the default preferences.</summary>
    public static PreviewPreferences Default { get; } = new();

    /// <summary>Gets the schema version of the stored file.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    // ---- General ----

    /// <summary>Gets whether the App is light or dark.</summary>
    public AppAppearance Appearance { get; init; } = AppAppearance.System;

    /// <summary>Gets the canvas backdrop colour shown through transparent image regions.</summary>
    [JsonConverter(typeof(ColorRgbaJsonConverter))]
    public ColorRgba WindowBackdropColor { get; init; } = new(0x2B, 0x2B, 0x2B, 0xFF);

    /// <summary>Gets the Liquid Glass intensity: 0 = tinted … 1 = ultraclear (clamped; NaN becomes the default).</summary>
    public float LiquidGlassIntensity
    {
        get => _liquidGlassIntensity;
        init => _liquidGlassIntensity = float.IsNaN(value) ? DefaultLiquidGlassIntensity : Math.Clamp(value, 0f, 1f);
    }

    /// <summary>
    /// Gets the default save behaviour (Settings › General › Default Save Behaviour, enabled in Milestone 3):
    /// <see cref="PersistenceMode.ExplicitSave"/> or <see cref="PersistenceMode.AutoSaveWithLocalSnapshots"/>. Other modes are
    /// per-document states and are sanitized to Explicit Save.
    /// </summary>
    public PersistenceMode DefaultSaveBehavior { get; init; } = PersistenceMode.ExplicitSave;

    /// <summary>Gets a value indicating whether Auto-Save is the default save behaviour.</summary>
    [JsonIgnore]
    public bool IsAutoSaveDefault => DefaultSaveBehavior == PersistenceMode.AutoSaveWithLocalSnapshots;

    /// <summary>Gets the one-time answer to the on-device AI model download consent (M3).</summary>
    public AiDownloadConsent AiDownloadConsent { get; init; } = AiDownloadConsent.Unknown;

    /// <summary>Gets the folder the Signature Vault syncs to (e.g. inside OneDrive), or <see langword="null"/> when sync is off (M3).</summary>
    public string? SignatureSyncFolder
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>Gets a value indicating whether Live Text (background OCR of images and scanned pages) is on (M3; default on).</summary>
    public bool LiveTextEnabled { get; init; } = true;

    /// <summary>Gets the preferred OCR language as a BCP-47 tag, or <see langword="null"/> for the user-profile languages (M3).</summary>
    public string? PreferredOcrLanguage
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    // ---- Quick Look ----

    /// <summary>Gets a value indicating whether Quick Look works in Explorer; the App then stays in memory without a window (M5; default on).</summary>
    public bool QuickLookEnabled { get; init; } = true;

    /// <summary>Gets a value indicating whether Quick Look closes when another program comes to the front (M5; default off).</summary>
    public bool QuickLookClosesOutside { get; init; }

    /// <summary>Gets a value indicating whether Quick Look lists what is in an archive (M5; default on).</summary>
    public bool QuickLookInspectsArchives { get; init; } = true;

    /// <summary>Gets a value indicating whether Quick Look uses the previews other programs install in Windows (M5; default on).</summary>
    public bool QuickLookUsesPreviewHandlers { get; init; } = true;

    /// <summary>Gets the programs whose file dialogs Quick Look leaves alone, for example <c>photoshop.exe</c> (M5).</summary>
    public IReadOnlyList<string> QuickLookExcludedPrograms
    {
        get => _quickLookExcludedPrograms.Length == 0 ? [] : _quickLookExcludedPrograms.Split(ProgramSeparator);
        init => _quickLookExcludedPrograms = string.Join(
            ProgramSeparator,
            (value ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // ---- Images ----

    /// <summary>Gets how several images opened together are arranged.</summary>
    public OpenGroupingPolicy ImageOpenPolicy { get; init; } = OpenGroupingPolicy.GroupInOneWindow;

    /// <summary>Gets what 100 % means for images.</summary>
    public ScaleMode ImageScale100Mode { get; init; } = ScaleMode.PixelPerPoint;

    // ---- PDF ----

    /// <summary>Gets what 100 % means for PDFs.</summary>
    public ScaleMode PdfScale100Mode { get; init; } = ScaleMode.PixelPerPoint;

    /// <summary>Gets a value indicating whether PDFs reopen on the last viewed page.</summary>
    public bool PdfRememberLastPage { get; init; } = true;

    /// <summary>Gets the default PDF layout.</summary>
    public PdfLayoutMode PdfDefaultLayout { get; init; } = PdfLayoutMode.ContinuousScroll;

    /// <summary>Gets a value indicating whether logical page numbers are used by default.</summary>
    public bool PdfUseLogicalPageNumbers { get; init; } = true;

    /// <summary>Gets a value indicating whether text and line art are anti-aliased.</summary>
    public bool PdfSmoothTextAndLineArt { get; init; } = true;

    /// <summary>Gets a value indicating whether the author name is added to new annotations.</summary>
    public bool PdfAddAuthorName { get; init; }

    /// <summary>Gets the author name for annotations, or <see langword="null"/>.</summary>
    public string? AnnotationAuthorName { get; init; }

    // ---- 3D ----

    /// <summary>Gets the default 3D renderer (Settings › 3D, enabled in Milestone 4).</summary>
    public RendererBackend3D Default3DRenderer { get; init; } = RendererBackend3D.Direct3D12Pbr;

    /// <summary>Gets the default lighting environment of new 3D viewports (Settings › 3D, Milestone 4; default Studio).</summary>
    public EnvironmentPreset Default3DEnvironment { get; init; } = EnvironmentPreset.Studio;

    /// <summary>Gets a value indicating whether the infinite ground grid is shown in 3D viewports (Settings › 3D, Milestone 4; default on).</summary>
    public bool Scene3DShowGrid { get; init; } = true;

    /// <summary>Gets the author name to stamp on new annotations, or <see langword="null"/> when disabled or empty.</summary>
    [JsonIgnore]
    public string? EffectiveAnnotationAuthor
        => PdfAddAuthorName && !string.IsNullOrWhiteSpace(AnnotationAuthorName) ? AnnotationAuthorName.Trim() : null;

    /// <summary>Returns a copy in which undefined enum values (e.g. from a hand-edited file) are replaced by defaults.</summary>
    /// <returns>The sanitized preferences.</returns>
    public PreviewPreferences Sanitize()
    {
        var d = Default;
        return this with
        {
            SchemaVersion = CurrentSchemaVersion,
            Appearance = Enum.IsDefined(Appearance) ? Appearance : d.Appearance,
            DefaultSaveBehavior = DefaultSaveBehavior is PersistenceMode.ExplicitSave or PersistenceMode.AutoSaveWithLocalSnapshots ? DefaultSaveBehavior : d.DefaultSaveBehavior,
            AiDownloadConsent = Enum.IsDefined(AiDownloadConsent) ? AiDownloadConsent : d.AiDownloadConsent,
            ImageOpenPolicy = Enum.IsDefined(ImageOpenPolicy) ? ImageOpenPolicy : d.ImageOpenPolicy,
            ImageScale100Mode = Enum.IsDefined(ImageScale100Mode) ? ImageScale100Mode : d.ImageScale100Mode,
            PdfScale100Mode = Enum.IsDefined(PdfScale100Mode) ? PdfScale100Mode : d.PdfScale100Mode,
            PdfDefaultLayout = Enum.IsDefined(PdfDefaultLayout) ? PdfDefaultLayout : d.PdfDefaultLayout,
            Default3DRenderer = Enum.IsDefined(Default3DRenderer) ? Default3DRenderer : d.Default3DRenderer,
            Default3DEnvironment = Enum.IsDefined(Default3DEnvironment) ? Default3DEnvironment : d.Default3DEnvironment,
        };
    }
}
