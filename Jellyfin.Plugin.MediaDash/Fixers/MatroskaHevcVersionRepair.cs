using System;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.MediaDash.Fixers;

// Not a general Matroska validator. Refuse layouts we cannot prove safe to edit.
internal sealed class MatroskaHevcVersionRepair : IFfmpegRecoveryHandler
{
    private const ulong Ebml = 0x1a45dfa3;
    private const ulong DocType = 0x4282;
    private const ulong Segment = 0x18538067;
    private const ulong Tracks = 0x1654ae6b;
    private const ulong TrackEntry = 0xae;
    private const ulong CodecId = 0x86;
    private const ulong CodecPrivate = 0x63a2;
    private const ulong TrackType = 0x83;
    private const ulong Crc = 0xbf;
    private const int MaxPrivateBytes = 65536;

    public string Name => "Matroska HEVC configurationVersion";

    public bool MatchesFailure(string inputPath, string error) =>
        string.Equals(Path.GetExtension(inputPath), ".mkv", StringComparison.OrdinalIgnoreCase)
        && error.Contains("Could not write header", StringComparison.OrdinalIgnoreCase)
        && error.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase);

    public IFfmpegRecoveryPlan? Diagnose(Stream source) =>
        FindEdit(source) is long offset ? new VersionRepairPlan(this, offset) : null;

    internal long? FindEdit(Stream source)
    {
        try
        {
            var count = 0;
            var length = source.Length;
            source.Position = 0;
            var header = ElementWithBudget(source, length, ref count);
            var docType = header.Id == Ebml ? FindUnique(source, header, DocType, ref count) : null;
            if (docType is null || !ElementEquals(source, docType.Value, "matroska"u8))
            {
                return null;
            }

            // Require EBML header first, then one segment (sized or streaming).
            source.Position = header.End;
            var segment = ElementWithBudget(source, length, ref count, allowUnknownSegment: true);
            if (segment.Id != Segment || segment.End != length)
            {
                return null;
            }

            var tracks = FindUnique(source, segment, Tracks, ref count);
            if (tracks is null)
            {
                return null;
            }

            source.Position = tracks.Value.Start;
            long? position = null;
            var hevcCount = 0;
            while (source.Position < tracks.Value.End)
            {
                var track = ElementWithBudget(source, tracks.Value.End, ref count);
                if (track.Id == Crc)
                {
                    return null;
                }

                if (track.Id == TrackEntry)
                {
                    var codec = FindUnique(source, track, CodecId, ref count);
                    var type = FindUnique(source, track, TrackType, ref count);
                    if (codec is null || type is null)
                    {
                        return null;
                    }

                    if (ElementEquals(source, codec.Value, "V_MPEGH/ISO/HEVC"u8))
                    {
                        if (++hevcCount != 1 || type.Value.End - type.Value.Start != 1)
                        {
                            return null;
                        }

                        source.Position = type.Value.Start;
                        if (source.ReadByte() != 1)
                        {
                            return null;
                        }

                        var data = FindUnique(source, track, CodecPrivate, ref count);
                        if (data is not null && IsRepairableRecord(source, data.Value))
                        {
                            position = data.Value.Start;
                        }
                    }
                }

                source.Position = track.End;
            }

            return position;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    internal bool TryRepair(Stream copy, long editOffset)
    {
        if (FindEdit(copy) != editOffset)
        {
            return false;
        }

        copy.Position = editOffset;
        copy.WriteByte(1);
        return true;
    }

    private static Element? FindUnique(Stream file, Element parent, ulong id, ref int count)
    {
        Element? match = null;
        file.Position = parent.Start;
        while (file.Position < parent.End)
        {
            var child = ElementWithBudget(file, parent.End, ref count);
            if (child.Id == Crc)
            {
                throw new InvalidDataException("An ancestor checksum would be invalidated.");
            }

            if (child.Id == id)
            {
                if (match is not null)
                {
                    throw new InvalidDataException("Duplicate required Matroska element.");
                }

                match = child;
            }

            file.Position = child.End;
        }

        return match;
    }

    private static bool ElementEquals(Stream file, Element codec, ReadOnlySpan<byte> expected)
    {
        if (codec.End - codec.Start != expected.Length)
        {
            return false;
        }

        file.Position = codec.Start;
        Span<byte> bytes = stackalloc byte[expected.Length];
        file.ReadExactly(bytes);
        return bytes.SequenceEqual(expected);
    }

    private static bool IsRepairableRecord(Stream file, Element data)
    {
        var length = data.End - data.Start;
        if (length is < 23 or > MaxPrivateBytes)
        {
            return false;
        }

        var bytes = new byte[(int)length];
        file.Position = data.Start;
        file.ReadExactly(bytes);
        if (bytes[0] != 0 || (bytes[13] & 0xf0) != 0xf0 || (bytes[15] & 0xfc) != 0xfc
            || (bytes[16] & 0xfc) != 0xfc || (bytes[17] & 0xf8) != 0xf8 || (bytes[18] & 0xf8) != 0xf8
            || (bytes[21] & 3) == 2)
        {
            return false;
        }

        var seen = new HashSet<int>();
        var index = 23;
        for (var a = 0; a < bytes[22]; a++)
        {
            if (bytes.Length - index < 3)
            {
                return false;
            }

            var array = bytes[index++];
            var type = array & 0x3f;
            var nalCount = (bytes[index] << 8) | bytes[index + 1];
            index += 2;
            if ((array & 0x40) != 0 || !seen.Add(type) || type is not (32 or 33 or 34 or 39 or 40) || nalCount == 0)
            {
                return false;
            }

            for (var n = 0; n < nalCount; n++)
            {
                if (bytes.Length - index < 2)
                {
                    return false;
                }

                var nalLength = (bytes[index] << 8) | bytes[index + 1];
                index += 2;
                if (nalLength < 3 || bytes.Length - index < nalLength || (bytes[index] & 0x80) != 0
                    || ((bytes[index] >> 1) & 0x3f) != type || (bytes[index + 1] & 7) == 0)
                {
                    return false;
                }

                index += nalLength;
            }
        }

        return index == bytes.Length && seen.Contains(32) && seen.Contains(33) && seen.Contains(34);
    }

    private static Element ElementWithBudget(Stream file, long limit, ref int count, bool allowUnknownSegment = false)
    {
        if (++count > 16384)
        {
            throw new InvalidDataException("Matroska metadata inspection budget exceeded.");
        }

        return ReadElement(file, limit, allowUnknownSegment);
    }

    private static Element ReadElement(Stream file, long limit, bool allowUnknownSegment = false)
    {
        var (id, _) = ReadVint(file, limit, isId: true);
        var (size, unknown) = ReadVint(file, limit, isId: false);
        if (unknown)
        {
            if (allowUnknownSegment && id == Segment)
            {
                return new Element(id, file.Position, limit);
            }

            throw new InvalidDataException("Unknown child size.");
        }

        if (size > (ulong)(limit - file.Position))
        {
            throw new InvalidDataException("Matroska element exceeds its bounds.");
        }

        return new Element(id, file.Position, file.Position + (long)size);
    }

    private static (ulong Value, bool Unknown) ReadVint(Stream file, long limit, bool isId)
    {
        var first = file.Position < limit ? file.ReadByte() : -1;
        if (first <= 0)
        {
            throw new InvalidDataException("Invalid Matroska variable-length value.");
        }

        var marker = 128;
        var count = 1;
        while ((first & marker) == 0)
        {
            marker >>= 1;
            count++;
        }

        if ((isId && count > 4) || limit - file.Position < count - 1)
        {
            throw new InvalidDataException("Truncated Matroska variable-length value.");
        }

        var value = (ulong)(isId ? first : first & (marker - 1));
        for (var i = 1; i < count; i++)
        {
            var next = file.ReadByte();
            if (next < 0)
            {
                throw new EndOfStreamException();
            }

            value = (value << 8) | (uint)next;
        }

        return (value, !isId && value == (1UL << (7 * count)) - 1);
    }

    private readonly record struct Element(ulong Id, long Start, long End);

    private sealed record VersionRepairPlan(MatroskaHevcVersionRepair Handler, long Offset) : IFfmpegRecoveryPlan
    {
        public string Finding => FormattableString.Invariant($"configurationVersion 0 at byte {Offset}; expected 1");

        public bool TryApply(Stream copy) => Handler.TryRepair(copy, Offset);
    }
}
