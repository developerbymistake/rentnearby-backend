using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

var options = Args.Parse(args);
var key = Environment.GetEnvironmentVariable("LOADTEST_JWT_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.Error.WriteLine("LOADTEST_JWT_KEY is not set (the STAGING Jwt:Key).");
    return 2;
}
if (key.Contains("prod", StringComparison.OrdinalIgnoreCase) && !options.Force)
{
    Console.Error.WriteLine("The key looks like a production key. Staging only. Pass --force only if the staging key really holds that word.");
    return 2;
}

var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
var handler = new JwtSecurityTokenHandler();
var expires = DateTime.UtcNow.AddDays(options.Days);

await using var file = File.Create(options.Out);
await using var json = new Utf8JsonWriter(file);
json.WriteStartArray();
if (options.Admin)
{
    var adminId = Ids.Of("lf-admin-1");
    var token = new JwtSecurityToken(options.Issuer, "admin",
        [
            new Claim(ClaimTypes.NameIdentifier, adminId.ToString()),
            new Claim("session_id", Ids.Of("lf-admin-session-1").ToString()),
            new Claim(ClaimTypes.MobilePhone, "+917100000000"),
            new Claim(ClaimTypes.Name, "Load admin"),
            new Claim("actor_type", "admin"),
        ], expires: expires, signingCredentials: credentials);
    json.WriteStartObject();
    json.WriteNumber("n", 1);
    json.WriteString("userId", adminId);
    json.WriteString("token", handler.WriteToken(token));
    json.WriteEndObject();
}
else
{
    for (var n = options.From; n < options.From + options.Users; n++)
    {
        var userId = Ids.Of("lf-user-" + n);
        var token = new JwtSecurityToken(options.Issuer, options.Audience,
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim("session_id", Ids.Of("lf-session-" + n).ToString()),
                new Claim(ClaimTypes.MobilePhone, "+9171" + n.ToString().PadLeft(8, '0')),
                new Claim(ClaimTypes.Name, "Face " + n),
                new Claim("actor_type", "user"),
                new Claim("role", "SEEKER"),
            ], expires: expires, signingCredentials: credentials);
        json.WriteStartObject();
        json.WriteNumber("n", n);
        json.WriteString("userId", userId);
        json.WriteString("token", handler.WriteToken(token));
        json.WriteEndObject();
    }
}
json.WriteEndArray();
await json.FlushAsync();
Console.WriteLine($"Wrote {(options.Admin ? 1 : options.Users)} token(s) to {options.Out} (valid {options.Days} days).");
return 0;

internal static class Ids
{
    public static Guid Of(string label) => Guid.ParseExact(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(label))), "N");
}

internal sealed record Args(int Users, int From, string Out, int Days, string Issuer, string Audience, bool Force, bool Admin)
{
    public static Args Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool force = false, admin = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--force") force = true;
            else if (args[i] == "--admin") admin = true;
            else if (args[i].StartsWith("--") && i + 1 < args.Length) map[args[i][2..]] = args[++i];
        }
        return new Args(
            int.Parse(map.GetValueOrDefault("users", "1000")),
            int.Parse(map.GetValueOrDefault("from", "1")),
            map.GetValueOrDefault("out", "tokens.json"),
            int.Parse(map.GetValueOrDefault("days", "3")),
            map.GetValueOrDefault("issuer", "RentNearBy"),
            map.GetValueOrDefault("audience", "RentNearBy"),
            force, admin);
    }
}
