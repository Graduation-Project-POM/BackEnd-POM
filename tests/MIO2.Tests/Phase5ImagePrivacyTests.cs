using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MIO.Infrastructure.Media;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Synthetic images carrying identifying metadata (OD-79a). Every metadata block contains
/// <see cref="Secret"/> so that its absence from the sanitized output proves removal; no real
/// photograph or personal data is used.
/// </summary>
public static class MetadataImages
{
    public const string Secret = "PMO-SECRET-METADATA";
    public static readonly byte[] SecretBytes = Encoding.ASCII.GetBytes(Secret);

    public static bool Contains(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().IndexOf(needle) >= 0;
    public static bool Contains(byte[] haystack, string needle) => Contains(haystack, Encoding.ASCII.GetBytes(needle));

    public static int Count(byte[] haystack, string needle)
    {
        var n = Encoding.ASCII.GetBytes(needle);
        int count = 0, at = 0;
        while (true)
        {
            var i = haystack.AsSpan(at).IndexOf(n);
            if (i < 0) return count;
            count++;
            at += i + n.Length;
        }
    }

    // ── TIFF / EXIF ─────────────────────────────────────────────────────────

    /// <summary>
    /// A realistic EXIF TIFF structure: IFD0 with Make (device), optional Orientation, a GPS IFD
    /// pointer; a GPS IFD; IFD1 with an embedded thumbnail. Every text contains the secret.
    /// </summary>
    public static byte[] Tiff(int? orientation, bool little = false, ushort orientationType = 3,
        uint orientationCount = 1, int? duplicateOrientation = null)
    {
        var make = Encoding.ASCII.GetBytes("Camera " + Secret + " device\0");
        var thumb = Encoding.ASCII.GetBytes("THUMBNAIL " + Secret);
        var entries = new List<(ushort Tag, ushort Type, uint Count, Func<uint, uint>? Value)>();
        var n0 = 2 + (orientation != null ? 1 : 0) + (duplicateOrientation != null ? 1 : 0);
        uint ifd0 = 8, gps = ifd0 + 2 + 12u * (uint)n0 + 4, ifd1 = gps + 18, data = ifd1 + 30;
        var t = new byte[data + make.Length + thumb.Length];
        void W16(uint at, int v) { if (little) BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan((int)at), (ushort)v); else BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan((int)at), (ushort)v); }
        void W32(uint at, uint v) { if (little) BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan((int)at), v); else BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan((int)at), v); }
        t[0] = t[1] = (byte)(little ? 'I' : 'M');
        W16(2, 42);
        W32(4, ifd0);
        W16(ifd0, n0);
        var e = ifd0 + 2;
        void Entry(ushort tag, ushort type, uint count, uint value, bool shortInline = false)
        {
            W16(e, tag); W16(e + 2, type); W32(e + 4, count);
            if (shortInline) W16(e + 8, (int)value); else W32(e + 8, value);
            e += 12;
        }
        Entry(0x010F, 2, (uint)make.Length, data);                                   // Make → data area
        if (orientation != null) Entry(0x0112, orientationType, orientationCount, (uint)orientation, shortInline: orientationType == 3);
        if (duplicateOrientation != null) Entry(0x0112, 3, 1, (uint)duplicateOrientation, shortInline: true);
        Entry(0x8825, 4, 1, gps);                                                    // GPS IFD pointer
        W32(e, ifd1);                                                                // next IFD = IFD1
        W16(gps, 1);                                                                 // GPS IFD: GPSLatitudeRef "N"
        W16(gps + 2, 0x0001); W16(gps + 4, 2); W32(gps + 6, 2); t[gps + 10] = (byte)'N';
        W16(ifd1, 2);                                                                // IFD1: thumbnail offset and length
        W16(ifd1 + 2, 0x0201); W16(ifd1 + 4, 4); W32(ifd1 + 6, 1); W32(ifd1 + 10, data + (uint)make.Length);
        W16(ifd1 + 14, 0x0202); W16(ifd1 + 16, 4); W32(ifd1 + 18, 1); W32(ifd1 + 22, (uint)thumb.Length);
        make.CopyTo(t, data);
        thumb.CopyTo(t, data + make.Length);
        return t;
    }

    // ── JPEG ────────────────────────────────────────────────────────────────

    public static byte[] Segment(byte marker, byte[] payload)
    {
        var len = payload.Length + 2;
        return [0xFF, marker, (byte)(len >> 8), (byte)len, .. payload];
    }

    public static byte[] ExifSegment(byte[] tiff) => Segment(0xE1, [.. "Exif\0\0"u8, .. tiff]);
    public static readonly byte[] JfifPlain = Segment(0xE0, [.. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 0, 0]);
    public static readonly byte[] JfifWithThumbnail = Segment(0xE0, [.. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 7, 1, .. "THUMBNAIL-PIXELS-XYZW"u8]);
    public static readonly byte[] Jfxx = Segment(0xE0, [.. "JFXX\0"u8, 0x13, .. SecretBytes]);
    /// <summary>
    /// P5-Fix: a well-formed XMP packet (XMP is parsed now, so the fixtures must be real XML; the
    /// earlier fixtures were raw bytes). It carries the secret as a creator and, optionally,
    /// tiff:Orientation as an attribute.
    /// </summary>
    public static byte[] XmpPacket(int? orientation = null) => Encoding.UTF8.GetBytes(
        "<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?><x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\"" +
        " xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"" +
        (orientation is int o ? $" tiff:Orientation=\"{o}\"" : "") +
        $" tiff:Make=\"Camera {Secret}\"><dc:creator><rdf:Seq><rdf:li>{Secret}</rdf:li></rdf:Seq></dc:creator>" +
        "</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>");

    public static byte[] XmpSegment(int? orientation) => Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. XmpPacket(orientation)]);

    /// <summary>One extended-XMP segment carrying a whole packet (GUID, full length, offset 0).</summary>
    public static byte[] ExtendedXmpSegment(byte[] packet, string guid = "0123456789ABCDEF0123456789ABCDEF", uint? fullLength = null, uint offset = 0, int? take = null)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, fullLength ?? (uint)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), offset);
        var chunk = packet.Skip((int)offset).Take(take ?? packet.Length).ToArray();
        return Segment(0xE1, [.. "http://ns.adobe.com/xmp/extension/\0"u8, .. Encoding.ASCII.GetBytes(guid), .. header, .. chunk]);
    }

    public static readonly byte[] Xmp = XmpSegment(6);
    public static readonly byte[] ExtendedXmp = ExtendedXmpSegment(XmpPacket());
    public static readonly byte[] Iptc = Segment(0xED, [.. "Photoshop 3.0\0"u8, .. "8BIM"u8, 0x04, 0x04, .. SecretBytes]);
    public static readonly byte[] Comment = Segment(0xFE, SecretBytes);
    public static readonly byte[] Mpf = Segment(0xE2, [.. "MPF\0"u8, .. SecretBytes]);
    public static readonly byte[] Ducky = Segment(0xEC, [.. "Ducky"u8, .. SecretBytes]);
    public static readonly byte[] IccProfile = Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, .. "ICC-PROFILE-DATA-KEPT"u8]);
    public static readonly byte[] AdobeWithTrailer = Segment(0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1, .. SecretBytes]);
    public static readonly byte[] AdobeCanonical = Segment(0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1]);
    public static readonly byte[] Dqt = Segment(0xDB, [0x00, .. Enumerable.Range(1, 64).Select(i => (byte)i)]);
    public static readonly byte[] Sof = [0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x02, 0x00, 0x02, 0x01, 0x01, 0x11, 0x00];
    /// <summary>SOS header followed by entropy-coded data containing stuffed bytes and a restart marker.</summary>
    public static readonly byte[] ScanAndData = [0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD0, 0x78, 0x9A];

    public static byte[] Jpeg(params byte[][] metadata) =>
        [0xFF, 0xD8, .. metadata.SelectMany(m => m), .. Dqt, .. Sof, .. ScanAndData, 0xFF, 0xD9];

    /// <summary>The orientation recorded in a sanitized JPEG (1 when it has no EXIF block).</summary>
    public static int JpegOrientation(byte[] jpeg)
    {
        var at = jpeg.AsSpan().IndexOf("Exif\0\0"u8);
        return at < 0 ? 1 : ImageSanitizer.ReadOrientation(jpeg.AsSpan(at + 6));
    }

    // ── PNG ─────────────────────────────────────────────────────────────────

    public static byte[] PngChunk(string type, byte[] body)
    {
        var typeAndBody = Encoding.ASCII.GetBytes(type).Concat(body).ToArray();
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        typeAndBody.CopyTo(chunk, 4);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + body.Length), Crc(typeAndBody));
        return chunk;
    }

    public static uint Crc(byte[] bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFFu;
    }

    public static byte[] Zlib(byte[] raw)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return compressed.ToArray();
    }

    public static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    public static byte[] Ihdr(int colourType = 2)
    {
        var b = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(b, 2);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), 2);
        b[8] = 8; b[9] = (byte)colourType;
        return PngChunk("IHDR", b);
    }
    public static readonly byte[] PngIccp = PngChunk("iCCP", [.. "ICC profile\0"u8, 0, .. Zlib("ICC-PROFILE-DATA-KEPT"u8.ToArray())]);
    public static readonly byte[] PngGama = PngChunk("gAMA", [0, 0, 0xB1, 0x8F]);
    public static readonly byte[] PngTrns = PngChunk("tRNS", [0, 1, 0, 2, 0, 3]);       // transparent colour (RGB)
    public static readonly byte[] PngIdat = PngChunk("IDAT", Zlib(new byte[2 * (1 + 2 * 3)]));
    public static readonly byte[] PngIend = PngChunk("IEND", []);

    public static IEnumerable<(string Type, byte[] Bytes)> PngChunks(byte[] png)
    {
        var pos = 8;
        while (pos < png.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            yield return (type, png[pos..(pos + 12 + length)]);
            pos += 12 + length;
        }
    }

    // ── GIF ─────────────────────────────────────────────────────────────────

    public static readonly byte[] GifHeader = [.. "GIF89a"u8, 2, 0, 2, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255];
    public static byte[] GifControl(int delay, byte packed = 0x04, byte transparent = 0) =>
        [0x21, 0xF9, 0x04, packed, (byte)delay, (byte)(delay >> 8), transparent, 0x00];
    public static byte[] GifFrame(byte firstPixelCode) =>
        [0x2C, 0, 0, 0, 0, 2, 0, 2, 0, 0x00, 0x02, 0x02, firstPixelCode, 0x01, 0x00];
    public static byte[] GifLoop(int count, string id = "NETSCAPE2.0", bool withBuffering = false) =>
        [0x21, 0xFF, 0x0B, .. Encoding.ASCII.GetBytes(id), 0x03, 0x01, (byte)count, (byte)(count >> 8),
         .. (withBuffering ? new byte[] { 0x05, 0x02, 0x10, 0x00, 0x00, 0x00 } : []), 0x00];
    public static byte[] GifComment() => [0x21, 0xFE, (byte)SecretBytes.Length, .. SecretBytes, 0x00];
    /// <summary>GIF XMP as written by XMP tools: raw packet, 257-byte magic trailer, terminator.</summary>
    public static byte[] GifXmp(int? orientation = null) =>
        [0x21, 0xFF, 0x0B, .. "XMP DataXMP"u8, .. XmpPacket(orientation), 0x01, .. Enumerable.Range(0, 256).Select(i => (byte)(255 - i)), 0x00];
    public static byte[] GifIcc() => [0x21, 0xFF, 0x0B, .. "ICCRGBG1012"u8, 0x05, .. "ICC-K"u8, 0x00];
    public static byte[] GifPlainText() => [0x21, 0x01, 0x0C, 0, 0, 0, 0, 2, 0, 2, 0, 1, 1, 0, 1, (byte)SecretBytes.Length, .. SecretBytes, 0x00];

    // ── WebP ────────────────────────────────────────────────────────────────

    public static byte[] WebpChunk(string fourCc, byte[] body)
    {
        var chunk = new List<byte>(Encoding.ASCII.GetBytes(fourCc));
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)body.Length);
        chunk.AddRange(size);
        chunk.AddRange(body);
        if (body.Length % 2 == 1) chunk.Add(0);
        return chunk.ToArray();
    }

    public static byte[] Riff(params byte[][] chunks)
    {
        var body = chunks.SelectMany(c => c).ToArray();
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)(4 + body.Length));
        return [.. "RIFF"u8, .. size, .. "WEBP"u8, .. body];
    }

    public static byte[] Vp8X(byte flags, int width = 2, int height = 2) =>
        WebpChunk("VP8X", [flags, 0, 0, 0, (byte)(width - 1), (byte)((width - 1) >> 8), 0, (byte)(height - 1), (byte)((height - 1) >> 8), 0]);

    public static byte[] Vp8L(int width = 2, int height = 2)
    {
        var body = new byte[9];
        body[0] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), (uint)(width - 1) | ((uint)(height - 1) << 14));
        body[5] = 0xAB; body[6] = 0xCD;                                                     // "compressed" payload bytes
        return WebpChunk("VP8L", body);
    }

    public static byte[] AnimationFrame(int duration, params byte[][] subChunks)
    {
        var header = new byte[16];
        header[6] = 1; header[9] = 1;                                                       // 2 x 2 frame
        header[12] = (byte)duration; header[13] = (byte)(duration >> 8);
        return WebpChunk("ANMF", [.. header, .. subChunks.SelectMany(c => c)]);
    }

    public static IEnumerable<(string FourCc, byte[] Bytes)> WebpChunks(byte[] webp)
    {
        var pos = 12;
        while (pos < webp.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(pos + 4));
            var padded = size + (size & 1);
            yield return (Encoding.ASCII.GetString(webp, pos, 4), webp[pos..(pos + 8 + padded)]);
            pos += 8 + padded;
        }
    }
}

/// <summary>OD-79a — structural metadata removal, verified on the sanitizer itself.</summary>
public class ImageSanitizerTests
{
    private static readonly MediaOptions Limits = new();
    private static readonly string[] Secrets = [MetadataImages.Secret, "THUMBNAIL", "Camera", "xap/1.0", "xmp/extension", "Photoshop", "MPF\0", "Ducky", "JFXX"];

    private static byte[] Sanitize(byte[] image)
    {
        var info = ImageInspector.Inspect(image, Limits);                          // the input is a valid image
        var clean = ImageSanitizer.Sanitize(image, info);
        Assert.Equal(info, ImageInspector.Inspect(clean, Limits));                  // the output is the same valid image
        return clean;
    }

    private static void Refused(byte[] image)
    {
        var info = ImageInspector.Inspect(image, Limits);
        var error = Assert.Throws<ImageInspector.InvalidImageException>(() => ImageSanitizer.Sanitize(image, info));
        Assert.Equal("INVALID_IMAGE", error.Code);
    }

    private static void NoSecrets(byte[] clean)
    {
        foreach (var s in Secrets) Assert.False(MetadataImages.Contains(clean, s), $"'{s}' is still present");
    }

    // ── Files without removable metadata are not changed ────────────────────

    public static TheoryData<string, byte[]> Clean() => new()
    {
        { "png", TestImages.Png() },
        { "apng", TestImages.Png(4, 4, animatedFrames: true, frames: 3) },
        { "jpeg", TestImages.Jpeg() },
        { "gif", TestImages.Gif() },
        { "animated-gif", TestImages.Gif(frames: 5) },
        { "webp", TestImages.WebP() },
        { "webp-extended", TestImages.WebPExtended(2, 2, 2, 2) },
        { "animated-webp", TestImages.WebPAnimated(4, 4, frames: 3) },
    };

    [Theory]
    [MemberData(nameof(Clean))]
    public void Files_without_removable_metadata_are_returned_byte_for_byte_and_sanitizing_twice_changes_nothing(string format, byte[] image)
    {
        var once = Sanitize(image);
        Assert.True(image.SequenceEqual(once), format);
        Assert.True(once.SequenceEqual(Sanitize(once)), format);
    }

    // ── JPEG ────────────────────────────────────────────────────────────────

    [Fact]
    public void Jpeg_loses_gps_device_thumbnails_xmp_iptc_comments_and_vendor_segments_but_keeps_icc_and_every_compressed_byte()
    {
        var image = MetadataImages.Jpeg(MetadataImages.JfifWithThumbnail, MetadataImages.ExifSegment(MetadataImages.Tiff(6)),
            MetadataImages.Xmp, MetadataImages.ExtendedXmp, MetadataImages.IccProfile, MetadataImages.Iptc, MetadataImages.Comment,
            MetadataImages.Mpf, MetadataImages.Ducky, MetadataImages.Jfxx, MetadataImages.AdobeWithTrailer);
        Assert.True(MetadataImages.Contains(image, MetadataImages.Secret));

        var clean = Sanitize(image);

        NoSecrets(clean);
        Assert.Equal(1, MetadataImages.Count(clean, "Exif"));
        Assert.Equal(6, MetadataImages.JpegOrientation(clean));
        // Expected layout: SOI, JFIF without thumbnail, orientation-only EXIF, ICC, Adobe (12 bytes), tables, frame, scan, EOI.
        byte[] expected =
        [
            0xFF, 0xD8, .. MetadataImages.JfifPlain,
            .. MetadataImages.ExifSegment(ImageSanitizer.OrientationOnlyTiff(6)),
            .. MetadataImages.IccProfile, .. MetadataImages.AdobeCanonical,
            .. MetadataImages.Dqt, .. MetadataImages.Sof, .. MetadataImages.ScanAndData, 0xFF, 0xD9,
        ];
        Assert.Equal(expected, clean);
        Assert.True(MetadataImages.Contains(clean, MetadataImages.ScanAndData));    // entropy data, stuffing and RST verbatim
        var exifBlock = MetadataImages.ExifSegment(ImageSanitizer.OrientationOnlyTiff(6));
        Assert.Equal(36, exifBlock.Length);                                          // marker (2) + length field value 34
        Assert.Equal(34, BinaryPrimitives.ReadUInt16BigEndian(exifBlock.AsSpan(2)));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void Every_jpeg_orientation_is_preserved_in_both_byte_orders(int orientation)
    {
        foreach (var little in new[] { false, true })
        {
            var clean = Sanitize(MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(orientation, little))));
            Assert.Equal(orientation, MetadataImages.JpegOrientation(clean));
            Assert.Equal(orientation == 1 ? 0 : 1, MetadataImages.Count(clean, "Exif"));   // orientation 1 needs no metadata at all
            NoSecrets(clean);
        }
    }

    [Fact]
    public void The_orientation_block_contains_only_the_orientation_tag()
    {
        var tiff = ImageSanitizer.OrientationOnlyTiff(8);
        Assert.Equal(26, tiff.Length);
        Assert.Equal(8, ImageSanitizer.ReadOrientation(tiff));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(8)));      // one IFD entry
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(22)));    // no further IFD (no thumbnail IFD1)
    }

    [Fact]
    public void Jpeg_without_exif_takes_its_orientation_from_xmp_as_an_orientation_only_block()
    {
        // P5-Fix (changed expectation): XMP-only orientation was dropped in Phase 5; it is now
        // carried over (Metadata Working Group rule), as the minimal block and nothing else.
        var clean = Sanitize(MetadataImages.Jpeg(MetadataImages.JfifPlain, MetadataImages.Xmp));
        Assert.Equal(6, MetadataImages.JpegOrientation(clean));
        Assert.Equal(MetadataImages.Jpeg(MetadataImages.JfifPlain, MetadataImages.ExifSegment(ImageSanitizer.OrientationOnlyTiff(6))), clean);
        NoSecrets(clean);
    }

    [Fact]
    public void Duplicate_exif_blocks_with_the_same_orientation_become_one()
    {
        var clean = Sanitize(MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(3)),
            MetadataImages.ExifSegment(MetadataImages.Tiff(3, little: true))));
        Assert.Equal(1, MetadataImages.Count(clean, "Exif"));
        Assert.Equal(3, MetadataImages.JpegOrientation(clean));
    }

    public static TheoryData<string, byte[]> AmbiguousOrientation() => new()
    {
        { "conflicting-blocks", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.ExifSegment(MetadataImages.Tiff(3))) },
        { "orientation-and-none", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.ExifSegment(MetadataImages.Tiff(null))) },
        { "duplicate-tag", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6, duplicateOrientation: 6))) },
        { "value-0", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(0))) },
        { "value-9", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(9))) },
        { "wrong-type", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6, orientationType: 4))) },
        { "wrong-count", MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6, orientationCount: 2))) },
        { "bad-byte-order", MetadataImages.Jpeg(MetadataImages.ExifSegment([.. "XX"u8, .. MetadataImages.Tiff(6)[2..]])) },
        { "bad-magic", MetadataImages.Jpeg(MetadataImages.ExifSegment([.. "MM"u8, 0, 43, .. MetadataImages.Tiff(6)[4..]])) },
        { "ifd-outside", MetadataImages.Jpeg(MetadataImages.ExifSegment([.. "MM"u8, 0, 42, 0x7F, 0, 0, 0])) },
        { "ifd-entries-past-end", MetadataImages.Jpeg(MetadataImages.ExifSegment([.. "MM"u8, 0, 42, 0, 0, 0, 8, 0x40, 0x00])) },
        { "truncated-exif", MetadataImages.Jpeg(MetadataImages.Segment(0xE1, [.. "Exif\0"u8])) },
        { "short-tiff", MetadataImages.Jpeg(MetadataImages.Segment(0xE1, [.. "Exif\0\0"u8, .. "MM"u8])) },
    };

    [Theory]
    [MemberData(nameof(AmbiguousOrientation))]
    public void Malformed_or_ambiguous_orientation_is_refused_rather_than_guessed(string _, byte[] image) => Refused(image);

    // ── PNG ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Png_loses_text_exif_time_and_private_chunks_keeps_icc_gamma_transparency_and_data_with_valid_checksums()
    {
        var exif = MetadataImages.PngChunk("eXIf", MetadataImages.Tiff(6, little: true));
        var image = MetadataImages.PngSignature
            .Concat(MetadataImages.Ihdr())
            .Concat(MetadataImages.PngChunk("tEXt", [.. "Author\0"u8, .. MetadataImages.SecretBytes]))
            .Concat(MetadataImages.PngIccp).Concat(MetadataImages.PngGama)
            .Concat(MetadataImages.PngChunk("zTXt", [.. "Comment\0"u8, 0, .. MetadataImages.Zlib(MetadataImages.SecretBytes)]))
            .Concat(MetadataImages.PngChunk("iTXt", [.. "XML:com.adobe.xmp\0"u8, 0, 0, 0, 0, .. MetadataImages.XmpPacket()]))
            .Concat(MetadataImages.PngChunk("tIME", [0x07, 0xEA, 12, 6, 10, 0, 0]))
            .Concat(exif)
            .Concat(MetadataImages.PngChunk("prVt", MetadataImages.SecretBytes))
            .Concat(MetadataImages.PngTrns).Concat(MetadataImages.PngIdat)
            .Concat(MetadataImages.PngChunk("tEXt", [.. "Late\0"u8, .. MetadataImages.SecretBytes]))     // after the image data
            .Concat(MetadataImages.PngIend).ToArray();

        var clean = Sanitize(image);

        NoSecrets(clean);
        var chunks = MetadataImages.PngChunks(clean).ToList();
        Assert.Equal(["IHDR", "eXIf", "iCCP", "gAMA", "tRNS", "IDAT", "IEND"], chunks.Select(c => c.Type));
        Assert.Equal(MetadataImages.PngIccp, chunks[2].Bytes);
        Assert.Equal(MetadataImages.PngTrns, chunks[4].Bytes);
        Assert.Equal(MetadataImages.PngIdat, chunks[5].Bytes);
        Assert.Equal(6, ImageSanitizer.ReadOrientation(chunks[1].Bytes.AsSpan(8, 26)));
        foreach (var (_, bytes) in chunks)
        {
            var length = bytes.Length - 12;
            Assert.Equal(MetadataImages.Crc(bytes[4..(8 + length)]), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8 + length)));
        }
    }

    [Fact]
    public void Png_orientation_1_needs_no_exif_chunk()
    {
        var plain = MetadataImages.PngSignature.Concat(MetadataImages.Ihdr()).Concat(MetadataImages.PngIdat).Concat(MetadataImages.PngIend).ToArray();
        var withExif = MetadataImages.PngSignature.Concat(MetadataImages.Ihdr())
            .Concat(MetadataImages.PngChunk("eXIf", MetadataImages.Tiff(1))).Concat(MetadataImages.PngIdat).Concat(MetadataImages.PngIend).ToArray();
        Assert.Equal(plain, Sanitize(withExif));
    }

    [Fact]
    public void Apng_animation_chunks_keep_their_bytes_and_order()
    {
        var apng = TestImages.Png(4, 4, animatedFrames: true, frames: 3);
        var text = MetadataImages.PngChunk("tEXt", [.. "Comment\0"u8, .. MetadataImages.SecretBytes]);
        var withText = apng[..33].Concat(text).Concat(apng[33..^12]).Concat(text).Concat(apng[^12..]).ToArray();   // after IHDR and before IEND

        Assert.Equal(apng, Sanitize(withText));
    }

    // ── GIF ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Gif_loses_comments_xmp_and_plain_text_keeps_loop_count_icc_timing_and_frame_order()
    {
        var image = MetadataImages.GifHeader
            .Concat(MetadataImages.GifLoop(5, withBuffering: true)).Concat(MetadataImages.GifComment())
            .Concat(MetadataImages.GifXmp()).Concat(MetadataImages.GifIcc())
            .Concat(MetadataImages.GifControl(10)).Concat(MetadataImages.GifFrame(0x44))
            .Concat(MetadataImages.GifControl(99)).Concat(MetadataImages.GifPlainText())                  // control used by the text block
            .Concat(MetadataImages.GifControl(20, packed: 0x09, transparent: 1)).Concat(MetadataImages.GifFrame(0x45))
            .Concat(MetadataImages.GifComment())
            .Concat(MetadataImages.GifControl(30)).Concat(MetadataImages.GifFrame(0x46))
            .Concat(new byte[] { 0x3B }).ToArray();

        var clean = Sanitize(image);

        NoSecrets(clean);
        byte[] expected =
        [
            .. MetadataImages.GifHeader, .. MetadataImages.GifLoop(5), .. MetadataImages.GifIcc(),
            .. MetadataImages.GifControl(10), .. MetadataImages.GifFrame(0x44),
            .. MetadataImages.GifControl(20, packed: 0x09, transparent: 1), .. MetadataImages.GifFrame(0x45),
            .. MetadataImages.GifControl(30), .. MetadataImages.GifFrame(0x46), 0x3B,
        ];
        Assert.Equal(expected, clean);
    }

    [Fact]
    public void Gif_with_two_different_loop_counts_is_refused_and_animexts_is_kept()
    {
        Refused(MetadataImages.GifHeader.Concat(MetadataImages.GifLoop(0)).Concat(MetadataImages.GifLoop(3))
            .Concat(MetadataImages.GifFrame(0x44)).Concat(new byte[] { 0x3B }).ToArray());
        var anim = MetadataImages.GifHeader.Concat(MetadataImages.GifLoop(2, "ANIMEXTS1.0")).Concat(MetadataImages.GifFrame(0x44)).Concat(new byte[] { 0x3B }).ToArray();
        Assert.Equal(anim, Sanitize(anim));
    }

    // ── WebP ────────────────────────────────────────────────────────────────

    [Fact]
    public void Webp_loses_exif_xmp_and_unknown_chunks_and_flags_and_sizes_are_rewritten()
    {
        var iccp = MetadataImages.WebpChunk("ICCP", "ICCPROF"u8.ToArray());                      // odd size: padded
        var image = MetadataImages.Riff(
            MetadataImages.Vp8X(0x20 | 0x08 | 0x04 | 0x10),                                       // ICC, EXIF, XMP, alpha
            iccp, MetadataImages.Vp8L(),
            MetadataImages.WebpChunk("EXIF", [.. "Exif\0\0"u8, .. MetadataImages.Tiff(8)]),       // non-standard prefix accepted
            MetadataImages.WebpChunk("XMP ", [.. MetadataImages.XmpPacket(), .. (MetadataImages.XmpPacket().Length % 2 == 0 ? " "u8.ToArray() : Array.Empty<byte>())]),   // odd size: padded
            MetadataImages.WebpChunk("UNKN", MetadataImages.SecretBytes));

        var clean = Sanitize(image);

        NoSecrets(clean);
        var chunks = MetadataImages.WebpChunks(clean).ToList();
        Assert.Equal(["VP8X", "ICCP", "VP8L", "EXIF"], chunks.Select(c => c.FourCc));
        Assert.Equal(0x20 | 0x10 | 0x08, chunks[0].Bytes[8]);                                     // XMP flag cleared, EXIF kept
        Assert.Equal(iccp, chunks[1].Bytes);
        Assert.Equal(MetadataImages.Vp8L(), chunks[2].Bytes);
        Assert.Equal(MetadataImages.WebpChunk("EXIF", ImageSanitizer.OrientationOnlyTiff(8)), chunks[3].Bytes);
        Assert.Equal((uint)(clean.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(clean.AsSpan(4)));
    }

    [Fact]
    public void Webp_orientation_1_clears_the_exif_flag_and_the_animation_keeps_timing_and_order()
    {
        var anim = MetadataImages.WebpChunk("ANIM", [1, 2, 3, 4, 7, 0]);                           // background and loop count
        var original = MetadataImages.Riff(MetadataImages.Vp8X(0x02, 4, 4), anim,
            MetadataImages.AnimationFrame(100, MetadataImages.Vp8L()),
            MetadataImages.AnimationFrame(250, MetadataImages.WebpChunk("ALPH", [0, 1, 2]), MetadataImages.Vp8L()),
            MetadataImages.AnimationFrame(75, MetadataImages.Vp8L()));
        var withMetadata = MetadataImages.Riff(MetadataImages.Vp8X(0x02 | 0x08 | 0x04, 4, 4), anim,
            MetadataImages.AnimationFrame(100, MetadataImages.Vp8L(), MetadataImages.WebpChunk("UNKN", MetadataImages.SecretBytes)),
            MetadataImages.AnimationFrame(250, MetadataImages.WebpChunk("ALPH", [0, 1, 2]), MetadataImages.Vp8L()),
            MetadataImages.AnimationFrame(75, MetadataImages.Vp8L()),
            MetadataImages.WebpChunk("EXIF", MetadataImages.Tiff(1)),
            MetadataImages.WebpChunk("XMP ", MetadataImages.XmpPacket()));

        Assert.Equal(original, Sanitize(withMetadata));
    }

    [Fact]
    public void Simple_webp_cannot_carry_an_orientation_so_one_is_refused_and_other_trailing_chunks_are_dropped()
    {
        Refused(MetadataImages.Riff(MetadataImages.Vp8L(), MetadataImages.WebpChunk("EXIF", MetadataImages.Tiff(6))));
        Assert.Equal(MetadataImages.Riff(MetadataImages.Vp8L()),
            Sanitize(MetadataImages.Riff(MetadataImages.Vp8L(), MetadataImages.WebpChunk("EXIF", MetadataImages.Tiff(null)), MetadataImages.WebpChunk("XMP ", MetadataImages.XmpPacket()))));
    }

    // ── Resource use ────────────────────────────────────────────────────────

    [Fact]
    public void A_file_full_of_metadata_is_processed_in_one_bounded_pass()
    {
        // About 4.9 MB of metadata in 75 segments of the largest size, plus 20,000 tiny comments.
        var big = MetadataImages.Segment(0xFE, Enumerable.Repeat((byte)'x', 65533).ToArray());
        var tiny = MetadataImages.Segment(0xFE, [1]);
        var image = MetadataImages.Jpeg([.. Enumerable.Repeat(big, 75), .. Enumerable.Repeat(tiny, 20000)]);
        Assert.InRange(image.Length, 4_900_000, (int)Limits.MaxImageBytes);
        var info = ImageInspector.Inspect(image, Limits);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        var clean = ImageSanitizer.Sanitize(image, info);
        watch.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.Equal(MetadataImages.Jpeg(), clean);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        Assert.True(allocated < 4L * image.Length, $"allocated {allocated} bytes for a {image.Length}-byte file");
    }
}

/// <summary>OD-79a through the API: every upload route stores only sanitized bytes.</summary>
[Collection(ApiCollection.Name)]
public class ImagePrivacyUploadTests(ApiFixture api)
{
    private static byte[] PhotoWithGps(int orientation = 6) =>
        MetadataImages.Jpeg(MetadataImages.JfifWithThumbnail, MetadataImages.ExifSegment(MetadataImages.Tiff(orientation)),
            MetadataImages.Xmp, MetadataImages.Iptc, MetadataImages.Comment, MetadataImages.IccProfile);

    private string StoredPath(string storageKey) =>
        Path.Combine(api.Factory.MediaRoot, storageKey.Replace('/', Path.DirectorySeparatorChar));

    private int StoredFileCount() =>
        Directory.Exists(api.Factory.MediaRoot) ? Directory.EnumerateFiles(api.Factory.MediaRoot, "*", SearchOption.AllDirectories).Count() : 0;

    public static TheoryData<string, Role> Routes() => new()
    {
        { "/api/Problems/upload-image", Role.Student },                 // contest, bank and comment images
        { "/api/Problems/upload-image", Role.Trainer },                 // problem statement images
        { "/api/Media/images?purpose=content", Role.Student },
        { "/api/Media/images?purpose=profile", Role.Student },          // profile images
        { "/Gallery/upload", Role.Admin },                              // gallery images
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Each_upload_route_stores_only_the_sanitized_image_and_records_its_real_size(string route, Role role)
    {
        var user = await api.Data.CreateUserAsync(role);
        var client = await api.Data.ClientForAsync(user);
        var photo = PhotoWithGps();

        var response = await Media.UploadAsync(client, photo, "photo.jpg", "image/jpeg", route);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = await api.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.UploadedByUserId == user.UserId));
        var stored = await File.ReadAllBytesAsync(StoredPath(row.StorageKey));
        Assert.False(MetadataImages.Contains(stored, MetadataImages.Secret));
        Assert.False(MetadataImages.Contains(stored, "THUMBNAIL"));
        Assert.Equal(6, MetadataImages.JpegOrientation(stored));
        Assert.True(MetadataImages.Contains(stored, MetadataImages.ScanAndData));
        Assert.True(MetadataImages.Contains(stored, MetadataImages.IccProfile));
        Assert.Equal(stored.Length, row.SizeBytes);
        Assert.True(stored.Length < photo.Length);
        Assert.Equal("image/jpeg", row.ContentType);
        Assert.False(MetadataImages.Contains(await response.Content.ReadAsByteArrayAsync(), MetadataImages.Secret));
    }

    [Fact]
    public async Task A_file_whose_metadata_cannot_be_removed_safely_is_refused_and_nothing_is_stored()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        var before = StoredFileCount();
        var ambiguous = MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.ExifSegment(MetadataImages.Tiff(3)));

        foreach (var route in new[] { "/api/Problems/upload-image", "/api/Media/images?purpose=profile" })
        {
            var response = await Media.UploadAsync(client, ambiguous, "photo.jpg", "image/jpeg", route);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("INVALID_IMAGE", await response.ErrorCodeAsync());
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Exception", body);
            Assert.DoesNotContain("Orientation", body);
        }

        Assert.Equal(0, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.UploadedByUserId == user.UserId)));
        Assert.Equal(before, StoredFileCount());
    }

    [Fact]
    public async Task Sanitization_does_not_bypass_authentication_role_or_format_checks()
    {
        var photo = PhotoWithGps();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Media.UploadAsync(api.Data.AnonymousClient(), photo, "p.jpg", "image/jpeg")).StatusCode);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.Equal(HttpStatusCode.Forbidden, (await Media.UploadAsync(student, photo, "p.jpg", "image/jpeg", "/Gallery/upload")).StatusCode);
        var mismatch = await Media.UploadAsync(student, photo, "p.png", "image/png");
        Assert.Equal("UNSUPPORTED_MEDIA_TYPE", await mismatch.ErrorCodeAsync());
        var huge = MetadataImages.Jpeg(MetadataImages.ExifSegment(MetadataImages.Tiff(6)))
            .Concat(new byte[] { 0 }).ToArray();                                  // trailing byte: refused by the inspector first
        Assert.Equal("INVALID_IMAGE", await (await Media.UploadAsync(student, huge, "p.jpg", "image/jpeg")).ErrorCodeAsync());
    }
}
