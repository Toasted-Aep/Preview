using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.App.Signatures;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using Windows.Graphics.Imaging;

namespace PreviewClone.App;

/// <summary>
/// Signature Vault in the main window (M3-DESIGN §7): the Markup row's Sign menu (vault thumbnails, Create Signature…,
/// Manage Signatures…, ink colour), the capture sheet and the placement of <see cref="SignatureItem"/>s at the centre of the
/// visible page or into a clicked signature field (aspect kept). These are visual signatures, not certificate signatures.
/// </summary>
public sealed partial class MainWindow
{
    private SignatureMenu _signatures = null!;

    private void InitializeSignatures() => _signatures.IsEnabled = _signatures.IsAvailable;

    // ---------------------------------------------------------------- screenshot / test switches

    /// <summary>
    /// Applies <c>--sign &lt;mode&gt;</c>: <c>menu</c> (opens the Sign menu), <c>capture-pen</c> (the capture sheet with a
    /// programmatically drawn, pressure-varying signature), <c>capture-image:PATH</c> (the Image File tab vectorising PATH),
    /// <c>capture-camera</c> (the Camera tab: device enumeration only, the camera is never started), <c>camera-denied</c> (the
    /// Camera tab with a stand-in camera that refuses access like Windows privacy settings do), <c>place</c> (places the newest
    /// vault signature on the shown page) and <c>place-image:PATH</c> (vectorises PATH, adds it to the vault and places it).
    /// Modes that write to the vault require <c>--vault-root</c> so the user's real vault is never touched.
    /// </summary>
    /// <param name="switches">The switches.</param>
    private void ApplySignatureSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("sign", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var isolated = switches.ContainsKey("vault-root") || switches.ContainsKey("data-root");
        var colon = raw.IndexOf(':', StringComparison.Ordinal);
        var mode = (colon > 0 ? raw[..colon] : raw).ToLowerInvariant();
        var argument = colon > 0 ? raw[(colon + 1)..] : null;
        RunGuarded(async () =>
        {
            await WaitForStartupDocumentAsync();
            await Task.Delay(900);
            if (_signatures is not { Vault: { } vault, Capture: { } capture })
            {
                return;
            }

            switch (mode)
            {
                case "menu":
                    ViewModel.IsMarkupToolbarOpen = true;
                    await Task.Delay(400);
                    _signatures.Show(_signatures.Button);

                    break;
                case "capture-pen":
                    await _signatures.CreateAsync(ViewModel.ActiveDocument, null, null, sheet =>
                    {
                        sheet.DrawStrokes(SyntheticSignature.Create(500, 210));
                        return Task.CompletedTask;
                    });
                    break;
                case "capture-pen-pending" when isolated:
                    // Strokes as a pen or touch leaves them (no key press): Done must finish and save the drawing.
                    await _signatures.CreateAsync(ViewModel.ActiveDocument, null, null, sheet =>
                    {
                        sheet.DrawStrokes(SyntheticSignature.Create(500, 210), finish: false);
                        return Task.CompletedTask;
                    });
                    break;
                case "capture-image" when argument is not null:
                    await _signatures.CreateAsync(ViewModel.ActiveDocument, null, null, sheet => sheet.LoadImageFileAsync(argument));
                    break;
                case "capture-camera":
                    await _signatures.CreateAsync(ViewModel.ActiveDocument, null, null, sheet =>
                    {
                        sheet.SelectTab(SignatureCaptureTab.Camera);
                        return Task.CompletedTask;
                    });
                    break;
                case "camera-denied":
                    await _signatures.CreateAsync(ViewModel.ActiveDocument, null, null, sheet => sheet.StartTestCameraAsync(), new DeniedSignatureCamera());
                    break;
                case "place" when isolated:
                    var signatures = await vault.ListAsync();
                    var newest = signatures.OrderByDescending(s => s.ModifiedAt).FirstOrDefault();
                    if (newest is null)
                    {
                        newest = capture.FromStrokes(SyntheticSignature.Create(500, 210), "Signature").Signature;
                        await vault.AddAsync(newest);
                    }

                    ViewModel.IsMarkupToolbarOpen = true;
                    await Task.Delay(300);
                    if (argument is "blue")
                    {
                        _signatures.Ink = SignatureItem.BlueInk;
                    }

                    await _signatures.PlaceAsync(ViewModel.ActiveDocument, newest, null, null);
                    break;
                case "place-image" when isolated && argument is not null:
                    var frame = await _signatures.LoadImageAsync(argument, CancellationToken.None);
                    var result = await capture.FromImageAsync(frame, new SignatureCaptureOptions("Signature (photo)"));
                    await vault.AddAsync(result.Signature);
                    ViewModel.IsMarkupToolbarOpen = true;
                    await Task.Delay(300);
                    await _signatures.PlaceAsync(ViewModel.ActiveDocument, result.Signature, null, null);
                    break;
            }
        }, "Signature screenshot switch");
    }
}
