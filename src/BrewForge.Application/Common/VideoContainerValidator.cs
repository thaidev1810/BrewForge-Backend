using System.Buffers.Binary;
using BrewForge.Domain.Common;

namespace BrewForge.Application.Common;

/// <summary>Checks complete container boundaries/tracks/payload with bounded reads, not codec decoding.</summary>
internal static class VideoContainerValidator
{
    public static void Validate(Stream content, string extension)
    {
        if (!content.CanSeek) throw Invalid();
        content.Position = 0;
        try
        {
            if (extension == ".webm") WebM(content);
            else IsoMedia(content);
        }
        catch (EndOfStreamException) { throw Invalid(); }
        catch (OverflowException) { throw Invalid(); }
    }

    private static void IsoMedia(Stream content)
    {
        var videoTrack = false; var mediaBytes = false;
        void Boxes(long end, int depth, bool inMovie)
        {
            if (depth > 8) throw Invalid();
            Span<byte> header = stackalloc byte[8];
            Span<byte> handler = stackalloc byte[12];
            while (content.Position < end)
            {
                var start = content.Position;
                if (end - start < 8) throw Invalid();
                content.ReadExactly(header);
                var size = (long)BinaryPrimitives.ReadUInt32BigEndian(header);
                var type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
                var headerSize = 8;
                if (size == 1)
                {
                    content.ReadExactly(header); var extended = BinaryPrimitives.ReadUInt64BigEndian(header);
                    if (extended > long.MaxValue) throw Invalid();
                    size = (long)extended; headerSize = 16;
                }
                if (size == 0) size = end - start;
                if (size < headerSize || size > end - start) throw Invalid();
                var boxEnd = checked(start + size);
                if (type == 0x6d646174 && size > headerSize) mediaBytes = true; // mdat
                if (type == 0x68646c72 && inMovie) // hdlr: fullbox flags, predefined, handler type
                {
                    if (boxEnd - content.Position < 12) throw Invalid();
                    content.ReadExactly(handler);
                    if (handler[8..].SequenceEqual("vide"u8)) videoTrack = true;
                }
                if (type is 0x6d6f6f76 or 0x7472616b or 0x6d646961) // moov/trak/mdia
                    Boxes(boxEnd, depth + 1, inMovie || type == 0x6d6f6f76);
                content.Position = boxEnd;
            }
        }
        Boxes(content.Length, 0, false);
        if (!videoTrack || !mediaBytes) throw Invalid();
    }

    private static void WebM(Stream content)
    {
        var videoTrack = false; var mediaBlock = false;
        (ulong Value, bool Unknown) Integer(bool id)
        {
            var first = content.ReadByte(); if (first <= 0) throw Invalid();
            var width = 1; var mask = 0x80;
            while ((first & mask) == 0) { width++; mask >>= 1; }
            if (width > (id ? 4 : 8)) throw Invalid();
            ulong value = (ulong)(id ? first : first & (mask - 1));
            for (var i = 1; i < width; i++)
            {
                var next = content.ReadByte(); if (next < 0) throw Invalid();
                value = (value << 8) | (byte)next;
            }
            return (value, !id && value == ((1UL << (7 * width)) - 1));
        }
        void Elements(long end, int depth, bool unknownCluster = false)
        {
            if (depth > 8) throw Invalid();
            while (content.Position < end)
            {
                var start = content.Position;
                var id = Integer(true).Value;
                // A streaming Cluster with unknown size ends at the next Segment-level element.
                if (unknownCluster && id is 0x1f43b675 or 0x1c53bb6b or 0x114d9b74 or 0x1549a966 or 0x1654ae6b or 0x1941a469 or 0x1043a770 or 0x1254c367)
                {
                    content.Position = start;
                    return;
                }
                var size = Integer(false);
                if (content.Position > end || size.Unknown && id is not (0x18538067 or 0x1f43b675)) throw Invalid();
                if (!size.Unknown && size.Value > (ulong)(end - content.Position)) throw Invalid();
                var nodeEnd = size.Unknown ? end : content.Position + (long)size.Value;
                if (id == 0x83 && size.Value == 1 && content.ReadByte() == 1) videoTrack = true;
                if (id is 0xa3 or 0xa1 && nodeEnd - content.Position > 4) mediaBlock = true;
                if (id is 0x18538067 or 0x1654ae6b or 0xae or 0x1f43b675 or 0xa0) Elements(nodeEnd, depth + 1, size.Unknown && id == 0x1f43b675);
                if (!size.Unknown || id != 0x1f43b675) content.Position = nodeEnd;
            }
        }
        Elements(content.Length, 0);
        if (!videoTrack || !mediaBlock) throw Invalid();
    }

    private static DomainException Invalid() => DomainException.Validation(
        "The recording container is incomplete or has no video track and media payload.", new ErrorDetail("file", "must contain a complete video container"));
}
