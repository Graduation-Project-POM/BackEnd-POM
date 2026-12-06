using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;

namespace MIO2.Tests.Infrastructure;

/// <summary>Small, structurally complete synthetic images (no real pictures) and helpers to send them.</summary>
public static class TestImages
{
    /// <summary>
    /// PNG, or APNG when <paramref name="animatedFrames"/> is set: acTL announces
    /// <paramref name="declaredFrames"/> (default <paramref name="frames"/>) and <paramref name="frames"/>
    /// fcTL chunks follow (the first before IDAT, the others each with an fdAT chunk).
    /// </summary>
    /// <summary>A 2x2 PNG whose IDAT holds the given bytes verbatim (checksums correct, payload not zlib).</summary>
    public static byte[] PngWithRawIdat(byte[] idat)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, 2u);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), 2u);
        ihdr[8] = 8; ihdr[9] = 2;
        Chunk(output, "IHDR", ihdr);
        Chunk(output, "IDAT", idat);
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    public static byte[] Png(int width = 2, int height = 2, bool animatedFrames = false, int frames = 1,
        int? declaredFrames = null, int? frameWidth = null, int? frameHeight = null)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8; ihdr[9] = 2; // 8-bit RGB
        Chunk(output, "IHDR", ihdr);
        if (animatedFrames)
        {
            var actl = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(actl, (uint)(declaredFrames ?? frames));
            Chunk(output, "acTL", actl);
            if (frames > 0) Chunk(output, "fcTL", Fctl(0, frameWidth ?? width, frameHeight ?? height));
        }
        // Pixel data only for small images; larger declared sizes keep a tiny (not decodable) body —
        // the server never decodes pixels.
        byte[] raw = width > 0 && height > 0 && (long)width * height <= 4096 ? new byte[height * (1 + width * 3)] : new byte[16];
        using (var compressed = new MemoryStream())
        {
            using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
            Chunk(output, "IDAT", compressed.ToArray());
        }
        if (animatedFrames)
        {
            for (var i = 1; i < frames; i++)
            {
                Chunk(output, "fcTL", Fctl(2 * i - 1, frameWidth ?? width, frameHeight ?? height));
                var fdat = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(fdat, (uint)(2 * i));
                Chunk(output, "fdAT", fdat);
            }
        }
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte[] Fctl(int sequence, int width, int height)
    {
        var f = new byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(f, (uint)sequence);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(8), (uint)height);
        f[20] = 0; f[21] = 10; f[22] = 0; f[23] = 100;       // delay 10/100 s
        return f;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        var typeAndData = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        s.Write(typeAndData);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(typeAndData));
        s.Write(crc);
    }

    private static uint Crc(byte[] bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFFu;
    }

    public static byte[] Jpeg(int width = 2, int height = 2)
    {
        var b = new List<byte> { 0xFF, 0xD8 };
        b.AddRange([0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        b.AddRange([0xFF, 0xC0, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00]);
        b.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        b.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56]); // entropy-coded bytes with a stuffed 0xFF
        b.AddRange([0xFF, 0xD9]);
        return b.ToArray();
    }

    public static byte[] Gif(int width = 2, int height = 2, int frames = 1, int? frameWidth = null, int? frameHeight = null)
    {
        var fw = frameWidth ?? width;
        var fh = frameHeight ?? height;
        var b = new List<byte>();
        b.AddRange("GIF89a"u8.ToArray());
        b.AddRange([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0x80, 0, 0]);
        b.AddRange([0, 0, 0, 255, 255, 255]); // 2-colour table
        for (var i = 0; i < frames; i++)
        {
            b.AddRange([0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00]);
            b.AddRange([0x2C, 0, 0, 0, 0, (byte)fw, (byte)(fw >> 8), (byte)fh, (byte)(fh >> 8), 0x00]);
            b.AddRange([0x02, 0x02, 0x44, 0x01, 0x00]);
        }
        b.Add(0x3B);
        return b.ToArray();
    }

    public static byte[] WebP(int width = 2, int height = 2) => Riff(Vp8L(width, height));

    /// <summary>Extended (VP8X) still WebP whose canvas and bitstream sizes may differ.</summary>
    public static byte[] WebPExtended(int canvasWidth, int canvasHeight, int bitstreamWidth, int bitstreamHeight) =>
        Riff([.. Vp8X(canvasWidth, canvasHeight, animated: false), .. Vp8L(bitstreamWidth, bitstreamHeight)]);

    /// <summary>Animated WebP: VP8X + ANIM + <paramref name="frames"/> ANMF chunks, each wrapping a VP8L bitstream.</summary>
    public static byte[] WebPAnimated(int width, int height, int frames, int? frameWidth = null, int? frameHeight = null,
        int? bitstreamWidth = null, int? bitstreamHeight = null)
    {
        var fw = frameWidth ?? width;
        var fh = frameHeight ?? height;
        var all = new List<byte>(Vp8X(width, height, animated: true));
        all.AddRange(ChunkLE("ANIM", [0, 0, 0, 0, 0, 0]));
        for (var i = 0; i < frames; i++)
        {
            var header = new byte[16];
            Write24(header, 6, fw - 1);
            Write24(header, 9, fh - 1);
            Write24(header, 12, 100);                          // duration
            all.AddRange(ChunkLE("ANMF", [.. header, .. Vp8L(bitstreamWidth ?? fw, bitstreamHeight ?? fh)]));
        }
        return Riff(all);
    }

    private static byte[] Vp8X(int width, int height, bool animated)
    {
        var body = new byte[10];
        body[0] = (byte)(animated ? 0x02 : 0x00);
        Write24(body, 4, width - 1);
        Write24(body, 7, height - 1);
        return ChunkLE("VP8X", body);
    }

    private static byte[] Vp8L(int width, int height)
    {
        var body = new byte[5 + 4];
        body[0] = 0x2F;
        var bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), bits);
        return ChunkLE("VP8L", body);
    }

    private static void Write24(byte[] b, int at, int value)
    {
        b[at] = (byte)value; b[at + 1] = (byte)(value >> 8); b[at + 2] = (byte)(value >> 16);
    }

    private static byte[] ChunkLE(string fourCc, byte[] body)
    {
        var chunk = new List<byte>(Encoding.ASCII.GetBytes(fourCc));
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)body.Length);
        chunk.AddRange(size);
        chunk.AddRange(body);
        if (body.Length % 2 == 1) chunk.Add(0);
        return chunk.ToArray();
    }

    private static byte[] Riff(IReadOnlyCollection<byte> chunk)
    {
        var riff = new List<byte>();
        riff.AddRange("RIFF"u8.ToArray());
        var total = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(total, (uint)(4 + chunk.Count));
        riff.AddRange(total);
        riff.AddRange("WEBP"u8.ToArray());
        riff.AddRange(chunk);
        return riff.ToArray();
    }

    public static MultipartFormDataContent Form(byte[] content, string fileName, string? contentType = "image/png", string field = "file")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        if (contentType != null) file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, field, fileName);
        return form;
    }
}
