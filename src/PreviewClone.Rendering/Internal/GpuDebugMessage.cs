using Vortice.Direct3D12.Debug;

namespace PreviewClone.Rendering.Internal;

/// <summary>A message captured from the D3D12 debug layer's info queue.</summary>
/// <param name="Severity">The severity.</param>
/// <param name="Id">The message identifier.</param>
/// <param name="Description">The message text.</param>
internal sealed record GpuDebugMessage(MessageSeverity Severity, MessageId Id, string Description)
{
    /// <summary>Gets a value indicating whether the message reports an API misuse (error or corruption).</summary>
    public bool IsError => Severity is MessageSeverity.Error or MessageSeverity.Corruption;
}
