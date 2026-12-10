using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace RentNearBy.Infrastructure.Services.PhotoSafety;

public interface IPhotoSafetyModel : IDisposable
{
    PhotoSafetyManifest Manifest { get; }
    // One picture as 1x3xNxN (planar RGB, normalised) in, one logit per class out.
    float[] Logits(float[] chw, CancellationToken ct);
}

public sealed record PhotoSafetyManifest(string Name, string Version, string File, string Sha256, int InputSize, float[] Mean, float[] Std, string[] Classes)
{
    private static readonly string[] ExpectedClasses = ["neutral", "low", "medium", "high"];

    public static PhotoSafetyManifest Parse(string json)
    {
        var m = JsonSerializer.Deserialize<PhotoSafetyManifest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The manifest is empty.");
        if (string.IsNullOrWhiteSpace(m.File) || m.File != Path.GetFileName(m.File)) throw new InvalidDataException("The manifest file name is not valid.");
        if (m.Sha256 is not { Length: 64 }) throw new InvalidDataException("The manifest sha256 is not valid.");
        if (m.InputSize is < 32 or > 1024) throw new InvalidDataException("The manifest input size is not valid.");
        if (m.Mean is not { Length: 3 } || m.Std is not { Length: 3 } || m.Std.Any(v => v <= 0)) throw new InvalidDataException("The manifest mean or std is not valid.");
        // The score reads positions 2 and 3, so the order is part of the contract.
        if (m.Classes is null || !m.Classes.SequenceEqual(ExpectedClasses)) throw new InvalidDataException("The manifest classes must be neutral, low, medium, high.");
        return m;
    }
}

// The same preprocessing as the model's PyTorch config: bicubic squash to NxN (no crop), then mean / std per channel.
public static class PhotoSafetyInput
{
    public static float[] From(Stream jpeg, PhotoSafetyManifest m)
    {
        using var image = Image.Load<Rgb24>(new SixLabors.ImageSharp.Formats.DecoderOptions { Configuration = PhotoService.DecodeConfiguration, MaxFrames = 1 }, jpeg);
        var size = m.InputSize;
        image.Mutate(x => x.Resize(new ResizeOptions { Size = new Size(size, size), Mode = ResizeMode.Stretch, Sampler = KnownResamplers.Bicubic }));
        var tensor = new float[3 * size * size];
        var plane = size * size;
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < size; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < size; x++)
                {
                    var at = y * size + x;
                    var p = row[x];
                    tensor[at] = (p.R / 255f - m.Mean[0]) / m.Std[0];
                    tensor[plane + at] = (p.G / 255f - m.Mean[1]) / m.Std[1];
                    tensor[2 * plane + at] = (p.B / 255f - m.Mean[2]) / m.Std[2];
                }
            }
        });
        return tensor;
    }
}

public sealed class OnnxPhotoSafetyModel : IPhotoSafetyModel
{
    private readonly InferenceSession _session;
    private readonly string _input;

    private OnnxPhotoSafetyModel(InferenceSession session, PhotoSafetyManifest manifest)
    {
        _session = session;
        _input = session.InputMetadata.Keys.First();
        Manifest = manifest;
    }

    public PhotoSafetyManifest Manifest { get; }

    // Reads photo_safety.json, checks the sha256 of the model file, opens the session once.
    public static OnnxPhotoSafetyModel Load(string dir, int threads)
    {
        var manifestPath = Path.Combine(dir, PhotoSafetyOptions.ManifestFileName);
        if (!System.IO.File.Exists(manifestPath)) throw new InvalidDataException($"{PhotoSafetyOptions.ManifestFileName} was not found in the model folder.");
        var manifest = PhotoSafetyManifest.Parse(System.IO.File.ReadAllText(manifestPath));
        var path = Path.Combine(dir, manifest.File);
        if (!System.IO.File.Exists(path)) throw new InvalidDataException("The model file is missing.");
        using (var stream = System.IO.File.OpenRead(path))
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The model file does not match its sha256 in {PhotoSafetyOptions.ManifestFileName}.");

        using var options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        return new OnnxPhotoSafetyModel(new InferenceSession(path, options), manifest);
    }

    public float[] Logits(float[] chw, CancellationToken ct)
    {
        using var run = new RunOptions();
        // A cancelled token stops the native run between two operators.
        using var stop = ct.Register(() => run.Terminate = true);
        ct.ThrowIfCancellationRequested();
        var input = NamedOnnxValue.CreateFromTensor(_input, new DenseTensor<float>(chw, [1, 3, Manifest.InputSize, Manifest.InputSize]));
        using var output = _session.Run([input], _session.OutputMetadata.Keys.ToArray(), run);
        var logits = output[0].AsEnumerable<float>().ToArray();
        if (logits.Length != Manifest.Classes.Length) throw new InvalidDataException("The model gave an unexpected number of classes.");
        return logits;
    }

    public void Dispose() => _session.Dispose();
}
