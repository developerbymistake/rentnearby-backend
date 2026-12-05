using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Owner.Quote;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Contract;

// error_types.json = every error type the server can answer: {type, status (null = depends on the endpoint), dataKeys}.
// A new type, or new data on an old one, must be written there; the app keeps a copy of the file.
public class ErrorTypeManifestTests
{
    public sealed record Row(string Type, int? Status, string[] DataKeys);

    private static readonly string[] Projects = ["RentNearBy.Core", "RentNearBy.Api", "RentNearBy.Infrastructure"];

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string self = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", ".."));

    private static readonly Lazy<Row[]> Manifest = new(() => JsonSerializer.Deserialize<Row[]>(
        File.ReadAllText(Path.Combine(Root(), "RentNearBy.Tests", "Contract", "error_types.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!);

    private static Row Of(string type) => Assert.Single(Manifest.Value, r => r.Type == type);

    private static IEnumerable<string> Files(string project)
        => Directory.EnumerateFiles(Path.Combine(Root(), project), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin" or "Migrations"));

    [Fact]
    public void Rows_are_unique_and_sorted()
    {
        var types = Manifest.Value.Select(r => r.Type).ToArray();
        Assert.Equal(types.Distinct().Order(StringComparer.Ordinal), types);
        Assert.All(Manifest.Value, r => Assert.Equal(r.DataKeys.Order(StringComparer.Ordinal), r.DataKeys));
    }

    [Fact]
    public void Every_error_type_constant_is_listed()
    {
        Assembly[] assemblies =
        [
            typeof(SocialErrorTypes).Assembly, typeof(RentNearBy.Api.Extensions.ApiResults).Assembly,
            typeof(RentNearBy.Infrastructure.Data.ApplicationDbContext).Assembly,
        ];
        var constants = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t.Name.EndsWith("ErrorTypes", StringComparison.Ordinal) || t == typeof(QuoteErrors))
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            // Message constants of the same classes are sentences, types are one word.
            .Where(v => !v.Contains(' '))
            .Distinct();
        var listed = Manifest.Value.Select(r => r.Type).ToHashSet();
        Assert.Empty(constants.Where(c => !listed.Contains(c)));
    }

    [Fact]
    public void Every_literal_type_in_the_api_is_listed()
    {
        string[] patterns =
        [
            """(?:BadRequestResponse|ConflictResponse|ForbiddenResponse|NotFoundResponse|ErrorResponse)\([^;]*?,\s*"([A-Z][A-Za-z_]+)"\s*[,)]""",
            """const string (?:\w*ErrorType|\w+Type|\w+Error|ErrorType)\s*=\s*"([A-Z][A-Za-z]+)"[;,]""",
            """\(HttpStatusCode\.\w+,\s*"([A-Z][A-Za-z_]+)""" + "\"",
        ];
        var listed = Manifest.Value.Select(r => r.Type).ToHashSet();
        var missing = Files("RentNearBy.Api").Select(File.ReadAllText)
            .SelectMany(source => patterns.SelectMany(p => Regex.Matches(source, p).Select(m => m.Groups[1].Value)))
            .Where(t => !listed.Contains(t)).Distinct();
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_listed_type_still_exists_in_the_source()
    {
        var all = string.Join('\n', Projects.SelectMany(Files).Select(File.ReadAllText));
        Assert.Empty(Manifest.Value.Where(r => !all.Contains($"\"{r.Type}\"", StringComparison.Ordinal)).Select(r => r.Type));
    }

    [Fact]
    public void Table_statuses_match()
    {
        Assert.All(SocialErrorTypes.All, t => Assert.Equal(SocialErrorTypes.StatusOf(t), Of(t).Status));
        Assert.All(BuddyErrorTypes.All, t => Assert.Equal(BuddyErrorTypes.StatusOf(t), Of(t).Status));
        Assert.All(FriendErrorTypes.All, t => Assert.Equal(FriendErrorTypes.StatusOf(t), Of(t).Status));
        Assert.All(OwnerErrorTypes.All, t => Assert.Equal(OwnerErrorTypes.StatusOf(t), Of(t).Status));
    }

    [Fact]
    public void Contract_sample_data_keys_are_listed()
    {
        var folder = Path.Combine(Root(), "RentNearBy.Tests", "Outings", "Model", "Samples");
        foreach (var file in Directory.EnumerateFiles(folder, "error_*.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var row = Of(doc.RootElement.GetProperty("type").GetString()!);
            var data = doc.RootElement.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object) continue;
            Assert.Empty(data.EnumerateObject().Select(p => p.Name).Except(row.DataKeys));
        }
    }

    [Theory]
    [InlineData("SocialOnHold", "retryAfterSeconds")]
    [InlineData("FriendRequestsOnHold", "retryAfterSeconds")]
    [InlineData("CreateLimit", "retryAfterSeconds")]
    [InlineData("FriendDailyLimit", "retryAfterSeconds")]
    [InlineData("FriendWaitingLimit", "retryAfterSeconds")]
    [InlineData("FriendResendCooldown", "retryAfterSeconds")]
    [InlineData("NewChatLimit", "retryAfterSeconds")]
    [InlineData("PlusRequired", "retryAfterSeconds")]
    [InlineData("AskAgainLater", "retryAfterSeconds")]
    [InlineData("NameChangeTooSoon", "retryAfterSeconds")]
    [InlineData("RoleRequestCooldown", "retryAfterSeconds")]
    [InlineData("EnquiryLimitReached", "retryAfterSeconds")]
    [InlineData("TooManyRequests", "retryAfterSeconds")]
    [InlineData("TooManyRequests", "scope")]
    [InlineData("AlreadyMember", "tripId")]
    [InlineData("TripCompleted", "state")]
    [InlineData("InvalidOtp", "reason")]
    public void Error_message_fields_are_listed(string type, string key) => Assert.Contains(key, Of(type).DataKeys);
}
