using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// Small files that are cheap to write and expensive to read carelessly: values that contain themselves, chains of objects
/// that need each other, streams that overlap, and data that grows a thousandfold when it is decoded.
/// </summary>
internal static class HostilePdfs
{
    public const string User = "open-pw";
    public const string Owner = "owner-pw";

    /// <summary>Encrypts the secret fixture and changes its encryption dictionary (or other objects) in an update section.</summary>
    /// <param name="profile">The handler variant.</param>
    /// <param name="change">Receives the update, the encryption dictionary and the first free object number.</param>
    /// <param name="trailer">Changes the trailer of the update section.</param>
    public static byte[] WithEncryption(EncryptionProfile profile, Action<PdfIncrementalUpdate, PdfDictionary, int> change, Func<string, string>? trailer = null)
    {
        var reader = PdfFileReader.Open(EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), profile, User, Owner));
        var number = ((PdfReference)reader.Trailer["Encrypt"]!).Number;
        var update = new PdfIncrementalUpdate(reader);
        var dictionary = (PdfDictionary)reader.GetObject(number)!;
        change(update, dictionary, (int)((PdfNumber)reader.Trailer["Size"]!).AsLong);
        update.Replace(number, dictionary);
        var bytes = update.Build();
        if (trailer is null)
        {
            return bytes;
        }

        var text = Encoding.Latin1.GetString(bytes);
        var at = text.LastIndexOf("trailer", StringComparison.Ordinal);
        return Encoding.Latin1.GetBytes(text[..at] + trailer(text[at..]));
    }

    /// <summary>The reported file: one more key in <c>/Encrypt</c> that points to an array of references to itself.</summary>
    public static byte[] EncryptionThatContainsItself(EncryptionProfile profile, int fan = 3)
        => WithEncryption(profile, (update, encrypt, free) =>
        {
            update.Replace(free, new PdfArray(Enumerable.Range(0, fan).Select(_ => (PdfObject)new PdfReference(free, 0)).ToList()));
            encrypt["Extra"] = new PdfReference(free, 0);
        });

    /// <summary>A plain file made of object bodies; object 1 is the catalog, object 2 the page tree and object 3 the only page.</summary>
    /// <param name="page">More entries of the page dictionary.</param>
    /// <param name="catalog">More entries of the catalog.</param>
    /// <param name="objects">The bodies of the objects from number 4 on (Latin-1).</param>
    public static byte[] Plain(string page, string catalog, IEnumerable<string> objects)
    {
        var b = new PdfByteBuilder();
        b.Add($"<< /Type /Catalog /Pages 2 0 R {catalog} >>");
        b.Add("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] {page} >>");
        foreach (var body in objects)
        {
            b.Add(body);
        }

        return b.Build(1);
    }

    /// <summary>Forms that each draw the next one ten times: 10^20 drawings of one small image.</summary>
    /// <param name="levels">The nesting depth.</param>
    public static byte[] NestedForms(int levels = 20)
    {
        var bodies = new List<string>
        {
            "<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 1 >>\nstream\nA\nendstream",
        };
        for (var i = 0; i < levels; i++)
        {
            var target = i == 0 ? 4 : 4 + i;
            const string Content = "/X Do /X Do /X Do /X Do /X Do /X Do /X Do /X Do /X Do /X Do";
            bodies.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 9 9] /Resources << /XObject << /X {target} 0 R >> >> /Length {Content.Length} >>\nstream\n{Content}\nendstream");
        }

        // The page draws an image of its own first, so the nested forms only matter for "is this image shared?".
        bodies.Add("<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 4 >>\nstream\nABCD\nendstream");
        bodies.Add(PdfByteBuilder.Stream($"/Own Do /Top Do"));
        var own = 4 + bodies.Count - 2;
        return Plain($"/Resources << /XObject << /Own {own} 0 R /Top {4 + levels} 0 R >> >> /Contents {own + 1} 0 R", string.Empty, bodies);
    }

    /// <summary>Compresses data several times in a row.</summary>
    public static byte[] Bomb(byte[] data, int layers)
    {
        for (var i = 0; i < layers; i++)
        {
            data = RedactionPdfs.Deflate(data);
        }

        return data;
    }
}
