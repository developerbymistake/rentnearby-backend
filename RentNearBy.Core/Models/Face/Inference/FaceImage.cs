namespace RentNearBy.Core.Models.Face.Inference;

public sealed class FaceImage
{
    public FaceImage(int width, int height, byte[] rgb)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "Image size must be positive.");
        if (rgb.Length != checked(width * height * 3)) throw new ArgumentException("Pixel buffer does not match the size.", nameof(rgb));
        Width = width;
        Height = height;
        Rgb = rgb;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; }
}

public readonly record struct FacePoint(float X, float Y);

// Box in source pixels plus the five YuNet landmarks: right eye, left eye, nose, right mouth corner, left mouth corner
// (right/left as seen in the picture, the order the SFace alignment template expects).
public sealed record DetectedFace(float X, float Y, float Width, float Height, float Score, IReadOnlyList<FacePoint> Landmarks);

public sealed record SpoofScore(float Live, int ModelCount);
