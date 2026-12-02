using System.Security.Cryptography;

namespace RentNearBy.Tests.TaxiRequests;

// The same 34 samples live in the backend, the user app and the admin app; these hashes are the contract's SHA256SUMS.txt.
public class ContractSamplesGuardTests
{
    internal static readonly IReadOnlyDictionary<string, string> Expected = new Dictionary<string, string>
    {
        ["ack_request.json"] = "81ee933300ed8d9fd3f4ab7d49070079f5efb9418c80f393c480baac013b2971",
        ["admin_taxi_bookings.json"] = "527fec54e803003d85b442e0463298d9f13113a564e0fdd755e9e7344305ee1a",
        ["admin_taxi_health.json"] = "79548593a996cd5530aec9a2173ea04e9f91bfb4874cdfe00a2745816905771f",
        ["admin_taxi_request_detail.json"] = "ab0a4694f0e07004e7c164f8d514abf0ec66674604fb525ea5e4031c504b9895",
        ["admin_taxi_request_list.json"] = "401368acfc2111471ba47726d05d548a6cda6ce794c4ccb6a6debc34bb6a32bc",
        ["driver_bookings.json"] = "bfa2312ac0462588413d36b63dad2c81a44ce90bab093b43a28dfc542f0edb79",
        ["driver_device_state.json"] = "211d30f8fc6a43f944633d3759b7e6e7a7ae3826f20937d0fd412b9b76a61b7f",
        ["driver_offer_detail_ringing.json"] = "e163829567b596b6266d69de0590188356e8afdb75a4411a38b7ceeb81b7bc07",
        ["driver_offer_detail_selected.json"] = "c51c0ef0a804eb44cc3a5a7b5df72305b0589fdc94834f2fda6bdeebc6d6445e",
        ["driver_offer_list.json"] = "c517eef8c822a6a3fb5a9550fa066ecd8e11170b210b6bc259b801da01d7038d",
        ["driver_rating.json"] = "919e7948bdd3b534040a38ffd8736573d2cf77f53c4cfd525f55fd2360f3c8a8",
        ["driver_readiness.json"] = "928a93253aafde17288d6731107acceb291ad6dec062dcf117bbadf44b7593ef",
        ["error_all_drivers_busy.json"] = "223135df82be387b944801442eafc36d6066ec49774fa5f7549afd46628734f6",
        ["error_dates_already_booked.json"] = "3910a70d81e95e1a4122fe11f40e8b2da8fdd98ca0f9bb33178b93047dd76471",
        ["error_legacy_taxi_active.json"] = "63de1b344925521b308a39af7dc3f6ad4f2d59a8b4eb61e9adfd1fecf3c7d781",
        ["error_plan_locked.json"] = "658376846364c801a49d1e5d8c37c1244fbcb5c67df70279333a88c09bcc7316",
        ["pickup_places.json"] = "4626c700d5624d921f065485df4ac3f2b93940c625d837277e6aeff36f46c8d4",
        ["push_ring.json"] = "40ebd02d4f0164ab60160dff48ef7b9b24634ee5dc9fb3df5b9a7be7040c82a0",
        ["push_ring_end.json"] = "d59fa4cfa635f1d275683d48f2b675fb8e5736c8f1201c90fb715268943f1211",
        ["push_visible.json"] = "e540b46988fd65877d09731d7da7bb8cd94e92d2594f068ce439f2bead856d00",
        ["signalr_taxi_request_changed.json"] = "aff476510fbd6bbe2ad3851a94f6b4b6bd4286620c3816bc55fab79bb638c4ae",
        ["taxi_request_booked.json"] = "cfa7603e482ad725d7375fb45d5911b90b2465c6e21b1a5b406bb5f89976235a",
        ["taxi_request_busy.json"] = "526278d2d6219db9baa2f5c6264a777d98340970d297c1458aad383b294bbbd9",
        ["taxi_request_collecting.json"] = "a5a580f0f9fadfb75ec4912b4fa0e73b12de2a08f78d276e8eeeb75fbcb2f363",
        ["taxi_request_create.json"] = "1ef16321ac53fd35551c3c331d2ef4cffd8d65c9eb69df52da52d94dd78ba8c5",
        ["taxi_request_finding.json"] = "b486aadd67235c16590ccb3e888047ef20589c66973363731188485258d41202",
        ["taxi_request_in_progress.json"] = "3bb72e8f1d50091f4a094f498b3733adac268e2c42e2cfc3ade30e24dc931f14",
        ["taxi_request_no_reply.json"] = "c072270c4741461c68a36aa2533631dca78c558181db425eb441d70f0473c70f",
        ["taxi_request_rate.json"] = "0c0e4c94cb6f0935b2a3bdac60ab2d42d36e11943dd62dfdb770d372ad2b7284",
        ["taxi_request_selected.json"] = "438e56cf7d08160c49335c999ef4cec97475a9778bcaace56c0e56f1f20c8fd3",
        ["taxi_request_waiting.json"] = "dc672efbaf1c63340dc5f8e4222695f78a0fef0f26571b10898bca73b1ee989b",
        ["trip_invite.json"] = "21841cd77f8be7bc8642641a28890f957c3b881122abf556b488e09b1ff074d1",
        ["trip_name_fields.json"] = "d04f989d4e2eedc117f54d863a59e751f3492e947b36a915c6290796880cd695",
        ["trip_taxi_fields.json"] = "b8d0e66d4050569510d6828f606b9c0746fb03d8d2d7120f2e644950cb310337",
    };

    internal static string SamplesDir => Path.Combine(AppContext.BaseDirectory, "TaxiRequests", "Samples");

    private static string HashOf(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

    public static IEnumerable<object[]> SampleNames() => Expected.Keys.Select(k => new object[] { k });

    [Fact]
    public void There_are_exactly_34_samples_and_the_folder_has_no_others()
    {
        Assert.Equal(34, Expected.Count);
        var onDisk = Directory.GetFiles(SamplesDir, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(Expected.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray(), onDisk);
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Sample_hash_equals_the_contract_hash(string name)
        => Assert.Equal(Expected[name], HashOf(Path.Combine(SamplesDir, name)));

    [Fact]
    public void Sums_file_copy_lists_the_same_hashes()
    {
        var lines = File.ReadAllLines(Path.Combine(SamplesDir, "SHA256SUMS.txt")).Where(l => l.Length > 0)
            .Select(l => l.Split("  ", 2)).ToDictionary(p => p[1].Trim(), p => p[0]);
        Assert.Equal(Expected.OrderBy(k => k.Key).ToArray(), lines.OrderBy(k => k.Key).ToArray());
    }
}
