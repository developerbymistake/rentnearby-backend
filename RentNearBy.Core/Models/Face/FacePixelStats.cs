using RentNearBy.Core.Models.Face.Inference;

namespace RentNearBy.Core.Models.Face;

public static class FacePixelStats
{
    public static FrameReading Read(FaceImage image, IReadOnlyList<DetectedFace> faces)
    {
        var gray = Gray(image);
        var (x0, y0, x1, y1) = Region(image, faces);
        return new FrameReading(
            image.Width, image.Height,
            LaplacianVariance(gray, image.Width, x0, y0, x1, y1),
            MeanGray(gray, image.Width, x0, y0, x1, y1),
            ScreenSignal(gray, image.Width, x0, y0, x1, y1),
            DifferenceHash(gray, image.Width, image.Height),
            faces);
    }

    public static float[] Gray(FaceImage image)
    {
        var gray = new float[image.Width * image.Height];
        var rgb = image.Rgb;
        for (var i = 0; i < gray.Length; i++) gray[i] = (rgb[i * 3] * 299f + rgb[i * 3 + 1] * 587f + rgb[i * 3 + 2] * 114f) / 1000f;
        return gray;
    }

    public static (int X0, int Y0, int X1, int Y1) Region(FaceImage image, IReadOnlyList<DetectedFace> faces)
    {
        if (faces.Count == 0) return (0, 0, image.Width, image.Height);
        var f = faces.OrderByDescending(x => x.Width * x.Height).First();
        var x0 = Math.Clamp((int)f.X, 0, image.Width - 3);
        var y0 = Math.Clamp((int)f.Y, 0, image.Height - 3);
        var x1 = Math.Clamp((int)(f.X + f.Width), x0 + 3, image.Width);
        var y1 = Math.Clamp((int)(f.Y + f.Height), y0 + 3, image.Height);
        return (x0, y0, x1, y1);
    }

    public static float MeanGray(float[] gray, int width, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++) sum += gray[y * width + x];
        return (float)(sum / Math.Max(1, (x1 - x0) * (y1 - y0)));
    }

    public static float LaplacianVariance(float[] gray, int width, int x0, int y0, int x1, int y1)
    {
        double sum = 0, sumSq = 0;
        var n = 0;
        for (var y = y0 + 1; y < y1 - 1; y++)
            for (var x = x0 + 1; x < x1 - 1; x++)
            {
                var i = y * width + x;
                var l = gray[i - 1] + gray[i + 1] + gray[i - width] + gray[i + width] - 4 * gray[i];
                sum += l;
                sumSq += l * l;
                n++;
            }
        if (n == 0) return 0f;
        var mean = sum / n;
        return (float)(sumSq / n - mean * mean);
    }

    public static ulong DifferenceHash(float[] gray, int width, int height)
    {
        const int cols = 9, rows = 8;
        var cell = new float[cols * rows];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                int xa = c * width / cols, xb = Math.Max(xa + 1, (c + 1) * width / cols);
                int ya = r * height / rows, yb = Math.Max(ya + 1, (r + 1) * height / rows);
                double sum = 0;
                var n = 0;
                for (var y = ya; y < Math.Min(yb, height); y++)
                    for (var x = xa; x < Math.Min(xb, width); x++)
                    {
                        sum += gray[y * width + x];
                        n++;
                    }
                cell[r * cols + c] = n == 0 ? 0f : (float)(sum / n);
            }
        ulong hash = 0;
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols - 1; c++)
                if (cell[r * cols + c] > cell[r * cols + c + 1]) hash |= 1UL << (r * (cols - 1) + c);
        return hash;
    }

    public static float ScreenSignal(float[] gray, int width, int x0, int y0, int x1, int y1)
    {
        var glare = Glare(gray, width, x0, y0, x1, y1);
        var periodic = Periodic(gray, width, x0, y0, x1, y1);
        return Math.Max(glare, periodic);
    }

    private static float Glare(float[] gray, int width, int x0, int y0, int x1, int y1)
    {
        var bright = 0;
        var total = Math.Max(1, (x1 - x0) * (y1 - y0));
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                if (gray[y * width + x] >= 250f) bright++;
        return Math.Clamp(bright / (float)total / 0.05f, 0f, 1f);
    }

    private static float Periodic(float[] gray, int width, int x0, int y0, int x1, int y1)
    {
        const int maxLag = 10, minLag = 3;
        var w = x1 - x0 - 1;
        if (w < maxLag * 3) return 0f;
        var rows = Math.Min(32, y1 - y0);
        var scores = new List<float>(rows);
        var row = new float[w];
        for (var s = 0; s < rows; s++)
        {
            var y = y0 + (int)((long)s * (y1 - y0) / rows);
            // High-pass first: a smooth gradient autocorrelates at every lag and must not read as a pattern.
            double mean = 0;
            for (var x = 0; x < w; x++) mean += row[x] = gray[y * width + x0 + x + 1] - gray[y * width + x0 + x];
            mean /= w;
            double variance = 0;
            for (var x = 0; x < w; x++)
            {
                row[x] -= (float)mean;
                variance += row[x] * row[x];
            }
            if (variance < 1e-3 * w) continue;
            var peak = 0.0;
            for (var lag = minLag; lag <= maxLag; lag++)
            {
                double acc = 0;
                for (var x = 0; x + lag < w; x++) acc += row[x] * row[x + lag];
                peak = Math.Max(peak, acc / variance);
            }
            scores.Add((float)Math.Clamp((peak - 0.3) / 0.5, 0, 1));
        }
        if (scores.Count == 0) return 0f;
        scores.Sort();
        return scores[scores.Count / 2];
    }
}
