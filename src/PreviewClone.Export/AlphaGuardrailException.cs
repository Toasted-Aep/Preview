using PreviewClone.Core.Abstractions.Imaging;

namespace PreviewClone.Export;

/// <summary>
/// Thrown when saving would silently discard transparency because the target format cannot store an alpha channel
/// (SPEC §5 alpha guardrail). The shell catches it and offers to convert the document to PNG instead.
/// </summary>
public sealed class AlphaGuardrailException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="AlphaGuardrailException"/> class.</summary>
    /// <param name="decision">The guardrail decision (must require a conversion).</param>
    /// <param name="formatId">The format that cannot store transparency.</param>
    public AlphaGuardrailException(AlphaGuardrailDecision decision, string formatId)
        : base((decision ?? throw new ArgumentNullException(nameof(decision))).Reason ?? "The format cannot store transparency.")
    {
        Decision = decision;
        FormatId = formatId;
    }

    /// <summary>Gets the guardrail decision (always <see cref="AlphaGuardrailOutcome.RequiresConversionToPng"/>).</summary>
    public AlphaGuardrailDecision Decision { get; }

    /// <summary>Gets the id of the format that cannot store transparency (a <see cref="WellKnownFormatIds"/> value).</summary>
    public string FormatId { get; }
}
