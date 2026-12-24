namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Limits how much work one operation may put into a file, and carries the token that cancels it. A small file can ask for an
/// almost endless amount of work (values that contain themselves, streams that overlap, forms that draw each other, data that
/// inflates a thousandfold), and part of it is read on the one PDFium thread, where it would block every open document.
/// </summary>
/// <remarks>
/// The unit is about one token of PDF syntax or 16 bytes of data, i.e. some tens of nanoseconds. The limits grow with the
/// file, so a large document is never refused, whatever it holds.
/// </remarks>
internal sealed class PdfWorkBudget
{
    private const int UnitsPerPoll = 4096;

    private long _left;
    private long _sincePoll;

    /// <summary>Initializes a budget.</summary>
    /// <param name="units">The units it holds.</param>
    /// <param name="cancellation">The token that stops the work early.</param>
    public PdfWorkBudget(long units, CancellationToken cancellation = default)
    {
        _left = units;
        Cancellation = cancellation;
    }

    /// <summary>
    /// Gets or sets the token that stops the work early. A reader that outlives an operation gets the token of the next one.
    /// </summary>
    public CancellationToken Cancellation { get; set; }

    /// <summary>Creates the budget for loading the objects of a file, each of which is read once.</summary>
    /// <param name="length">The file length.</param>
    /// <param name="cancellation">The token that stops the work early.</param>
    /// <returns>The budget (half a second for a small file).</returns>
    public static PdfWorkBudget ForObjects(long length, CancellationToken cancellation = default) => new((16L << 20) + (16 * length), cancellation);

    /// <summary>Creates the budget for one walk over the content of pages.</summary>
    /// <param name="length">The file length.</param>
    /// <param name="cancellation">The token that stops the work early.</param>
    /// <returns>The budget.</returns>
    public static PdfWorkBudget ForContent(long length, CancellationToken cancellation = default) => new((64L << 20) + (16 * length), cancellation);

    /// <summary>Creates the budget for searching all data of a file, decoded.</summary>
    /// <param name="length">The file length.</param>
    /// <param name="cancellation">The token that stops the work early.</param>
    /// <returns>The budget.</returns>
    public static PdfWorkBudget ForSearch(long length, CancellationToken cancellation = default) => new((256L << 20) + (64 * length), cancellation);

    /// <summary>Takes units out of the budget.</summary>
    /// <param name="units">The units.</param>
    /// <exception cref="NotSupportedException">The budget is used up.</exception>
    /// <exception cref="OperationCanceledException">The work was cancelled.</exception>
    public void Spend(long units = 1)
    {
        _left -= units;
        _sincePoll += units;
        if (_left < 0)
        {
            _left = 0;
            throw new NotSupportedException("This PDF refers to its own content so often that it cannot be processed safely.");
        }

        if (_sincePoll >= UnitsPerPoll)
        {
            _sincePoll = 0;
            Cancellation.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Takes the work of reading or copying data out of the budget.</summary>
    /// <param name="count">The number of bytes.</param>
    /// <exception cref="NotSupportedException">The budget is used up.</exception>
    /// <exception cref="OperationCanceledException">The work was cancelled.</exception>
    public void SpendBytes(long count) => Spend(1 + (count >> 4));
}
