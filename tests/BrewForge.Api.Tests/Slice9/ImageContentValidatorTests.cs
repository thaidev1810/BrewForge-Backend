using BrewForge.Domain.Common;
using BrewForge.Infrastructure.Files;
using System.Buffers.Binary;
using System.IO.Compression;

namespace BrewForge.Api.Tests.Slice9;

public sealed class ImageContentValidatorTests
{
    [Theory]
    [InlineData("png")]
    [InlineData("jpg")]
    [InlineData("webp")]
    [InlineData("gif")]
    public void Actual_supported_images_decode_without_closing_the_callers_stream(string extension)
    {
        using var content = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-audit." + extension));
        new ImageContentValidator().Validate(content, CancellationToken.None);
        Assert.True(content.CanRead);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(33)]
    [InlineData(80)]
    public void A_valid_signature_is_insufficient_when_pixels_cannot_decode(int length)
    {
        var picture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-audit.png"));
        using var content = new MemoryStream(picture[..length]);
        Assert.Throws<DomainException>(() => new ImageContentValidator().Validate(content, CancellationToken.None));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpg")]
    [InlineData("webp")]
    [InlineData("gif")]
    public void A_truncated_supported_image_does_not_count_as_decodable(string extension)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-audit." + extension));
        using var content = new MemoryStream(bytes[..(bytes.Length / 2)]);
        Assert.Throws<DomainException>(() => new ImageContentValidator().Validate(content, CancellationToken.None));
    }

    [Fact]
    public void Highly_compressed_complete_png_is_rejected_by_pixel_budget_before_bitmap_allocation()
    {
        // A genuine25M-pixel grayscale PNG, streamed into zlib one reused scanline at a time.
        // Compressed bytes are tiny; neither the test nor validator allocates25M pixels.
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var row = new byte[5001];
            for (var line = 0; line < 5000; line++) zlib.Write(row);
        }
        using var png = new MemoryStream();
        png.Write([137,80,78,71,13,10,26,10]);
        var header = new byte[13]; BinaryPrimitives.WriteUInt32BigEndian(header, 5000); BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 5000); header[8] = 8;
        void Chunk(string type, byte[] data)
        {
            Span<byte> number = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length); png.Write(number);
            var name = System.Text.Encoding.ASCII.GetBytes(type); png.Write(name); png.Write(data);
            uint crc = uint.MaxValue;
            foreach (var value in name.Concat(data)) { crc ^= value; for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xedb88320u ^ (crc >> 1) : crc >> 1; }
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc); png.Write(number);
        }
        Chunk("IHDR", header); Chunk("IDAT", compressed.ToArray()); Chunk("IEND", []);
        Assert.True(png.Length < 5 * 1024 * 1024);
        png.Position = 0;
        var error = Assert.Throws<DomainException>(() => new ImageContentValidator().Validate(png, CancellationToken.None));
        Assert.Contains(error.Details, detail => detail.Issue == "decoded image exceeds pixel or frame limits");
    }
}
