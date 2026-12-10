using System.Reflection;
using System.Text.Json;
using Mapster;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Taxis;

// CONTRACT_BACKEND (card photos) R1, R3, R4, R5, section 9 BE1: plate proof never on a public or seeker DTO, display photo on every card DTO.
public class TaxiPhotoWireTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Url = "https://res.cloudinary.com/x/image/upload/bakhli/user_1/listing_2/d.jpg";

    private static string Src(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    private static string Method(string src, string signature)
    {
        var start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        var next = src.IndexOf("\n    public ", start + signature.Length, StringComparison.Ordinal);
        return next < 0 ? src[start..] : src[start..next];
    }

    private static JsonElement Json(object dto) => JsonDocument.Parse(JsonSerializer.Serialize(dto, dto.GetType(), Web)).RootElement;

    [Fact]
    public void Public_and_slug_dto_have_no_plate_photo()
    {
        var allowed = new HashSet<Type> { typeof(TaxiOwnerDto), typeof(AdminTaxiDto) };
        var leaks = typeof(TaxiPublicDto).Assembly.GetTypes()
            .Where(t => t.IsPublic || t.IsNestedPublic)
            .Where(t => t.Namespace?.StartsWith("RentNearBy.Core.DTOs", StringComparison.Ordinal) == true)
            .Where(t => !allowed.Contains(t))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.Name.Contains("PlatePhoto", StringComparison.Ordinal))
                .Select(p => $"{t.FullName}.{p.Name}"))
            .ToList();
        Assert.Empty(leaks);
        Assert.Null(typeof(TaxiPublicDto).GetProperty("PlatePhotoUrl"));
        Assert.Null(typeof(TaxiPublicSlugDto).GetProperty("PlatePhotoUrl"));
    }

    [Fact]
    public void Seeker_dtos_carry_displayPhotoUrl()
    {
        object[] dtos =
        [
            new TaxiPublicDto { DisplayPhotoUrl = Url },
            new TaxiPublicSlugDto { DisplayPhotoUrl = Url },
            new TaxiBrowseDto { DisplayPhotoUrl = Url },
            new TaxiFeedItemDto { DisplayPhotoUrl = Url },
            new WayDriverDto { DisplayPhotoUrl = Url },
            new TaxiRequestDriverDto { DisplayPhotoUrl = Url },
        ];
        foreach (var dto in dtos)
        {
            Assert.Equal(Url, Json(dto).GetProperty("displayPhotoUrl").GetString());
            Assert.False(Json(dto).TryGetProperty("platePhotoUrl", out _), dto.GetType().Name);
        }
        Assert.False(Json(new WayDriverDto()).TryGetProperty("displayPhotoUrl", out _));
        Assert.False(Json(new TaxiRequestDriverDto()).TryGetProperty("displayPhotoUrl", out _));
        Assert.True(Json(new TaxiBrowseDto()).TryGetProperty("displayPhotoUrl", out var nul) && nul.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public void Owner_dto_carries_plate_display_and_lock()
    {
        MappingsOnce.Ensure();
        var taxi = new TaxiListing
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), DrivingLicenceNumberEnc = "x", DateOfBirth = new DateOnly(1985, 1, 1),
            Status = TaxiStatuses.PendingReview, EverApproved = true, PlatePhotoUrl = "https://p", DisplayPhotoUrl = Url,
            User = new User { Name = "Driver" },
        };
        var json = Json(taxi.Adapt<TaxiOwnerDto>());
        Assert.Equal("https://p", json.GetProperty("platePhotoUrl").GetString());
        Assert.Equal(Url, json.GetProperty("displayPhotoUrl").GetString());
        Assert.True(json.GetProperty("platePhotoLocked").GetBoolean());

        taxi.EverApproved = false;
        Assert.False(taxi.Adapt<TaxiOwnerDto>().PlatePhotoLocked);
        var pub = Json(taxi.Adapt<TaxiPublicDto>());
        Assert.Equal(Url, pub.GetProperty("displayPhotoUrl").GetString());
        Assert.False(pub.TryGetProperty("platePhotoUrl", out _));
    }

    [Fact]
    public void FeedItem_From_copies_display_photo()
        => Assert.Equal(Url, TaxiFeedItemDto.From(new TaxiBrowseDto { DisplayPhotoUrl = Url }).DisplayPhotoUrl);

    [Fact]
    public void Admin_dto_photos_have_labels_in_order()
    {
        var taxi = new TaxiListing
        {
            DrivingLicenceNumberEnc = "x", DateOfBirth = new DateOnly(1985, 1, 1), PlatePhotoUrl = "https://p", DisplayPhotoUrl = Url,
        };
        var dto = new AdminTaxiDto();
        AdminTaxiHandlers.AddPhotos(dto, taxi);
        Assert.Equal(
            [new AdminTaxiPhotoDto("Proof", "Proof (plate)", "https://p"), new AdminTaxiPhotoDto("Display", "Display", Url)],
            dto.Photos);
        var photos = Json(dto).GetProperty("photos");
        Assert.Equal("Proof (plate)", photos[0].GetProperty("label").GetString());
        Assert.Equal("Display", photos[1].GetProperty("kind").GetString());

        taxi.PlatePhotoUrl = null;
        AdminTaxiHandlers.AddPhotos(dto, taxi);
        Assert.Equal([new AdminTaxiPhotoDto("Display", "Display", Url)], dto.Photos);
    }

    [Fact]
    public void Taxi_photo_routes_are_limited_and_owner_only()
    {
        var endpoints = Src("RentNearBy.Api", "Endpoints", "TaxiEndpoints.cs");
        Assert.Contains("TaxiHandlers.UploadPhoto).RequireAuthorization(\"CanListTaxis\").DisableAntiforgery().OwnerPhotoLimited()", endpoints);
        Assert.Contains("MapPut(\"/me/photos/{photoId:guid}\", TaxiHandlers.ReplacePhoto).RequireAuthorization(\"CanListTaxis\").DisableAntiforgery().OwnerPhotoLimited().PhotoBodyLimited()", endpoints);
        Assert.Contains("MapDelete(\"/me/photos/{photoId:guid}\", TaxiHandlers.DeletePhoto).RequireAuthorization(\"CanListTaxis\").OwnerWriteLimited()", endpoints);
        Assert.Contains("MapPut(\"/me/photos/{photoId:guid}/cover\", TaxiHandlers.MakeCoverPhoto).RequireAuthorization(\"CanListTaxis\").OwnerWriteLimited()", endpoints);
        Assert.DoesNotContain("display-photo\", TaxiHandlers", endpoints);
    }

    [Fact]
    public void Taxi_photo_handlers_never_send_to_review_and_run_under_the_taxi_lock()
    {
        var src = Src("RentNearBy.Api", "Handlers", "TaxiHandlers.cs");
        foreach (var name in new[] { "UploadPhoto(", "ReplacePhoto(", "DeletePhoto(", "MakeCoverPhoto(" })
        {
            var body = Method(src, "public static async Task<IResult> " + name);
            foreach (var banned in new[] { "SendBackToReview", "PublishReviewRequestAsync", "golive.requested", "ListingInReviewAsync", "\"Status\" =" })
                Assert.DoesNotContain(banned, body);
            Assert.Contains("OwnerLocks.LockTaxiAsync", body);
        }
        foreach (var sql in new[] { TaxiHandlers.AddPhotoSql, TaxiHandlers.ReplacePhotoSql, TaxiHandlers.DeletePhotoSql, TaxiHandlers.MakeCoverSql, TaxiHandlers.SyncCoverSql })
        {
            Assert.DoesNotContain("SET \"Status\"", sql);
            Assert.Contains("\"TaxiListingId\" = @id", sql.Replace("t.\"Id\" = @id", "\"TaxiListingId\" = @id"));
        }
        Assert.Contains("cnt.c < @max", TaxiHandlers.AddPhotoSql);
        Assert.Contains("\"DisplayPhotoUrl\" = (SELECT \"PhotoUrl\"", TaxiHandlers.SyncCoverSql);
        Assert.Equal(4, TaxiPhotoRules.MaxPhotos);
    }

    // A refused photo must not lose the old one: check and store first, then swap and queue the old file in one transaction.
    [Fact]
    public void Replace_checks_the_new_photo_before_it_touches_the_old_one()
    {
        var body = Method(Src("RentNearBy.Api", "Handlers", "TaxiHandlers.cs"), "public static async Task<IResult> ReplacePhoto(");
        var order = new[]
        {
            "photoService.SavePhotoAsync", "BeginTransactionAsync", "OwnerLocks.LockTaxiAsync", "ReplacePhotoSql", "SyncCoverSql",
            "deletions.EnqueueAsync", "CommitAsync", "deletions.RunNowAsync",
        }.Select(s => body.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.All(order, i => Assert.True(i >= 0));
        Assert.Equal(order.Order(), order);
        Assert.DoesNotContain("DeletePhotoSql", body);
        Assert.Contains("p.\"TaxiListingId\" = @id", TaxiHandlers.ReplacePhotoSql);
        Assert.Contains("t.\"UserId\" = @user", TaxiHandlers.ReplacePhotoSql);
        Assert.Contains("FOR UPDATE OF p", TaxiHandlers.ReplacePhotoSql);
        Assert.DoesNotContain("\"PhotoOrder\"", TaxiHandlers.ReplacePhotoSql);
    }

    [Fact]
    public void Public_and_owner_dtos_carry_the_photo_list_and_the_cover()
    {
        var id = Guid.NewGuid();
        var list = new List<TaxiPhotoDto> { new() { Id = id, Url = Url } };
        foreach (var json in new[]
                 {
                     Json(new TaxiPublicDto { DisplayPhotoUrl = Url, DisplayPhotos = list }),
                     Json(new TaxiPublicSlugDto { DisplayPhotoUrl = Url, DisplayPhotos = list }),
                     Json(new TaxiOwnerDto { DisplayPhotoUrl = Url, DisplayPhotos = list }),
                 })
        {
            Assert.Equal(Url, json.GetProperty("displayPhotoUrl").GetString());
            var first = json.GetProperty("displayPhotos")[0];
            Assert.Equal(id, first.GetProperty("id").GetGuid());
            Assert.Equal(Url, first.GetProperty("url").GetString());
        }
        Assert.Empty(new TaxiPublicDto().DisplayPhotos);
    }

    [Fact]
    public void Public_photo_list_carries_only_id_and_url_never_the_storage_path_or_plate()
    {
        MappingsOnce.Ensure();
        var taxi = new TaxiListing
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), DrivingLicenceNumberEnc = "x", DateOfBirth = new DateOnly(1985, 1, 1),
            PlatePhotoUrl = "https://p", DisplayPhotoUrl = "https://a", User = new User { Name = "Driver" },
            Photos =
            [
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://a", FilePath = "bakhli/a", PhotoOrder = 0 },
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://b", FilePath = "bakhli/b", PhotoOrder = 1 },
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://c", FilePath = "bakhli/c", PhotoOrder = 2 },
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://d", FilePath = "bakhli/d", PhotoOrder = 3 },
            ],
        };
        foreach (var json in new[] { Json(taxi.Adapt<TaxiPublicDto>()), Json(taxi.Adapt<TaxiPublicSlugDto>()) })
        {
            var list = json.GetProperty("displayPhotos");
            Assert.Equal(TaxiPhotoRules.MaxPhotos, list.GetArrayLength());
            Assert.Equal("https://a", list[0].GetProperty("url").GetString());
            foreach (var item in list.EnumerateArray())
                Assert.Equal(["id", "url"], item.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.DoesNotContain("bakhli/", json.GetRawText());
            Assert.DoesNotContain("https://p", json.GetRawText());
        }
    }

    [Fact]
    public void Owner_and_public_mapping_orders_photos_by_photo_order()
    {
        MappingsOnce.Ensure();
        var taxi = new TaxiListing
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), DrivingLicenceNumberEnc = "x", DateOfBirth = new DateOnly(1985, 1, 1),
            DisplayPhotoUrl = "https://b", User = new User { Name = "Driver" },
            Photos =
            [
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://c", PhotoOrder = 2 },
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://b", PhotoOrder = 0 },
                new TaxiPhoto { Id = Guid.NewGuid(), PhotoUrl = "https://d", PhotoOrder = 5 },
            ],
        };
        Assert.Equal(["https://b", "https://c", "https://d"], taxi.Adapt<TaxiOwnerDto>().DisplayPhotos.Select(p => p.Url));
        Assert.Equal(["https://b", "https://c", "https://d"], taxi.Adapt<TaxiPublicDto>().DisplayPhotos.Select(p => p.Url));
        Assert.Equal(["https://b", "https://c", "https://d"], taxi.Adapt<TaxiPublicSlugDto>().DisplayPhotos.Select(p => p.Url));
    }

    [Fact]
    public void Admin_dto_lists_every_display_photo_after_the_proof()
    {
        var taxi = new TaxiListing
        {
            DrivingLicenceNumberEnc = "x", DateOfBirth = new DateOnly(1985, 1, 1), PlatePhotoUrl = "https://p", DisplayPhotoUrl = "https://a",
            Photos = [new TaxiPhoto { PhotoUrl = "https://b", PhotoOrder = 1 }, new TaxiPhoto { PhotoUrl = "https://a", PhotoOrder = 0 }],
        };
        var dto = new AdminTaxiDto();
        AdminTaxiHandlers.AddPhotos(dto, taxi);
        Assert.Equal(["https://p", "https://a", "https://b"], dto.Photos.Select(p => p.Url));
    }

    [Fact]
    public void Plate_handler_checks_lock_before_upload()
    {
        var body = Method(Src("RentNearBy.Api", "Handlers", "TaxiHandlers.cs"), "public static async Task<IResult> UploadPlatePhoto(");
        var locked = body.IndexOf("TaxiPhotoRules.ProofLocked(taxi)", StringComparison.Ordinal);
        Assert.True(locked >= 0);
        Assert.True(locked < body.IndexOf("SaveProofPhotoAsync", StringComparison.Ordinal));
        Assert.True(locked < body.IndexOf("OpenReadStream", StringComparison.Ordinal));
        Assert.DoesNotContain("SendBackToReview", body);
        Assert.DoesNotContain("PublishReviewRequestAsync", body);
    }
}
