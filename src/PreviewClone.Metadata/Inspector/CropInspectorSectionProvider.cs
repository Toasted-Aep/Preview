using System.Globalization;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// The Inspector "Crop" tab (selection / crop telemetry): Left / Top / Width / Height of the active selection (image)
/// or of the current page's crop box (PDF) in pixels, points, centimetres, millimetres and inches. Each unit is one
/// group named after the unit symbol (<c>px</c>, <c>pt</c>, <c>cm</c>, <c>mm</c>, <c>in</c>) so the App can show the
/// unit picked in its unit menu. Without a selection the whole image / page is reported.
/// </summary>
public sealed class CropInspectorSectionProvider : IInspectorSectionProvider
{
    /// <summary>Group of the selection summary row.</summary>
    public const string SelectionGroup = "Selection";

    /// <summary>The units reported, in display order.</summary>
    public static IReadOnlyList<LengthUnit> Units { get; } =
        [LengthUnit.Pixels, LengthUnit.Points, LengthUnit.Centimeters, LengthUnit.Millimeters, LengthUnit.Inches];

    private readonly CropTelemetry _telemetry = new();

    /// <inheritdoc/>
    public InspectorTab Tab => InspectorTab.Crop;

    /// <inheritdoc/>
    public bool AppliesTo(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload switch
        {
            ImageDocState image => image.PixelWidth > 0 && image.PixelHeight > 0,
            PdfDocState pdf => pdf.PageCount > 0,
            _ => false,
        };
    }

    /// <summary>Computes the telemetry of the document's selection (or whole extent) in <paramref name="unit"/>.</summary>
    /// <param name="document">The document.</param>
    /// <param name="viewState">The view state (current page); defaults to the document's.</param>
    /// <param name="unit">The unit.</param>
    /// <returns>The values, or <see langword="null"/> when the document has no measurable extent.</returns>
    public CropTelemetryValues? GetTelemetry(PreviewDocument document, DocumentViewState? viewState, LengthUnit unit)
    {
        ArgumentNullException.ThrowIfNull(document);
        switch (document.Payload)
        {
            case ImageDocState image when image.PixelWidth > 0 && image.PixelHeight > 0:
            {
                var rect = image.ActiveSelection?.Bounds.Normalize() ?? new RectD(0, 0, image.PixelWidth, image.PixelHeight);
                return _telemetry.ComputeForImage(
                    rect,
                    image.PixelWidth,
                    image.PixelHeight,
                    AdjustSizeCalculator.SanitizeDpi(image.DpiX),
                    AdjustSizeCalculator.SanitizeDpi(image.DpiY),
                    unit);
            }

            case PdfDocState pdf when pdf.PageCount > 0:
            {
                var page = pdf.PageOrder[Math.Clamp((viewState ?? document.ViewState).ActiveIndex, 0, pdf.PageCount - 1)];
                var geometry = page.Geometry;
                var selection = pdf.CropBoxes.TryGetValue(page.Id, out var crop) ? crop : geometry.EffectiveBox;
                return _telemetry.ComputeForPdfPage(selection, geometry, unit);
            }

            default:
                return null;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fields = new InspectorFieldBuilder();
        fields.Add("Selection", DescribeSelection(document), SelectionGroup);
        foreach (var unit in Units)
        {
            if (GetTelemetry(document, viewState, unit) is not { } values)
            {
                return fields.Build();
            }

            var group = unit.GetSymbol();
            var editable = !document.IsReadOnly;
            fields.Add("Left", InspectorFormat.Length(values.Left, unit), editable, group);
            fields.Add("Top", InspectorFormat.Length(values.Top, unit), editable, group);
            fields.Add("Width", InspectorFormat.Length(values.Width, unit), editable, group);
            fields.Add("Height", InspectorFormat.Length(values.Height, unit), editable, group);
        }

        return fields.Build();
    }

    private static string DescribeSelection(PreviewDocument document)
        => document.Payload switch
        {
            ImageDocState { ActiveSelection: { } selection } => string.Create(
                CultureInfo.InvariantCulture,
                $"{selection.Kind} {selection.Bounds.Width:0} × {selection.Bounds.Height:0} pixels"),
            ImageDocState => "None (whole image)",
            PdfDocState pdf when pdf.PageCount > 0
                && pdf.CropBoxes.ContainsKey(pdf.PageOrder[Math.Clamp(document.ViewState.ActiveIndex, 0, pdf.PageCount - 1)].Id) => "Crop box",
            _ => "None (whole page)",
        };
}
