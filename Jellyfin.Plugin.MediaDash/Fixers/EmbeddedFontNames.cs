using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Jellyfin.Plugin.MediaDash.Fixers;

internal static class EmbeddedFontNames
{
    private const int MaxEncodedChars = 8 * 1024 * 1024;
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);

    internal static bool TryRead(IReadOnlyList<string> lines, out HashSet<string> names)
    {
        names = new(StringComparer.OrdinalIgnoreCase);
        var length = 0;
        foreach (var line in lines)
        {
            if (line.Length > MaxEncodedChars - length)
            {
                return false;
            }

            length += line.Length;
        }

        if (length < 16 || length % 4 == 1)
        {
            return false;
        }

        // ASS attaches fonts with six bits per character, in the range 33..96.
        var data = new byte[length * 3 / 4];
        var accumulator = 0;
        var bits = 0;
        var written = 0;
        foreach (var line in lines)
        {
            foreach (var c in line)
            {
                if (c is < '!' or > '`')
                {
                    return false;
                }

                accumulator = (accumulator << 6) | (c - 33);
                bits += 6;
                if (bits >= 8)
                {
                    bits -= 8;
                    data[written++] = (byte)(accumulator >> bits);
                }
            }
        }

        // Single-face TrueType/OpenType only. Unrecognized formats (including font collections)
        // are deliberately left intact rather than guessed from the attachment filename.
        var header = U32(data, 0);
        var tableCount = U16(data, 4);
        if (header is not (0x00010000 or 0x4F54544F) || tableCount is 0 or > 128
            || 12 + (tableCount * 16) > data.Length)
        {
            return false;
        }

        var found = false;
        var hasFamily = false;
        for (var i = 0; i < tableCount; i++)
        {
            var at = 12 + (i * 16);
            if (U32(data, at) != 0x6E616D65) // name
            {
                continue;
            }

            var offset = U32(data, at + 8);
            var size = U32(data, at + 12);
            if (found || offset < 12 + (tableCount * 16) || offset > data.Length || size > data.Length - offset || size < 6)
            {
                return false;
            }

            found = true;
            var table = data.AsSpan((int)offset, (int)size);
            var format = U16(table, 0);
            var count = U16(table, 2);
            var storage = U16(table, 4);
            if (format > 1 || count is 0 or > 4096 || storage < 6 + (12 * count) || storage > table.Length)
            {
                return false;
            }

            for (var j = 0; j < count; j++)
            {
                var rec = 6 + (12 * j);
                var id = U16(table, rec + 6);
                if (id is not (1 or 4 or 6 or 16 or 18 or 21))
                {
                    continue;
                }

                var platform = U16(table, rec);
                var encoding = U16(table, rec + 2);
                var len = U16(table, rec + 8);
                var start = storage + U16(table, rec + 10);
                if (len is 0 or > 2048 || start > table.Length || len > table.Length - start)
                {
                    return false;
                }

                var bytes = table.Slice(start, len);
                string value;
                try
                {
                    if (platform == 0 || (platform == 3 && encoding is 1 or 10))
                    {
                        value = Utf16Be.GetString(bytes).Trim();
                    }
                    else if (platform == 1 && encoding == 0 && IsPrintableAscii(bytes))
                    {
                        value = Encoding.ASCII.GetString(bytes).Trim();
                    }
                    else
                    {
                        return false;
                    }
                }
                catch (DecoderFallbackException)
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(value) || value.Contains('\0', StringComparison.Ordinal))
                {
                    return false;
                }

                names.Add(value);
                hasFamily |= id is 1 or 16;
            }
        }

        return found && hasFamily;
    }

    private static bool IsPrintableAscii(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b is < 32 or > 126)
            {
                return false;
            }
        }

        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
}
