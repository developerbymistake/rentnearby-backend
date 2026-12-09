using System.Reflection;
using System.Text.RegularExpressions;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Regression;

// CONTRACT_BACKEND (card photos) R6: every stored photo path has a known cleanup. A new path column fails here until its cleanup is listed.
public class PhotoPathGuardTests
{
    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    [Fact]
    public void Every_photo_path_column_is_known()
    {
        var found = typeof(TaxiListing).Assembly.GetTypes()
            .Where(t => t.IsClass && t.Namespace?.StartsWith("RentNearBy.Core.Entities", StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.PropertyType == typeof(string) && p.Name.EndsWith("Path", StringComparison.Ordinal))
                .Select(p => $"{t.Name}.{p.Name}"))
            .ToHashSet();
        Assert.Equal(
            new HashSet<string>
            {
                "StayPhoto.FilePath", "TaxiPhoto.FilePath", "TaxiListing.PlatePhotoPath", "TaxiListing.DisplayPhotoPath", "DistrictBanner.ImageFilePath",
                "User.ProfilePhotoPath", "StayQuoteProfile.LogoPath", "StayQuoteProfile.SignaturePath",
                "UserPhoto.FilePath", "CloudinaryDeletion.Path", "FaceVerification.SelfiePath",
            },
            found);
    }

    [Fact]
    public void Listing_photo_uploads_use_the_listing_prefix()
    {
        foreach (var (file, ids) in new[] { ("TaxiHandlers.cs", @"taxi\.Id|taxiId|owned\.Id"), ("StayHandlers.cs", @"stay\.Id|stayId") })
        {
            var calls = Regex.Matches(Src("RentNearBy.Api", "Handlers", file), @"SavePhotoAsync\(([^;]*)\);").Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(calls);
            Assert.All(calls, args => Assert.Matches($@",\s*userId,\s*({ids})\s*$", args));
        }
        // owned.Id is only the caller's own taxi: OwnedTaxiAsync filters by the caller's userId.
        var taxi = Src("RentNearBy.Api", "Handlers", "TaxiHandlers.cs");
        Assert.Contains("var owned = await OwnedTaxiAsync(db, userId);", taxi);
        Assert.Contains(".Where(t => t.UserId == userId && !t.IsDeleted)", taxi[taxi.IndexOf("Task<OwnedTaxi?> OwnedTaxiAsync(", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void Removal_paths_call_the_prefix_delete()
    {
        var removal = Src("RentNearBy.Api", "Handlers", "Owner", "ListingRemoval.cs");
        Assert.Equal(2, Regex.Matches(removal, @"DeleteListingPhotosBestEffortAsync\(").Count);
        Assert.Contains("DeleteListingPhotosBestEffortAsync(stay.UserId, [stay.Id])", removal);
        Assert.Contains("DeleteListingPhotosBestEffortAsync(taxi.UserId, [taxi.Id])", removal);
        Assert.Contains("DeleteAllUserPhotosBestEffortAsync(userId)", Src("RentNearBy.Infrastructure", "Services", "AccountDeletionService.cs"));
        Assert.Contains("DeleteListingPhotosBestEffortAsync(", Src("RentNearBy.Api", "Handlers", "RoleHandlers.cs"));
        Assert.Contains("DeleteListingPhotosBestEffortAsync(", Src("RentNearBy.Api", "Handlers", "AdminRoleHandlers.cs"));
    }

    // The profile picture lives inside the account-deletion prefix (bakhli/user_{id}/), outside every listing prefix.
    [Fact]
    public void Profile_photo_uses_the_user_prefix_and_account_deletion_removes_it()
    {
        var photo = Src("RentNearBy.Infrastructure", "Services", "PhotoService.cs");
        Assert.Contains("bakhli/user_{userId}/profile/", photo);
        Assert.Contains("DeleteAllUserPhotosBestEffortAsync(userId)", Src("RentNearBy.Infrastructure", "Services", "AccountDeletionService.cs"));
    }

    [Fact]
    public void Taxi_soft_delete_clears_every_photo_column()
    {
        var removal = Src("RentNearBy.Api", "Handlers", "Owner", "ListingRemoval.cs");
        foreach (var column in new[] { "PlatePhotoUrl", "PlatePhotoPath", "DisplayPhotoUrl", "DisplayPhotoPath" })
            Assert.Contains($"taxi.{column} = null;", removal);
    }
    // REVIEW_SEC (DP) S5: a refused Cloudinary delete must throw, so PhotoCleanup logs photo.orphan and nothing is silent.
    [Fact]
    public void Every_cloudinary_delete_checks_the_result_error()
    {
        var src = Src("RentNearBy.Infrastructure", "Services", "PhotoService.cs").Replace("\r\n", "\n");
        var deletes = Regex.Matches(src, @"_cloudinary\.(DestroyAsync|DeleteResourcesAsync)\(").ToList();
        Assert.Equal(3, deletes.Count);
        foreach (var m in deletes)
        {
            var end = src.IndexOf("\n    }", m.Index, StringComparison.Ordinal);
            Assert.Contains(".Error != null", src[m.Index..end]);
        }
        Assert.Contains("result.Partial", src);
    }

    // REVIEW_SEC (DP) S8: the client file name never reaches Cloudinary.
    [Fact]
    public void Client_file_name_is_not_sent_to_cloudinary()
        => Assert.DoesNotContain("new FileDescription(fileName", Src("RentNearBy.Infrastructure", "Services", "PhotoService.cs"));
}
