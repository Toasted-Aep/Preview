namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Decrypts an unlocked file into a plain one <em>in memory</em>: PDFium edits the plain copy (so none of its own
/// re-encryption is involved), and the check of a written file searches it. The result must never reach the disk or a log.
/// </summary>
internal static class PdfPlainCopy
{
    /// <summary>Writes every object of an unlocked file in clear text, keeping the object numbers.</summary>
    /// <param name="reader">An unlocked (or plain) file.</param>
    /// <param name="requireAllObjects">Whether an object that cannot be read is an error instead of being left out.</param>
    /// <param name="dropCryptFilters">
    /// Whether streams lose their own <c>/Crypt</c> filter: it only means something in the file it comes from.
    /// </param>
    /// <returns>The plain file bytes.</returns>
    /// <exception cref="InvalidOperationException">The file is encrypted and was not unlocked.</exception>
    /// <exception cref="InvalidDataException"><paramref name="requireAllObjects"/> is set and an object cannot be read.</exception>
    public static byte[] Create(PdfFileReader reader, bool requireAllObjects = false, bool dropCryptFilters = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (!reader.IsReadable)
        {
            throw new InvalidOperationException("The encrypted file was not unlocked.");
        }

        var writer = new PdfFileWriter(reader.HeaderVersion, r => (r.Number, 0), reader.Data.Length);
        foreach (var number in reader.ObjectNumbers)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (reader.IsEncryptionDictionary(number))
            {
                continue;
            }

            PdfObject? value = null;
            try
            {
                value = reader.GetObject(number);
            }
            catch (InvalidDataException) when (!requireAllObjects)
            {
                // Damaged beyond parsing: no reader shows it either.
            }

            if (value is null)
            {
                if (requireAllObjects)
                {
                    throw new InvalidDataException($"Object {number} could not be read.");
                }

                continue;
            }

            if (dropCryptFilters && value is PdfStream stream && PdfStandardSecurity.HasOwnCryptFilter(stream.Dictionary, reader.Resolve))
            {
                value = new PdfStream(PdfStandardSecurity.WithoutCryptFilter(stream.Dictionary, reader.Resolve), stream.RawData);
            }

            // Object streams were expanded into their objects, and the cross-reference data is written anew.
            if (!PdfFileReader.IsContainer(value))
            {
                writer.WriteObject(number, 0, value);
            }
        }

        var trailer = new PdfDictionary();
        foreach (var key in new[] { "Root", "Info", "ID" })
        {
            trailer[key] = reader.Trailer[key];
        }

        return writer.Finish(trailer);
    }

    /// <summary>
    /// The way back: writes a plain file that was made from an encrypted document with that document's protection. Nothing is
    /// removed or scrubbed (<see cref="PdfSanitizer"/> does that and protects its output itself).
    /// </summary>
    /// <param name="plain">The plain file bytes.</param>
    /// <param name="protection">The protection of the document it was made from.</param>
    /// <param name="headerVersion">The header version of that document.</param>
    /// <param name="budget">The budget the plain file is read with, or <see langword="null"/> for one of its own.</param>
    /// <returns>The encrypted file bytes.</returns>
    /// <exception cref="InvalidDataException">The input is not a readable plain PDF file.</exception>
    public static byte[] Protect(byte[] plain, PdfProtection protection, string headerVersion, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(protection);
        var reader = PdfFileReader.OpenAsStored(plain, budget);
        if (reader.IsEncrypted)
        {
            throw new InvalidDataException("The PDF is encrypted already.");
        }

        var writer = new PdfFileWriter(headerVersion, r => (r.Number, 0), plain.Length, protection);
        var metadata = reader.GetCatalog()?["Metadata"] is PdfReference reference ? reference.Number : 0;
        foreach (var number in reader.ObjectNumbers)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (reader.GetObject(number) is { } value && !PdfFileReader.IsContainer(value))
            {
                writer.WriteObject(number, 0, value, isDocumentMetadata: number == metadata, reader.Resolve);
            }
        }

        return writer.Finish(new PdfDictionary { ["Root"] = reader.Trailer["Root"], ["Info"] = reader.Trailer["Info"] });
    }
}
