using System.Text.Json;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Models;

namespace RentNearBy.Tests.Owner.Journeys;

// BE-45: the photo check state and the pictures reach only the admin user detail; the approved selfie never.
public class AdminUserFaceFieldsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Json(AdminUserDto dto) => JsonSerializer.SerializeToElement(dto, Web);

    [Fact]
    public void List_item_has_none_of_the_keys()
    {
        var json = Json(new AdminUserDto { Role = UserRoles.Seeker });
        Assert.False(json.TryGetProperty("faceStatus", out _));
        Assert.False(json.TryGetProperty("photoCount", out _));
        Assert.False(json.TryGetProperty("photos", out _));
    }

    [Fact]
    public void Detail_has_status_count_and_ordered_photo_list()
    {
        var id = Guid.NewGuid();
        var dto = new AdminUserDto
        {
            Role = UserRoles.Seeker,
            FaceStatus = FaceStatuses.None,
            PhotoCount = 0,
            Photos = [new AdminUserPhotoDto { Id = id, Position = 1, PhotoUrl = "https://x/p.jpg" }],
        };
        var json = Json(dto);
        Assert.Equal("None", json.GetProperty("faceStatus").GetString());
        Assert.Equal(0, json.GetProperty("photoCount").GetInt32());
        var photo = json.GetProperty("photos")[0];
        Assert.Equal(id, photo.GetProperty("id").GetGuid());
        Assert.Equal(1, photo.GetProperty("position").GetInt32());
        Assert.Equal("https://x/p.jpg", photo.GetProperty("photoUrl").GetString());
    }

    [Fact]
    public void Photo_item_exposes_only_id_position_url()
    {
        var names = typeof(AdminUserPhotoDto).GetProperties().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(["Id", "PhotoUrl", "Position"], names);
    }

    [Fact]
    public void Dto_never_carries_the_approved_selfie_or_embedding()
    {
        var names = typeof(AdminUserDto).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(names, n => n.Contains("Selfie", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Embedding", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Face", StringComparison.OrdinalIgnoreCase) && n != nameof(AdminUserDto.FaceStatus));
    }
}
