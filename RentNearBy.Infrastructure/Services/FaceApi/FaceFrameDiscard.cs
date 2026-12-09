using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Infrastructure.Services.FacePhotos;

namespace RentNearBy.Infrastructure.Services.FaceApi;

public sealed class FaceFrameDiscard(FaceDeletionQueue queue) : IFaceFrameDiscard
{
    public Task DiscardAsync(IReadOnlyCollection<string> paths) => queue.DiscardAsync(paths);
}
