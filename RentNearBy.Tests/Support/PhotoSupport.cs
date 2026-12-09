using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Photos;

namespace RentNearBy.Tests.Support;

// The photo-list services of the handlers, built by hand around a context and a fake photo service.
public static class PhotoSupport
{
    public static CloudinaryDeletionQueue Queue(ApplicationDbContext db, IPhotoService photos)
        => new(db, photos, NullLogger<CloudinaryDeletionQueue>.Instance);

    public static UserPhotosService Service(ApplicationDbContext db, IPhotoService photos)
        => new(db, Queue(db, photos), NullLogger<UserPhotosService>.Instance);
}
