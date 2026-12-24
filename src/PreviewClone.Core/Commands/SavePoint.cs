namespace PreviewClone.Core.Commands;

/// <summary>
/// An opaque token identifying one state of a <see cref="UnifiedCommandStack"/> (see
/// <see cref="UnifiedCommandStack.GetCurrentSavePoint"/> and <see cref="UnifiedCommandStack.MarkSaved(SavePoint)"/>).
/// </summary>
/// <param name="Serial">The internal state serial.</param>
public readonly record struct SavePoint(long Serial);
