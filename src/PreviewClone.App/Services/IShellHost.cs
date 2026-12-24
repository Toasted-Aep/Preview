using Microsoft.UI.Xaml;
using PreviewClone.App.Canvas;

namespace PreviewClone.App.Services;

/// <summary>Window services the <see cref="ViewModels.ShellViewModel"/> needs (pickers, sheets, share, canvas).</summary>
internal interface IShellHost
{
    /// <summary>Gets the window handle.</summary>
    nint Hwnd { get; }

    /// <summary>Gets the XAML root used for sheets.</summary>
    XamlRoot? XamlRoot { get; }

    /// <summary>Gets the canvas navigator, or <see langword="null"/> before the canvas exists.</summary>
    ICanvasNavigator? Canvas { get; }

    /// <summary>Shows the Open picker.</summary>
    /// <param name="extensions">The supported extensions (".pdf").</param>
    /// <returns>The chosen paths.</returns>
    Task<IReadOnlyList<string>> PickFilesToOpenAsync(IReadOnlyList<string> extensions);

    /// <summary>Shows the Save picker.</summary>
    /// <param name="suggestedName">The suggested file name without extension.</param>
    /// <param name="extension">The extension (".png").</param>
    /// <param name="typeLabel">The file type label.</param>
    /// <returns>The chosen path.</returns>
    Task<string?> PickSavePathAsync(string suggestedName, string extension, string typeLabel);

    /// <summary>Shows the folder picker.</summary>
    /// <returns>The chosen folder.</returns>
    Task<string?> PickFolderAsync();

    /// <summary>Prompts for a document password (sheet).</summary>
    /// <param name="fileName">The file name.</param>
    /// <param name="wasIncorrect">Whether a previous password was wrong.</param>
    /// <returns>The password, or <see langword="null"/> when cancelled.</returns>
    Task<string?> PromptPasswordAsync(string fileName, bool wasIncorrect);

    /// <summary>Shows the alpha guardrail prompt (Convert to PNG / Cancel).</summary>
    /// <param name="reason">The explanation.</param>
    /// <returns><see langword="true"/> to convert.</returns>
    Task<bool> ConfirmAlphaConversionAsync(string reason);

    /// <summary>Shows a message sheet.</summary>
    /// <param name="title">The title.</param>
    /// <param name="message">The message.</param>
    /// <returns>A task completing when dismissed.</returns>
    Task ShowMessageAsync(string title, string message);

    /// <summary>Shows the Windows share sheet for the active document (a 3D scene with unsaved changes asks first).</summary>
    void ShowShare();

    /// <summary>Reports a finished export with Share and Show in Folder.</summary>
    /// <param name="name">The name of the exported file.</param>
    /// <param name="files">The files written (at least one).</param>
    void ShowExported(string name, IReadOnlyList<string> files);

    /// <summary>Moves keyboard focus to the search box (expanding the pill).</summary>
    void FocusSearch();

    /// <summary>Shows or hides the floating Inspector window.</summary>
    void ToggleInspector();

    /// <summary>Shows the Settings window.</summary>
    void ShowSettings();

    /// <summary>Starts the full-screen slideshow of the active document.</summary>
    void StartSlideshow();

    /// <summary>Shows or hides the floating Adjust Color panel of the active image.</summary>
    void ToggleAdjustColor();

    /// <summary>Gets the overlay presenter of the window's canvas.</summary>
    Overlay.IOverlayPresenter? OverlayPresenter { get; }
}
