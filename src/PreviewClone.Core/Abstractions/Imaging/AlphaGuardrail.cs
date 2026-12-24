using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>The outcome kind of an alpha guardrail evaluation.</summary>
public enum AlphaGuardrailOutcome
{
    /// <summary>The operation may proceed.</summary>
    NotRequired,

    /// <summary>The document must be converted to PNG first (prompt Convert to PNG / Cancel).</summary>
    RequiresConversionToPng,
}

/// <summary>The decision of <see cref="IAlphaGuardrail.Evaluate(PreviewDocument, CommandCategory)"/>.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Reason">The user-facing explanation when conversion is required.</param>
public sealed record AlphaGuardrailDecision(AlphaGuardrailOutcome Outcome, string? Reason = null)
{
    /// <summary>Gets the decision allowing the operation.</summary>
    public static AlphaGuardrailDecision NotRequired { get; } = new(AlphaGuardrailOutcome.NotRequired);

    /// <summary>Gets a value indicating whether conversion to PNG is required.</summary>
    public bool IsConversionRequired => Outcome == AlphaGuardrailOutcome.RequiresConversionToPng;

    /// <summary>Creates a decision requiring conversion to PNG.</summary>
    /// <param name="reason">The user-facing explanation.</param>
    /// <returns>The decision.</returns>
    public static AlphaGuardrailDecision RequiresConversionToPng(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(AlphaGuardrailOutcome.RequiresConversionToPng, reason);
    }
}

/// <summary>
/// Destructive-action guardrail (SPEC §10): evaluated <b>before</b> an operation that introduces transparency (delete
/// selection to transparency, Instant Alpha delete, remove background) so that opaque containers (JPEG, BMP) prompt
/// Convert to PNG / Cancel before pixels change.
/// </summary>
public interface IAlphaGuardrail
{
    /// <summary>Evaluates a transparency-introducing operation on <paramref name="doc"/>.</summary>
    /// <param name="doc">The target document.</param>
    /// <param name="op">The category of the operation (only <see cref="CommandCategory.Raster"/> can alter alpha).</param>
    /// <returns>The decision.</returns>
    AlphaGuardrailDecision Evaluate(PreviewDocument doc, CommandCategory op);

    /// <summary>
    /// Evaluates an operation on <paramref name="doc"/>, stating explicitly whether it introduces transparency.
    /// Operations that keep every pixel opaque (rotate, flip, rectangular crop, resize) never require conversion.
    /// </summary>
    /// <param name="doc">The target document.</param>
    /// <param name="op">The category of the operation.</param>
    /// <param name="introducesTransparency">Whether the operation can produce non-opaque pixels (erase, masked crop).</param>
    /// <returns>The decision; <see cref="AlphaGuardrailDecision.NotRequired"/> when nothing becomes transparent.</returns>
    AlphaGuardrailDecision Evaluate(PreviewDocument doc, CommandCategory op, bool introducesTransparency)
        => introducesTransparency ? Evaluate(doc, op) : AlphaGuardrailDecision.NotRequired;
}

/// <summary>
/// Default guardrail: requires conversion when a <see cref="CommandCategory.Raster"/> operation targets an image whose
/// <see cref="ImageDocState.SourceFormatId"/> cannot store alpha according to the codec registry (or, without a
/// registry or for unknown formats, <see cref="WellKnownFormatIds.SupportsAlphaByDefault"/>). Unsaved images (no
/// source format) and non-image documents never require conversion.
/// </summary>
public sealed class AlphaGuardrail : IAlphaGuardrail
{
    private readonly IImageCodecRegistry? _codecRegistry;

    /// <summary>Initializes the guardrail.</summary>
    /// <param name="codecRegistry">The codec registry used to look up <see cref="ImageFormatDescriptor.SupportsAlpha"/>.</param>
    public AlphaGuardrail(IImageCodecRegistry? codecRegistry = null)
    {
        _codecRegistry = codecRegistry;
    }

    /// <inheritdoc />
    public AlphaGuardrailDecision Evaluate(PreviewDocument doc, CommandCategory op)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (op != CommandCategory.Raster || doc.Payload is not ImageDocState image || string.IsNullOrEmpty(image.SourceFormatId))
        {
            return AlphaGuardrailDecision.NotRequired;
        }

        var formatId = image.SourceFormatId;
        var descriptor = _codecRegistry?.Formats.FirstOrDefault(f => string.Equals(f.Id, formatId, StringComparison.Ordinal));
        var supportsAlpha = descriptor?.SupportsAlpha ?? WellKnownFormatIds.SupportsAlphaByDefault(formatId);
        if (supportsAlpha)
        {
            return AlphaGuardrailDecision.NotRequired;
        }

        var formatName = descriptor?.DisplayName ?? formatId.ToUpperInvariant();
        return AlphaGuardrailDecision.RequiresConversionToPng(
            $"{formatName} images cannot store transparency. Convert \"{doc.DisplayName}\" to PNG to continue, or cancel.");
    }
}
