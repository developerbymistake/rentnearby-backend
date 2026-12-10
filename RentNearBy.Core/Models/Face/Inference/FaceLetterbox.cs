namespace RentNearBy.Core.Models.Face.Inference;

// A picture fitted into the detector's square input: one scale for both axes, content top-left, right and bottom padded with 0
// (colour and side as OpenCV FaceDetectorYN pads).
public sealed record FaceLetterbox(FaceImage Input, float Scale)
{
    public static FaceLetterbox Fit(FaceImage src, int inputSize, float shrink = 1f)
    {
        var scale = (float)inputSize / Math.Max(src.Width, src.Height) * shrink;
        var width = Math.Clamp((int)MathF.Round(src.Width * scale, MidpointRounding.AwayFromZero), 1, inputSize);
        var height = Math.Clamp((int)MathF.Round(src.Height * scale, MidpointRounding.AwayFromZero), 1, inputSize);
        var content = FaceImageOps.ResizeBilinear(src, width, height, scale);
        var dst = new byte[inputSize * inputSize * 3];
        for (var y = 0; y < height; y++)
            Array.Copy(content.Rgb, y * width * 3, dst, y * inputSize * 3, width * 3);
        return new FaceLetterbox(new FaceImage(inputSize, inputSize, dst), scale);
    }

    public DetectedFace ToSource(DetectedFace f) => new(
        f.X / Scale, f.Y / Scale, f.Width / Scale, f.Height / Scale, f.Score,
        f.Landmarks.Select(p => new FacePoint(p.X / Scale, p.Y / Scale)).ToArray());

    // detect works in input pixels. YuNet finds faces of about 10 to 300 px of its input (opencv_zoo README), so when the first run finds
    // nothing it runs once more on the picture shrunk by retryShrink (1 = no second run).
    public static IReadOnlyList<DetectedFace> Detect(FaceImage src, int inputSize, float retryShrink, Func<FaceImage, IReadOnlyList<DetectedFace>> detect)
    {
        var box = Fit(src, inputSize);
        var faces = detect(box.Input);
        if (faces.Count == 0 && retryShrink < 1f)
        {
            box = Fit(src, inputSize, retryShrink);
            faces = detect(box.Input);
        }
        return faces.Select(box.ToSource).ToList();
    }
}
