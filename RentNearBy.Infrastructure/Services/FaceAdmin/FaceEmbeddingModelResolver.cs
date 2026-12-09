using Microsoft.Extensions.Options;
using RentNearBy.Core.Models.Face;
using RentNearBy.Infrastructure.Services.FaceModels;

namespace RentNearBy.Infrastructure.Services.FaceAdmin;

public sealed record FaceModelNames(string ModelVersion, string EmbeddingModel);

// The names of the CURRENT model set without opening any ONNX file (the API process never loads a model): the manifest (models.json) next to the files, or the
// fake set's fixed names. Null = not knowable on this host; the approve then answers 503 and writes nothing (never a guessed name).
public interface IFaceEmbeddingModelResolver
{
    FaceModelNames? Current();
}

public sealed class FaceEmbeddingModelResolver(IOptions<FaceModelOptions> options) : IFaceEmbeddingModelResolver
{
    public FaceModelNames? Current()
    {
        var o = options.Value;
        if (o.UseFake)
        {
            var fake = new FakeFaceModels().AsSet();
            return new FaceModelNames(fake.ModelVersion, fake.EmbeddingModel);
        }
        try
        {
            var path = Path.Combine(o.ResolvedDir(), FaceModelOptions.ManifestFileName);
            if (string.IsNullOrWhiteSpace(o.ResolvedDir()) || !File.Exists(path)) return null;
            var manifest = FaceModelManifest.Parse(File.ReadAllText(path));
            return new FaceModelNames(manifest.ModelVersion(), manifest.EmbeddingModel());
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
