using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Infrastructure.Services.FaceModels;

public static class YuNetDecoder
{
    public static readonly int[] Strides = [8, 16, 32];

    public sealed record Head(float[] Cls, float[] Obj, float[] Bbox, float[] Kps);

    // heads in the order of Strides; coordinates are in model-input pixels (size x size).
    public static List<DetectedFace> Decode(IReadOnlyList<Head> heads, int size, float scoreThreshold, float nmsThreshold, int maxFaces)
    {
        var found = new List<DetectedFace>();
        for (var h = 0; h < Strides.Length; h++)
        {
            var stride = Strides[h];
            var cols = size / stride;
            var rows = size / stride;
            var head = heads[h];
            if (head.Cls.Length < rows * cols || head.Obj.Length < rows * cols || head.Bbox.Length < rows * cols * 4 || head.Kps.Length < rows * cols * 10)
                throw new FaceModelException("Detector output has an unexpected size.");
            for (var r = 0; r < rows; r++)
                for (var c = 0; c < cols; c++)
                {
                    var i = r * cols + c;
                    var score = MathF.Sqrt(Math.Clamp(head.Cls[i], 0f, 1f) * Math.Clamp(head.Obj[i], 0f, 1f));
                    if (score < scoreThreshold) continue;
                    var cx = (c + head.Bbox[i * 4]) * stride;
                    var cy = (r + head.Bbox[i * 4 + 1]) * stride;
                    var w = MathF.Exp(head.Bbox[i * 4 + 2]) * stride;
                    var hh = MathF.Exp(head.Bbox[i * 4 + 3]) * stride;
                    var pts = new FacePoint[5];
                    for (var n = 0; n < 5; n++) pts[n] = new FacePoint((head.Kps[i * 10 + 2 * n] + c) * stride, (head.Kps[i * 10 + 2 * n + 1] + r) * stride);
                    found.Add(new DetectedFace(cx - w / 2f, cy - hh / 2f, w, hh, score, pts));
                }
        }
        return Nms(found, nmsThreshold, maxFaces);
    }

    public static List<DetectedFace> Nms(List<DetectedFace> faces, float iouThreshold, int maxFaces)
    {
        var kept = new List<DetectedFace>();
        foreach (var f in faces.OrderByDescending(f => f.Score))
        {
            if (kept.Any(k => Iou(k, f) > iouThreshold)) continue;
            kept.Add(f);
            if (kept.Count >= maxFaces) break;
        }
        return kept;
    }

    public static float Iou(DetectedFace a, DetectedFace b)
    {
        var ix = Math.Max(0f, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var iy = Math.Max(0f, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var inter = ix * iy;
        var union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0f ? 0f : inter / union;
    }

    public static DetectedFace ToSource(DetectedFace f, float scaleX, float scaleY) => new(
        f.X * scaleX, f.Y * scaleY, f.Width * scaleX, f.Height * scaleY, f.Score,
        f.Landmarks.Select(p => new FacePoint(p.X * scaleX, p.Y * scaleY)).ToArray());
}
