using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Serialization;

/// <summary>
/// Describes how one overlay item kind is exchanged as an <see cref="AnnotationRecord"/>: which annotation kind it
/// becomes and exactly what is lost on the way. This is the documented loss table of
/// <see cref="AnnotationRecordConverter"/>.
/// </summary>
/// <param name="ItemKind">The overlay item kind.</param>
/// <param name="RecordKind">The annotation kind the item is written as.</param>
/// <param name="IsLossless">
/// <see langword="true"/> when the item kind exists in PDF and every value the exchange record can carry survives a
/// round trip; <see langword="false"/> when the item is approximated by a different PDF kind.
/// </param>
/// <param name="Loss">A human-readable description of what does not survive, or <see langword="null"/>.</param>
public sealed record AnnotationConversionInfo(OverlayItemKind ItemKind, AnnotationKind RecordKind, bool IsLossless, string? Loss)
{
    /// <summary>
    /// The style values every kind loses because <see cref="AnnotationRecord"/> has no field for them: dash pattern and
    /// drop shadow. Opacity survives folded into the colour alpha.
    /// </summary>
    public const string CommonStyleLoss = "Dash pattern and drop shadow are not carried by the exchange record.";
}
