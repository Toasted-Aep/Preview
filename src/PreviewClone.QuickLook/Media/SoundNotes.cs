namespace PreviewClone.QuickLook.Media;

/// <summary>Takes title, artist, album and cover over into a shorter MP3 or FLAC file.</summary>
internal static class SoundNotes
{
    /// <summary>Copies the ID3 block at the start of an MP3 file.</summary>
    /// <param name="source">The original.</param>
    /// <param name="target">The new file.</param>
    public static void CopyMp3(string source, string target)
    {
        byte[] notes;
        using (var from = Open(source))
        {
            notes = ReadId3(from);
        }

        if (notes.Length == 0)
        {
            return;
        }

        Rewrite(target, to =>
        {
            var own = ReadId3(to).Length;
            return (notes, own);
        });
    }

    /// <summary>Copies the notes and pictures of a FLAC file.</summary>
    /// <param name="source">The original.</param>
    /// <param name="target">The new file.</param>
    public static void CopyFlac(string source, string target)
    {
        List<(int Type, byte[] Data)> notes;
        using (var from = Open(source))
        {
            notes = [.. ReadBlocks(from, out _).Where(b => b.Type is 4 or 6)]; // the comments and the pictures
        }

        if (notes.Count == 0)
        {
            return;
        }

        Rewrite(target, to =>
        {
            // The block about the sound comes first and belongs to the new file; so do its padding and its other blocks.
            var own = ReadBlocks(to, out var sound).Where(b => b.Type is not (4 or 6)).ToList();
            own.InsertRange(Math.Min(1, own.Count), notes);
            using var data = new MemoryStream();
            data.Write("fLaC"u8);
            for (var i = 0; i < own.Count; i++)
            {
                var length = own[i].Data.Length;
                data.Write([(byte)(own[i].Type | (i == own.Count - 1 ? 0x80 : 0)), (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
                data.Write(own[i].Data);
            }

            return (data.ToArray(), sound);
        });
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Writes a file again with another beginning.</summary>
    private static void Rewrite(string path, Func<Stream, (byte[] Beginning, long SkipOwn)> change)
    {
        var temporary = path + ".notes";
        try
        {
            using (var from = Open(path))
            using (var to = new FileStream(temporary, FileMode.Create, FileAccess.Write))
            {
                var (beginning, skip) = change(from);
                to.Write(beginning);
                from.Position = skip;
                from.CopyTo(to);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static byte[] ReadId3(Stream stream)
    {
        var header = new byte[10];
        stream.Position = 0;
        if (stream.ReadAtLeast(header, 10, throwOnEndOfStream: false) < 10 || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
        {
            return [];
        }

        var size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
        var data = new byte[size + 10 + ((header[5] & 0x10) != 0 ? 10 : 0)];
        stream.Position = 0;
        return data.Length <= stream.Length && stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false) == data.Length ? data : [];
    }

    private static List<(int Type, byte[] Data)> ReadBlocks(Stream stream, out long sound)
    {
        var blocks = new List<(int, byte[])>();
        var header = new byte[4];
        stream.Position = 0;
        sound = 0;
        if (stream.ReadAtLeast(header, 4, throwOnEndOfStream: false) < 4 || !header.AsSpan().SequenceEqual("fLaC"u8))
        {
            return blocks;
        }

        while (stream.ReadAtLeast(header, 4, throwOnEndOfStream: false) == 4)
        {
            var data = new byte[(header[1] << 16) | (header[2] << 8) | header[3]];
            stream.ReadExactly(data);
            blocks.Add((header[0] & 0x7F, data));
            if ((header[0] & 0x80) != 0)
            {
                break;
            }
        }

        sound = stream.Position;
        return blocks;
    }
}
