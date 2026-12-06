using BrewForge.Application.Abstractions;
using BrewForge.Domain.Common;
using SkiaSharp;

namespace BrewForge.Infrastructure.Files;

/// <summary>Decode before storage. Compressed input is already capped at 5 MiB by the caller.</summary>
public sealed class ImageContentValidator : IImageContentValidator
{
    public const long MaxFramePixels = 16 * 1024 * 1024;
    public const long MaxTotalPixels = 64 * 1024 * 1024;
    public const int MaxFrames = 256;

    public void Validate(Stream content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new SKManagedStream(content, disposeManagedStream: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null) throw InvalidImage();
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        var pixels = (long)width * height;
        var frames = Math.Max(1, codec.FrameCount);
        if (width <= 0 || height <= 0 || pixels > MaxFramePixels || frames > MaxFrames || pixels * frames > MaxTotalPixels)
            throw DomainException.Validation("The decoded image is too large.", new ErrorDetail("file", "decoded image exceeds pixel or frame limits"));
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() == IntPtr.Zero) throw InvalidImage();
        for (var frame = 0; frame < frames; frame++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new SKCodecOptions(frame) { PriorFrame = frame - 1 };
            if (codec.GetPixels(info, bitmap.GetPixels(), options) != SKCodecResult.Success) throw InvalidImage();
        }
    }

    private static DomainException InvalidImage() => DomainException.Validation(
        "The image is incomplete or cannot be decoded.", new ErrorDetail("file", "must contain a complete, decodable image"));
}
