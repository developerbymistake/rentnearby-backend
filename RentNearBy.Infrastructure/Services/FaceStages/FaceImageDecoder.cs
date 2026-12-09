using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Face.Inference;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace RentNearBy.Infrastructure.Services.FaceStages;

public sealed class FaceImageDecoder : IFaceImageDecoder
{
    public const long MaxPixels = 36_000_000;

    public FaceImage Decode(byte[] jpeg, int maxEdgePx)
    {
        try
        {
            return DecodeCore(jpeg, maxEdgePx);
        }
        // Decoding is pure work on the bytes: whatever the decoder throws for them (format, unsupported colour space, a bug on a crafted file) is a property of the picture. Only OutOfMemory may be transient.
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            throw new FaceImageInvalidException(ex.GetType().Name);
        }
    }

    private static FaceImage DecodeCore(byte[] jpeg, int maxEdgePx)
    {
        if (!FaceRules.TryJpegSize(jpeg, out var width, out var height) || (long)width * height > MaxPixels) throw new FaceImageInvalidException("header");
        using var image = Image.Load<Rgb24>(jpeg);
        image.Mutate(x =>
        {
            x.AutoOrient();
            if (Math.Max(image.Width, image.Height) > maxEdgePx)
                x.Resize(new ResizeOptions { Size = new Size(maxEdgePx, maxEdgePx), Mode = ResizeMode.Max });
        });
        var rgb = new byte[image.Width * image.Height * 3];
        image.CopyPixelDataTo(rgb);
        return new FaceImage(image.Width, image.Height, rgb);
    }
}

public sealed class FaceImageInvalidException(string why) : InvalidOperationException($"Picture cannot be used: {why}.");
