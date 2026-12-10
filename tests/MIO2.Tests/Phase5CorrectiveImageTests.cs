using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Media;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// P5-Fix §4/§5 — JPEG metadata in every position (before, between and after scans) of real
/// encoder output, and orientation from EXIF and XMP. The fixtures are synthetic images made by
/// a real encoder (Fixtures/Images/generate_fixtures.py); the scan walker below is an
/// independent oracle, not the production parser.
/// </summary>
public class CorrectiveJpegAndOrientationTests
{
    private static readonly MediaOptions Limits = new();

    public static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Images", name));

    private static byte[] Sanitize(byte[] image)
    {
        var info = ImageInspector.Inspect(image, Limits);
        var clean = ImageSanitizer.Sanitize(image, info);
        Assert.Equal(info, ImageInspector.Inspect(clean, Limits));                     // revalidation
        return clean;
    }

    /// <summary>The upload is refused by the inspector or by the sanitizer: nothing passes through.</summary>
    private static void RefusedSomewhere(byte[] image)
    {
        var error = Assert.Throws<ImageInspector.InvalidImageException>(() =>
        {
            var info = ImageInspector.Inspect(image, Limits);
            ImageSanitizer.Sanitize(image, info);
        });
        Assert.False(string.IsNullOrEmpty(error.Code));
    }

    private static void SanitizerRefuses(byte[] image)
    {
        var info = ImageInspector.Inspect(image, Limits);                               // structurally valid image
        var error = Assert.Throws<ImageInspector.InvalidImageException>(() => ImageSanitizer.Sanitize(image, info));
        Assert.Equal("INVALID_IMAGE", error.Code);
    }

    // ── Independent oracle: JPEG walker ─────────────────────────────────────

    /// <summary>Each scan: its SOS header plus entropy-coded data, up to the next real marker.</summary>
    public static List<byte[]> Scans(byte[] jpeg)
    {
        var scans = new List<byte[]>();
        var pos = 2;
        while (pos + 1 < jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) throw new InvalidOperationException("oracle: not at a marker");
            var marker = jpeg[pos + 1];
            if (marker == 0xFF) { pos++; continue; }
            if (marker == 0xD9) break;
            var length = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            if (marker != 0xDA) { pos += 2 + length; continue; }
            var p = pos + 2 + length;
            while (!(jpeg[p] == 0xFF && jpeg[p + 1] != 0x00 && jpeg[p + 1] is not (>= 0xD0 and <= 0xD7))) p++;
            scans.Add(jpeg[pos..p]);
            pos = p;
        }
        return scans;
    }

    /// <summary>Offsets of each SOS marker and of EOI.</summary>
    public static (List<int> Sos, int Eoi) Positions(byte[] jpeg)
    {
        var sos = new List<int>();
        var pos = 2;
        while (true)
        {
            var marker = jpeg[pos + 1];
            if (marker == 0xD9) return (sos, pos);
            var length = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            if (marker != 0xDA) { pos += 2 + length; continue; }
            sos.Add(pos);
            var p = pos + 2 + length;
            while (!(jpeg[p] == 0xFF && jpeg[p + 1] != 0x00 && jpeg[p + 1] is not (>= 0xD0 and <= 0xD7))) p++;
            pos = p;
        }
    }

    public static byte[] Splice(byte[] data, int at, params byte[][] parts) =>
        [.. data[..at], .. parts.SelectMany(p => p), .. data[at..]];

    private static byte[] AfterSoi(byte[] jpeg, params byte[][] parts) => Splice(jpeg, 2, parts);

    private static readonly string[] Leaks =
        [MetadataImages.Secret, "FixtureCam", "Fixture Author", "ns.adobe.com", "Photoshop", "THUMBNAIL", "Camera"];

    /// <summary>
    /// No known metadata text, and for JPEG: outside the scans only decoder segments remain, and the
    /// only EXIF block is the 26-byte orientation-only one (so no GPS IFD, device tag or thumbnail).
    /// </summary>
    private static void NoLeaks(byte[] clean)
    {
        foreach (var leak in Leaks) Assert.False(MetadataImages.Contains(clean, leak), $"'{leak}' is still present");
        if (clean[0] != 0xFF || clean[1] != 0xD8) return;
        foreach (var (marker, segment) in Segments(clean))
        {
            Assert.True(marker is 0xE0 or 0xE1 or 0xE2 or 0xEE or 0xC4 or 0xDB or 0xDD or 0xDA or (>= 0xC0 and <= 0xCF),
                $"segment 0x{marker:X2} kept");
            if (marker == 0xE1)
                Assert.Contains(segment, Enumerable.Range(1, 8).Select(o => MetadataImages.ExifSegment(ImageSanitizer.OrientationOnlyTiff(o))));
            if (marker == 0xE0) Assert.Equal(18, segment.Length);                             // JFIF without thumbnail
        }
    }

    /// <summary>Oracle: every marker segment outside the entropy-coded data (header only for SOS).</summary>
    private static IEnumerable<(byte Marker, byte[] Segment)> Segments(byte[] jpeg)
    {
        var pos = 2;
        while (true)
        {
            var marker = jpeg[pos + 1];
            if (marker == 0xFF) { pos++; continue; }
            if (marker == 0xD9) yield break;
            var length = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            yield return (marker, jpeg[pos..(pos + 2 + length)]);
            pos += 2 + length;
            if (marker != 0xDA) continue;
            while (!(jpeg[pos] == 0xFF && jpeg[pos + 1] != 0x00 && jpeg[pos + 1] is not (>= 0xD0 and <= 0xD7))) pos++;
        }
    }

    /// <summary>EXIF with GPS, device and thumbnail, XMP, COM and IPTC: the metadata planted at each position.</summary>
    private static byte[][] AllMetadata(int? exifOrientation = null) =>
    [
        MetadataImages.ExifSegment(MetadataImages.Tiff(exifOrientation)), MetadataImages.XmpSegment(null),
        MetadataImages.Comment, MetadataImages.Iptc, MetadataImages.Ducky,
    ];

    // ── Real encoder output ─────────────────────────────────────────────────

    public static TheoryData<string, int, int> RealJpegs() => new()
    {
        { "baseline.jpg", 1, 1 },
        { "progressive.jpg", 1, 10 },
        { "restart.jpg", 1, 1 },
        { "progressive_restart.jpg", 1, 10 },
        { "camera_exif_orientation6.jpg", 6, 1 },
        { "camera_exif_progressive.jpg", 3, 10 },
    };

    [Theory]
    [MemberData(nameof(RealJpegs))]
    public void Real_jpegs_keep_every_scan_byte_for_byte_lose_camera_metadata_and_keep_their_orientation(string name, int orientation, int scans)
    {
        var image = Fixture(name);
        var clean = Sanitize(image);

        Assert.Equal(scans, Scans(image).Count);
        Assert.Equal(Scans(image), Scans(clean));                                          // compressed data, stuffing, restart markers
        Assert.Equal(orientation, MetadataImages.JpegOrientation(clean));
        NoLeaks(clean);
        Assert.Equal(clean, Sanitize(clean));                                              // idempotent
    }

    public static TheoryData<string, string> Placements()
    {
        var data = new TheoryData<string, string>();
        foreach (var name in new[] { "progressive.jpg", "progressive_restart.jpg", "camera_exif_progressive.jpg" })
            foreach (var place in new[] { "first-gap", "middle-gap", "last-gap", "before-eoi", "everywhere" })
                data.Add(name, place);
        foreach (var name in new[] { "baseline.jpg", "restart.jpg", "camera_exif_orientation6.jpg" })
            data.Add(name, "before-eoi");
        return data;
    }

    [Theory]
    [MemberData(nameof(Placements))]
    public void Gps_device_xmp_comments_and_iptc_between_or_after_scans_are_removed(string name, string place)
    {
        var image = Fixture(name);
        var (sos, eoi) = Positions(image);
        var planted = place switch
        {
            "first-gap" => Splice(image, sos[1], AllMetadata()),
            "middle-gap" => Splice(image, sos[sos.Count / 2], AllMetadata()),
            "last-gap" => Splice(image, sos[^1], AllMetadata()),
            "before-eoi" => Splice(image, eoi, AllMetadata()),
            _ => Splice(Splice(Splice(image, eoi, AllMetadata()), sos[^1], AllMetadata()), sos[1], AllMetadata()),
        };
        Assert.True(MetadataImages.Contains(planted, MetadataImages.Secret));

        var clean = Sanitize(planted);

        NoLeaks(clean);
        Assert.Equal(Sanitize(image), clean);                                              // exactly as if never planted
        Assert.Equal(Scans(image), Scans(clean));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void Every_exif_orientation_survives_on_real_baseline_and_progressive_jpegs(int orientation)
    {
        foreach (var name in new[] { "baseline.jpg", "progressive.jpg", "progressive_restart.jpg" })
        {
            var image = Fixture(name);
            var clean = Sanitize(AfterSoi(image, MetadataImages.ExifSegment(MetadataImages.Tiff(orientation))));
            Assert.Equal(orientation, MetadataImages.JpegOrientation(clean));
            Assert.Equal(orientation == 1 ? 0 : 1, MetadataImages.Count(clean, "Exif"));
            Assert.Equal(Scans(image), Scans(clean));
            NoLeaks(clean);
        }
    }

    // ── XMP orientation ─────────────────────────────────────────────────────

    private static byte[] XmpRaw(string body) => MetadataImages.Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.UTF8.GetBytes(body)]);

    private static string Rdf(string inner, string attrs = "") =>
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        $"<rdf:Description rdf:about=\"\" xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\"{attrs}>{inner}</rdf:Description></rdf:RDF></x:xmpmeta>";

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void Xmp_only_orientation_becomes_the_minimal_exif_block_in_attribute_and_element_form(int orientation)
    {
        var image = Fixture("progressive.jpg");
        var attribute = Sanitize(AfterSoi(image, MetadataImages.XmpSegment(orientation)));
        var element = Sanitize(AfterSoi(image, XmpRaw(Rdf($"<tiff:Orientation>{orientation}</tiff:Orientation>"))));

        foreach (var clean in new[] { attribute, element })
        {
            Assert.Equal(orientation, MetadataImages.JpegOrientation(clean));
            var plain = Sanitize(image);
            Assert.Equal(0xE0, plain[3]);                                                      // SOI, JFIF (18 bytes), then the EXIF block
            Assert.Equal(orientation == 1 ? plain : Splice(plain, 2 + 18, MetadataImages.ExifSegment(ImageSanitizer.OrientationOnlyTiff(orientation))), clean);
            NoLeaks(clean);
        }
    }

    [Fact]
    public void Matching_exif_and_xmp_give_one_block_and_conflicts_or_repeats_with_other_values_are_refused()
    {
        var image = Fixture("baseline.jpg");
        Assert.Equal(6, MetadataImages.JpegOrientation(Sanitize(AfterSoi(image,
            MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.XmpSegment(6), MetadataImages.XmpSegment(6)))));

        SanitizerRefuses(AfterSoi(image, MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.XmpSegment(8)));     // EXIF ≠ XMP
        SanitizerRefuses(AfterSoi(image, MetadataImages.XmpSegment(6), MetadataImages.XmpSegment(3)));                           // XMP ≠ XMP
        SanitizerRefuses(AfterSoi(image, MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.ExifSegment(MetadataImages.Tiff(3))));
        // An EXIF block without the tag means 1 to every decoder; an XMP 8 beside it is a conflict.
        SanitizerRefuses(AfterSoi(image, MetadataImages.ExifSegment(MetadataImages.Tiff(null)), MetadataImages.XmpSegment(8)));
        SanitizerRefuses(AfterSoi(image, XmpRaw(Rdf("<tiff:Orientation>6</tiff:Orientation>", " tiff:Orientation=\"8\""))));     // two values in one packet
        Assert.Equal(6, MetadataImages.JpegOrientation(Sanitize(AfterSoi(image,
            XmpRaw(Rdf("<tiff:Orientation>6</tiff:Orientation>", " tiff:Orientation=\"6\""))))));
    }

    public static TheoryData<string, string> MalformedXmp() => new()
    {
        { "not-xml", "<x:xmpmeta><broken" },
        { "doctype-internal-entity", "<!DOCTYPE x [<!ENTITY a \"aaaa\">]><x>&a;</x>" },
        { "doctype-external-entity", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]><x>&e;</x>" },
        { "entity-expansion", "<!DOCTYPE l [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]><l>&b;&b;&b;</l>" },
        { "undeclared-prefix", "<x:xmpmeta tiff:Orientation='6'>text</x:xmpmeta>" },
        { "value-0", Rdf("", " tiff:Orientation=\"0\"") },
        { "value-9", Rdf("", " tiff:Orientation=\"9\"") },
        { "value-text", Rdf("<tiff:Orientation>six</tiff:Orientation>") },
        { "value-suffix", Rdf("", " tiff:Orientation=\"6x\"") },
        { "value-empty", Rdf("", " tiff:Orientation=\"\"") },
        { "empty-element", Rdf("<tiff:Orientation/>") },
        { "nested-element", Rdf("<tiff:Orientation><rdf:li>6</rdf:li></tiff:Orientation>") },
        { "two-roots", Rdf("") + Rdf("") },
    };

    [Theory]
    [MemberData(nameof(MalformedXmp))]
    public void Malformed_or_unsafe_xmp_is_refused_without_resolving_anything(string _, string body) =>
        SanitizerRefuses(AfterSoi(Fixture("baseline.jpg"), XmpRaw(body)));

    [Fact]
    public void Orientation_in_another_namespace_or_absent_is_not_an_orientation()
    {
        var image = Fixture("baseline.jpg");
        var other = Rdf("", " xmlns:o=\"http://example.test/other/\" o:Orientation=\"6\"");
        Assert.Equal(Sanitize(image), Sanitize(AfterSoi(image, XmpRaw(other))));
        Assert.Equal(Sanitize(image), Sanitize(AfterSoi(image, MetadataImages.XmpSegment(null))));
        Assert.Null(XmpOrientation.Read(Encoding.UTF8.GetBytes(other)));
        Assert.Equal(7, XmpOrientation.Read(Encoding.UTF8.GetBytes(Rdf("", " tiff:Orientation=\" 7 \""))));
    }

    [Fact]
    public void Extended_xmp_is_reassembled_from_complete_pieces_only()
    {
        var image = Fixture("baseline.jpg");
        var packet = MetadataImages.XmpPacket(7);
        var half = packet.Length / 2;
        var standard = MetadataImages.XmpSegment(null);
        var guid = "FEDCBA9876543210FEDCBA9876543210";

        var whole = Sanitize(AfterSoi(image, standard, MetadataImages.ExtendedXmpSegment(packet, guid)));
        var split = Sanitize(AfterSoi(image, standard,
            MetadataImages.ExtendedXmpSegment(packet, guid, offset: (uint)half),                 // pieces in any order
            MetadataImages.ExtendedXmpSegment(packet, guid, take: half)));
        Assert.Equal(7, MetadataImages.JpegOrientation(whole));
        Assert.Equal(whole, split);
        NoLeaks(split);

        SanitizerRefuses(AfterSoi(image, standard, MetadataImages.ExtendedXmpSegment(packet, guid, take: half)));                       // incomplete
        SanitizerRefuses(AfterSoi(image, standard, MetadataImages.ExtendedXmpSegment(packet, guid, take: half + 5),
            MetadataImages.ExtendedXmpSegment(packet, guid, offset: (uint)half)));                                                     // overlap
        SanitizerRefuses(AfterSoi(image, standard, MetadataImages.ExtendedXmpSegment(packet, guid, take: half - 3),
            MetadataImages.ExtendedXmpSegment(packet, guid, offset: (uint)half)));                                                     // gap
        SanitizerRefuses(AfterSoi(image, standard, MetadataImages.ExtendedXmpSegment(packet, guid, fullLength: 50_000_000)));          // claims more than the file
        SanitizerRefuses(AfterSoi(image, MetadataImages.XmpSegment(6), MetadataImages.ExtendedXmpSegment(packet, guid)));              // 6 ≠ 7
        SanitizerRefuses(AfterSoi(image, MetadataImages.Segment(0xE1, [.. "http://ns.adobe.com/xmp/extension/\0"u8, .. "short"u8])));   // no header
    }

    // ── Metadata after the first scan ───────────────────────────────────────

    [Fact]
    public void An_orientation_after_the_first_scan_must_agree_with_the_one_decoders_apply()
    {
        var plain = Fixture("baseline.jpg");
        var rotated = Fixture("camera_exif_orientation6.jpg");
        var plainEoi = Positions(plain).Eoi;
        var rotatedEoi = Positions(rotated).Eoi;

        // Decoders ignore it: a different value would make the file mean different things to different tools.
        SanitizerRefuses(Splice(plain, plainEoi, MetadataImages.ExifSegment(MetadataImages.Tiff(6))));
        SanitizerRefuses(Splice(rotated, rotatedEoi, MetadataImages.XmpSegment(8)));
        SanitizerRefuses(Splice(Fixture("progressive.jpg"), Positions(Fixture("progressive.jpg")).Sos[3], MetadataImages.XmpSegment(5)));
        // Agreeing (or silent) declarations are just removed.
        Assert.Equal(Sanitize(rotated), Sanitize(Splice(rotated, rotatedEoi, MetadataImages.ExifSegment(MetadataImages.Tiff(6)), MetadataImages.XmpSegment(6))));
        Assert.Equal(Sanitize(plain), Sanitize(Splice(plain, plainEoi, MetadataImages.ExifSegment(MetadataImages.Tiff(1)), MetadataImages.ExifSegment(MetadataImages.Tiff(null)))));
    }

    // ── Structures that cannot be processed unambiguously ───────────────────

    [Fact]
    public void Reserved_markers_stray_restart_markers_and_malformed_or_truncated_segments_are_refused()
    {
        var image = Fixture("progressive.jpg");
        var (sos, eoi) = Positions(image);

        RefusedSomewhere(AfterSoi(image, MetadataImages.Segment(0x50, MetadataImages.SecretBytes)));          // reserved marker before the scans
        RefusedSomewhere(Splice(image, sos[2], MetadataImages.Segment(0x7F, MetadataImages.SecretBytes)));    // reserved marker between scans
        RefusedSomewhere(Splice(image, sos[2], MetadataImages.Segment(0xC8, MetadataImages.SecretBytes)));    // JPG (reserved)
        RefusedSomewhere(Splice(image, sos[2], [0xFF, 0xD3]));                                               // restart marker outside a scan
        RefusedSomewhere(Splice(image, sos[2], [0xFF, 0xE1, 0x00, 0x01]));                                   // malformed inter-scan segment (length 1)
        RefusedSomewhere(Splice(image, sos[2], [0xFF, 0xE1, 0x7F, 0xFF, 0x01]));                             // inter-scan segment running past the end
        RefusedSomewhere(Splice(image, sos[2], [0xFF, 0xD8]));                                               // second SOI
        RefusedSomewhere(image[..(sos[1] + 40)]);                                                           // truncated inside a scan
        RefusedSomewhere(image[..eoi]);                                                                     // no EOI
        RefusedSomewhere([0xFF, 0xD8, .. MetadataImages.ScanAndData, .. MetadataImages.Dqt, .. MetadataImages.Sof, 0xFF, 0xD9]);   // scan before the frame
    }

    [Fact]
    public void Fill_bytes_between_segments_and_before_markers_are_dropped_without_touching_scan_data()
    {
        var image = Fixture("progressive.jpg");
        var (sos, _) = Positions(image);
        var padded = Splice(Splice(image, sos[3], [0xFF, 0xFF, 0xFF]), 2, [0xFF, 0xFF]);
        var clean = Sanitize(padded);
        Assert.Equal(Sanitize(image), clean);
        Assert.Equal(Scans(image), Scans(clean));
    }

    // ── PNG, WebP, GIF ──────────────────────────────────────────────────────

    private static byte[] PngWith(params byte[][] chunks) =>
        [.. MetadataImages.PngSignature, .. MetadataImages.Ihdr(), .. chunks.SelectMany(c => c), .. MetadataImages.PngIdat, .. MetadataImages.PngIend];

    private static byte[] PngPlain() => PngWith();

    private static byte[] PngOriented(int value) =>
        [.. MetadataImages.PngSignature, .. MetadataImages.Ihdr(), .. MetadataImages.PngChunk("eXIf", ImageSanitizer.OrientationOnlyTiff(value)),
         .. MetadataImages.PngIdat, .. MetadataImages.PngIend];

    private static byte[] Itxt(byte[] xml, bool compressed) =>
        MetadataImages.PngChunk("iTXt", [.. "XML:com.adobe.xmp\0"u8, (byte)(compressed ? 1 : 0), 0, .. "en\0"u8, 0, .. (compressed ? MetadataImages.Zlib(xml) : xml)]);

    [Fact]
    public void Png_xmp_orientation_from_itxt_ztxt_or_text_becomes_an_orientation_only_exif_chunk()
    {
        Assert.Equal(PngOriented(5), Sanitize(PngWith(Itxt(MetadataImages.XmpPacket(5), compressed: false))));
        Assert.Equal(PngOriented(7), Sanitize(PngWith(Itxt(MetadataImages.XmpPacket(7), compressed: true))));
        Assert.Equal(PngOriented(3), Sanitize(PngWith(MetadataImages.PngChunk("zTXt", [.. "XML:com.adobe.xmp\0"u8, 0, .. MetadataImages.Zlib(MetadataImages.XmpPacket(3))]))));
        Assert.Equal(PngOriented(2), Sanitize(PngWith(MetadataImages.PngChunk("tEXt", [.. "XML:com.adobe.xmp\0"u8, .. MetadataImages.XmpPacket(2)]))));
        Assert.Equal(PngOriented(6), Sanitize(PngWith(MetadataImages.PngChunk("eXIf", MetadataImages.Tiff(6)), Itxt(MetadataImages.XmpPacket(6), true))));
        Assert.Equal(PngPlain(), Sanitize(PngWith(Itxt(MetadataImages.XmpPacket(), true))));

        SanitizerRefuses(PngWith(MetadataImages.PngChunk("eXIf", MetadataImages.Tiff(6)), Itxt(MetadataImages.XmpPacket(8), true)));
        SanitizerRefuses(PngWith(Itxt("<broken"u8.ToArray(), false)));
        SanitizerRefuses(PngWith(MetadataImages.PngChunk("iTXt", [.. "XML:com.adobe.xmp\0"u8, 1, 0, 0, 0, 0x78, 0x9C, 0xFF, 0xFF])));   // corrupt zlib
        SanitizerRefuses(PngWith(Itxt(new byte[9 * 1024 * 1024], compressed: true)));                                                   // inflates past the bound
    }

    [Fact]
    public void Real_png_and_webp_fixtures_keep_their_orientation_and_lose_their_metadata()
    {
        foreach (var (name, orientation) in new[] { ("png_xmp_only.png", 8), ("png_exif6.png", 6) })
        {
            var clean = Sanitize(Fixture(name));
            var exif = MetadataImages.PngChunks(clean).Single(c => c.Type == "eXIf").Bytes;
            Assert.Equal(orientation, ImageSanitizer.ReadOrientation(exif.AsSpan(8, exif.Length - 12)));
            NoLeaks(clean);
        }

        var webp = Sanitize(Fixture("webp_xmp_only.webp"));
        var chunks = MetadataImages.WebpChunks(webp).ToList();
        Assert.Equal(MetadataImages.WebpChunk("EXIF", ImageSanitizer.OrientationOnlyTiff(8)), chunks[^1].Bytes);
        Assert.Equal(0x08, chunks[0].Bytes[8] & 0x0C);                                         // EXIF flag only
        NoLeaks(webp);
        SanitizerRefuses(Fixture("webp_exif_xmp.webp"));                                         // EXIF 6, XMP 8
        Assert.Equal(Fixture("webp_simple.webp"), Sanitize(Fixture("webp_simple.webp")));
    }

    [Fact]
    public void Simple_webp_and_gif_cannot_carry_an_xmp_orientation_so_one_is_refused()
    {
        SanitizerRefuses(MetadataImages.Riff(MetadataImages.Vp8L(), MetadataImages.WebpChunk("XMP ", MetadataImages.XmpPacket(6))));
        Assert.Equal(MetadataImages.Riff(MetadataImages.Vp8L()),
            Sanitize(MetadataImages.Riff(MetadataImages.Vp8L(), MetadataImages.WebpChunk("XMP ", MetadataImages.XmpPacket(1)))));

        byte[] Gif(params byte[][] extensions) =>
            [.. MetadataImages.GifHeader, .. extensions.SelectMany(e => e), .. MetadataImages.GifFrame(0x44), 0x3B];
        var plain = Gif();
        Assert.Equal(plain, Sanitize(Gif(MetadataImages.GifXmp())));
        Assert.Equal(plain, Sanitize(Gif(MetadataImages.GifXmp(1))));
        SanitizerRefuses(Gif(MetadataImages.GifXmp(6)));
        SanitizerRefuses(Gif([0x21, 0xFF, 0x0B, .. "XMP DataXMP"u8, (byte)MetadataImages.SecretBytes.Length, .. MetadataImages.SecretBytes, 0x00]));   // no magic trailer
    }
}
