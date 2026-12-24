using System.Text;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// Copies USD text (<c>.usda</c>) and replaces its asset paths (<c>@…@</c>: sublayers, references, payloads, textures, volumes).
/// Only asset path tokens change; strings, comments and everything else are copied byte for byte. The copy is streamed, so its
/// size does not matter for memory. It is not a validator: malformed text is passed through for OpenUSD to report.
/// </summary>
internal static class UsdaAssetPathRewriter
{
    /// <summary>The longest asset path that is replaced; anything longer is copied as it is.</summary>
    private const int MaxPathBytes = 32 * 1024;

    private const string FormatArguments = ":SDF_FORMAT_ARGS:";

    private static readonly UTF8Encoding s_utf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Returns a folder as a plain drive path without a trailing separator, or <see langword="null"/> when it is not on a drive
    /// letter: shares, pipes and other device paths are never used as a base for asset paths.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The folder (<c>C:\docs</c>), or <see langword="null"/>.</returns>
    public static string? NormalizeFolder(string? folder)
    {
        const string longPathPrefix = @"\\?\";
        if (string.IsNullOrWhiteSpace(folder) || folder.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        var text = folder.StartsWith(longPathPrefix, StringComparison.Ordinal) && HasDrive(folder.AsSpan(longPathPrefix.Length)) ? folder[longPathPrefix.Length..] : folder;
        if (!HasDrive(text))
        {
            return null;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        return HasDrive(full) ? full : null;
    }

    /// <summary>Resolves an asset path against a folder, without looking at the disk.</summary>
    /// <param name="assetPath">The authored asset path.</param>
    /// <param name="folder">A folder from <see cref="NormalizeFolder"/>.</param>
    /// <returns>
    /// The absolute path with forward slashes, or <see langword="null"/> to leave the path alone: it is empty, absolute, a URL or an
    /// identifier with a scheme, or it names a device.
    /// </returns>
    public static string? MakeAbsolute(string assetPath, string folder)
    {
        if (SplitRelative(assetPath) is not { } parts)
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(folder, parts.File));
        return HasDrive(full) ? full.Replace('\\', '/') + parts.Suffix : null; // "NUL" becomes \\.\NUL
    }

    /// <summary>
    /// Splits a relative asset path into the file and what follows it (a package member <c>[…]</c> or format arguments).
    /// </summary>
    /// <param name="assetPath">The authored asset path.</param>
    /// <returns>The parts, or <see langword="null"/> when the path is not a relative file path.</returns>
    public static (string File, string Suffix)? SplitRelative(string assetPath)
    {
        ArgumentNullException.ThrowIfNull(assetPath);
        var end = assetPath.IndexOf('[', StringComparison.Ordinal);
        var arguments = assetPath.IndexOf(FormatArguments, StringComparison.Ordinal);
        if (arguments >= 0 && (end < 0 || arguments < end))
        {
            end = arguments;
        }

        var file = end < 0 ? assetPath : assetPath[..end];
        return file.Length == 0 || file[0] is '/' or '\\' || file.Contains(':', StringComparison.Ordinal) || file.Any(char.IsControl)
            ? null
            : (file, assetPath[file.Length..]);
    }

    /// <summary>Copies USD text and replaces asset paths.</summary>
    /// <param name="source">The USD text (UTF-8).</param>
    /// <param name="target">Receives the copy.</param>
    /// <param name="map">Returns the new path of an asset path, or <see langword="null"/> to keep it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of replaced asset paths.</returns>
    public static int Rewrite(Stream source, Stream target, Func<string, string?> map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(map);
        var copy = new Copier(source, target, ct);
        var token = new List<byte>(256);
        var replaced = 0;
        while (copy.Peek(0) is var c && c >= 0)
        {
            switch (c)
            {
                case '"' or '\'':
                    CopyString(copy, (byte)c);
                    break;
                case '#':
                case '/' when copy.Peek(1) == '/':
                    while (copy.Peek(0) is not (-1 or '\n'))
                    {
                        copy.Advance();
                    }

                    break;
                case '/' when copy.Peek(1) == '*':
                    copy.Advance(2);
                    while (copy.Peek(0) >= 0 && !(copy.Peek(0) == '*' && copy.Peek(1) == '/'))
                    {
                        copy.Advance();
                    }

                    copy.Advance(2);
                    break;
                case '@':
                    replaced += CopyAssetPath(copy, token, map) ? 1 : 0;
                    break;
                default:
                    copy.Advance();
                    break;
            }
        }

        copy.Flush();
        return replaced;
    }

    private static void CopyString(Copier copy, byte quote)
    {
        var triple = copy.Peek(1) == quote && copy.Peek(2) == quote;
        copy.Advance(triple ? 3 : 1);
        while (copy.Peek(0) is var c && c >= 0)
        {
            if (c == '\\')
            {
                copy.Advance(2);
            }
            else if (c == quote && (!triple || (copy.Peek(1) == quote && copy.Peek(2) == quote)))
            {
                copy.Advance(triple ? 3 : 1);
                return;
            }
            else if (c == '\n' && !triple)
            {
                return; // not valid USD: a one-line string ends with its line
            }
            else
            {
                copy.Advance();
            }
        }
    }

    private static bool CopyAssetPath(Copier copy, List<byte> token, Func<string, string?> map)
    {
        var triple = copy.Peek(1) == '@' && copy.Peek(2) == '@';
        var delimiter = triple ? 3 : 1;
        token.Clear();
        copy.Hold(delimiter);
        while (true)
        {
            var c = copy.Peek(0);
            if (c < 0 || token.Count >= MaxPathBytes || (c is '\n' or '\r'))
            {
                copy.Release(); // not an asset path after all: copied as it was
                return false;
            }

            if (triple && c == '\\' && copy.Peek(1) == '@' && copy.Peek(2) == '@' && copy.Peek(3) == '@')
            {
                copy.Hold(4); // \@@@ stands for @@@
                token.AddRange("@@@"u8);
                continue;
            }

            if (c == '@' && (!triple || (copy.Peek(1) == '@' && copy.Peek(2) == '@' && copy.Peek(3) != '@')))
            {
                copy.Hold(delimiter);
                break;
            }

            token.Add((byte)c);
            copy.Hold(1);
        }

        string path;
        try
        {
            path = s_utf8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(token));
        }
        catch (DecoderFallbackException)
        {
            copy.Release();
            return false;
        }

        if (path.Length == 0 || map(path) is not { Length: > 0 } mapped || string.Equals(mapped, path, StringComparison.Ordinal))
        {
            copy.Release();
            return false;
        }

        copy.Discard();
        copy.Write(mapped.Contains('@', StringComparison.Ordinal)
            ? s_utf8.GetBytes($"@@@{mapped.Replace("@@@", @"\@@@", StringComparison.Ordinal)}@@@")
            : s_utf8.GetBytes($"@{mapped}@"));
        return true;
    }

    private static bool HasDrive(ReadOnlySpan<char> path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>A forward-only copy with a few bytes of lookahead; consumed bytes are written through or held back.</summary>
    private sealed class Copier(Stream source, Stream target, CancellationToken ct)
    {
        private const int BufferSize = 64 * 1024;

        private readonly byte[] _in = new byte[BufferSize];
        private readonly byte[] _out = new byte[BufferSize];
        private readonly List<byte> _held = [];
        private int _start;
        private int _end;
        private int _outCount;
        private bool _ended;

        /// <summary>Returns the byte <paramref name="offset"/> (0–3) places ahead, or -1 at the end.</summary>
        public int Peek(int offset)
        {
            if (_start + offset >= _end && !_ended)
            {
                Fill();
            }

            return _start + offset < _end ? _in[_start + offset] : -1;
        }

        /// <summary>Copies the next bytes.</summary>
        public void Advance(int count = 1)
        {
            for (; count > 0 && Peek(0) is var c && c >= 0; count--)
            {
                Put((byte)c);
                _start++;
            }
        }

        /// <summary>Consumes the next bytes without copying them yet.</summary>
        public void Hold(int count)
        {
            for (; count > 0 && Peek(0) is var c && c >= 0; count--)
            {
                _held.Add((byte)c);
                _start++;
            }
        }

        /// <summary>Copies the bytes held back.</summary>
        public void Release()
        {
            foreach (var b in _held)
            {
                Put(b);
            }

            _held.Clear();
        }

        /// <summary>Drops the bytes held back.</summary>
        public void Discard() => _held.Clear();

        /// <summary>Writes other bytes in place of discarded ones.</summary>
        public void Write(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                Put(b);
            }
        }

        /// <summary>Writes what is still buffered.</summary>
        public void Flush()
        {
            target.Write(_out, 0, _outCount);
            _outCount = 0;
        }

        private void Put(byte value)
        {
            if (_outCount == _out.Length)
            {
                Flush();
            }

            _out[_outCount++] = value;
        }

        private void Fill()
        {
            ct.ThrowIfCancellationRequested();
            _in.AsSpan(_start, _end - _start).CopyTo(_in);
            _end -= _start;
            _start = 0;
            while (_end < _in.Length)
            {
                var read = source.Read(_in, _end, _in.Length - _end);
                if (read == 0)
                {
                    _ended = true;
                    return;
                }

                _end += read;
            }
        }
    }
}
