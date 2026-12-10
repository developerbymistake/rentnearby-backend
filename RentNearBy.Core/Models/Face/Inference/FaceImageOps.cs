namespace RentNearBy.Core.Models.Face.Inference;

public static class FaceImageOps
{
    public static readonly FacePoint[] AlignTemplate112 =
    [
        new(38.2946f, 51.6963f), new(73.5318f, 51.5014f), new(56.0252f, 71.7366f), new(41.5493f, 92.3655f), new(70.7299f, 92.2041f),
    ];

    // With scale, both axes sample at that one scale (width and height are only the rounded output size).
    public static FaceImage ResizeBilinear(FaceImage src, int width, int height, float? scale = null)
    {
        var dst = new byte[width * height * 3];
        var sx = scale is { } s ? 1f / s : (float)src.Width / width;
        var sy = scale is { } t ? 1f / t : (float)src.Height / height;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                Sample(src, (x + 0.5f) * sx - 0.5f, (y + 0.5f) * sy - 0.5f, dst, (y * width + x) * 3);
        return new FaceImage(width, height, dst);
    }

    public static FaceImage CropScaled(FaceImage src, DetectedFace face, float scale, int size)
    {
        var (left, top, right, bottom) = ScaledBox(src.Width, src.Height, face, scale);
        var w = right - left + 1;
        var h = bottom - top + 1;
        var dst = new byte[size * size * 3];
        var sx = (float)w / size;
        var sy = (float)h / size;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                Sample(src, left + (x + 0.5f) * sx - 0.5f, top + (y + 0.5f) * sy - 0.5f, dst, (y * size + x) * 3);
        return new FaceImage(size, size, dst);
    }

    public static (int Left, int Top, int Right, int Bottom) ScaledBox(int srcW, int srcH, DetectedFace face, float scale)
    {
        var bw = Math.Max(face.Width, 1f);
        var bh = Math.Max(face.Height, 1f);
        scale = Math.Min((srcH - 1) / bh, Math.Min((srcW - 1) / bw, scale));
        var nw = bw * scale;
        var nh = bh * scale;
        var cx = face.X + bw / 2f;
        var cy = face.Y + bh / 2f;
        float lx = cx - nw / 2f, ly = cy - nh / 2f, rx = cx + nw / 2f, ry = cy + nh / 2f;
        if (lx < 0) { rx -= lx; lx = 0; }
        if (ly < 0) { ry -= ly; ly = 0; }
        if (rx > srcW - 1) { lx -= rx - (srcW - 1); rx = srcW - 1; }
        if (ry > srcH - 1) { ly -= ry - (srcH - 1); ry = srcH - 1; }
        return (Math.Max(0, (int)lx), Math.Max(0, (int)ly), Math.Min(srcW - 1, (int)rx), Math.Min(srcH - 1, (int)ry));
    }

    public static (float A, float B, float Tx, float Ty) FitSimilarity(IReadOnlyList<FacePoint> from, IReadOnlyList<FacePoint> to)
    {
        if (from.Count != to.Count || from.Count < 2) throw new ArgumentException("Need the same number (at least 2) of points.");
        var n = from.Count;
        float fmx = from.Average(p => p.X), fmy = from.Average(p => p.Y);
        float tmx = to.Average(p => p.X), tmy = to.Average(p => p.Y);
        double dot = 0, cross = 0, norm = 0;
        for (var i = 0; i < n; i++)
        {
            double px = from[i].X - fmx, py = from[i].Y - fmy, qx = to[i].X - tmx, qy = to[i].Y - tmy;
            dot += px * qx + py * qy;
            cross += px * qy - py * qx;
            norm += px * px + py * py;
        }
        if (norm < 1e-9) throw new ArgumentException("The points are all the same place.");
        var a = (float)(dot / norm);
        var b = (float)(cross / norm);
        return (a, b, tmx - (a * fmx - b * fmy), tmy - (b * fmx + a * fmy));
    }

    // zeroOutside: pixels outside the picture count as black (cv2.warpAffine, borderValue 0) instead of repeating the edge.
    public static FaceImage Align112(FaceImage src, IReadOnlyList<FacePoint> landmarks, bool zeroOutside = false)
    {
        const int size = 112;
        var (a, b, tx, ty) = FitSimilarity(landmarks, AlignTemplate112);
        var det = a * a + b * b;
        var dst = new byte[size * size * 3];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                float dx = x - tx, dy = y - ty;
                var sx = (a * dx + b * dy) / det;
                var sy = (-b * dx + a * dy) / det;
                if (zeroOutside) SampleZeroBorder(src, sx, sy, dst, (y * size + x) * 3);
                else Sample(src, sx, sy, dst, (y * size + x) * 3);
            }
        return new FaceImage(size, size, dst);
    }

    // CHW float tensor with raw 0..255 values (no mean, no scale): what YuNet, SFace and MiniFASNet all take, in BGR or RGB order.
    public static float[] ToChw(FaceImage image, bool bgr)
    {
        var plane = image.Width * image.Height;
        var t = new float[plane * 3];
        var c0 = bgr ? 2 : 0;
        var c2 = bgr ? 0 : 2;
        for (var i = 0; i < plane; i++)
        {
            t[i] = image.Rgb[i * 3 + c0];
            t[plane + i] = image.Rgb[i * 3 + 1];
            t[2 * plane + i] = image.Rgb[i * 3 + c2];
        }
        return t;
    }

    public static float[] L2Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += (double)x * x;
        var norm = (float)Math.Sqrt(sum);
        if (norm < 1e-12f) return v;
        var r = new float[v.Length];
        for (var i = 0; i < v.Length; i++) r[i] = v[i] / norm;
        return r;
    }

    public static float Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Embeddings must have the same length.");
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++) { dot += (double)a[i] * b[i]; na += (double)a[i] * a[i]; nb += (double)b[i] * b[i]; }
        return na < 1e-12 || nb < 1e-12 ? 0f : (float)(dot / Math.Sqrt(na * nb));
    }

    private static void SampleZeroBorder(FaceImage src, float fx, float fy, byte[] dst, int o)
    {
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float wx = fx - x0, wy = fy - y0;
        float At(int x, int y, int c) => x < 0 || y < 0 || x >= src.Width || y >= src.Height ? 0f : src.Rgb[(y * src.Width + x) * 3 + c];
        for (var c = 0; c < 3; c++)
        {
            var top = At(x0, y0, c) * (1 - wx) + At(x0 + 1, y0, c) * wx;
            var bot = At(x0, y0 + 1, c) * (1 - wx) + At(x0 + 1, y0 + 1, c) * wx;
            dst[o + c] = (byte)Math.Clamp(top * (1 - wy) + bot * wy + 0.5f, 0, 255);
        }
    }

    private static void Sample(FaceImage src, float fx, float fy, byte[] dst, int o)
    {
        fx = Math.Clamp(fx, 0, src.Width - 1);
        fy = Math.Clamp(fy, 0, src.Height - 1);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, src.Width - 1), y1 = Math.Min(y0 + 1, src.Height - 1);
        float wx = fx - x0, wy = fy - y0;
        for (var c = 0; c < 3; c++)
        {
            var top = src.Rgb[(y0 * src.Width + x0) * 3 + c] * (1 - wx) + src.Rgb[(y0 * src.Width + x1) * 3 + c] * wx;
            var bot = src.Rgb[(y1 * src.Width + x0) * 3 + c] * (1 - wx) + src.Rgb[(y1 * src.Width + x1) * 3 + c] * wx;
            dst[o + c] = (byte)Math.Clamp(top * (1 - wy) + bot * wy + 0.5f, 0, 255);
        }
    }
}
