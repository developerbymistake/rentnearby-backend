using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

// Mints user tokens for the seeded load-test users (seed/seed.sql) and writes tokens.json for the k6 scripts.
// The key is the STAGING Jwt:Key, read from the environment variable LOADTEST_JWT_KEY (never an argument, never a
// file in the repo). Staging and production keys differ, so a token minted here is worthless on production.
//
//   set LOADTEST_JWT_KEY=<staging Jwt:Key>
//   dotnet run --project loadtest/outings/tools/MintTokens -- --users 20000 --out loadtest/outings/tokens.json
//
// Claims are the ones JwtService.GenerateToken writes: name identifier, session_id, phone, name, actor_type=user,
// role=SEEKER; issuer and audience default to "RentNearBy" (the values of docker-compose.yml).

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
for (var n = options.From; n < options.From + options.Users; n++)
{
    var userId = Ids.Of("lt-user-" + n);
    var sessionId = Ids.Of("lt-session-" + n);
    var token = new JwtSecurityToken(
        issuer: options.Issuer,
        audience: options.Audience,
        claims:
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim("session_id", sessionId.ToString()),
            new Claim(ClaimTypes.MobilePhone, "+9170" + n.ToString().PadLeft(8, '0')),
            new Claim(ClaimTypes.Name, "Load " + n),
            new Claim("actor_type", "user"),
            new Claim("role", "SEEKER"),
        ],
        expires: expires,
        signingCredentials: credentials);
    json.WriteStartObject();
    json.WriteNumber("n", n);
    json.WriteString("userId", userId);
    json.WriteString("token", handler.WriteToken(token));
    json.WriteEndObject();
}
json.WriteEndArray();
await json.FlushAsync();
Console.WriteLine($"Wrote {options.Users} tokens to {options.Out} (valid {options.Days} days).");
return 0;

internal static class Ids
{
    // Same value as Postgres md5(label)::uuid in seed.sql.
    public static Guid Of(string label) => Guid.ParseExact(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(label))), "N");
}

internal sealed record Args(int Users, int From, string Out, int Days, string Issuer, string Audience, bool Force)
{
    public static Args Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var force = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--force") force = true;
            else if (args[i].StartsWith("--") && i + 1 < args.Length) map[args[i][2..]] = args[++i];
        }
        return new Args(
            int.Parse(map.GetValueOrDefault("users", "1000")),
            int.Parse(map.GetValueOrDefault("from", "1")),
            map.GetValueOrDefault("out", "tokens.json"),
            int.Parse(map.GetValueOrDefault("days", "3")),
            map.GetValueOrDefault("issuer", "RentNearBy"),
            map.GetValueOrDefault("audience", "RentNearBy"),
            force);
    }
}
