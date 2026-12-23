using Microsoft.IdentityModel.JsonWebTokens;
using System.Security.Claims;
using System.Text;
using Hisab.Infrastructure;
using Microsoft.IdentityModel.Tokens;

namespace Hisab.Api.Auth;

/// Issues HS256 access tokens. The token identifies the user only — workspace
/// membership and role are checked against the database on every request, so
/// removing a member or changing a role takes effect immediately instead of
/// at token expiry. See docs/adr/0005-jwt-and-workspace-roles.md.
public sealed class JwtTokenService(IConfiguration config)
{
    public string Issuer => config["Jwt:Issuer"] ?? "hisab-api";
    public string Audience => config["Jwt:Audience"] ?? "hisab";
    public TimeSpan Lifetime => TimeSpan.FromHours(config.GetValue("Jwt:ExpiryHours", 8));

    public SymmetricSecurityKey SigningKey
    {
        get
        {
            var key = config["Jwt:Key"];
            if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32)
                throw new InvalidOperationException(
                    "Jwt:Key must be configured with at least 32 bytes. " +
                    "For local dev see appsettings.Development.json; in production set Jwt__Key via environment/secret store.");
            return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
        }
    }

    public (string Token, DateTimeOffset ExpiresAt) CreateToken(UserRecord user)
    {
        var expires = DateTimeOffset.UtcNow.Add(Lifetime);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            ])
        };
        return (new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }
}

public static class CurrentUser
{
    public static Guid Id(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                  ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id)
            ? id
            : throw new InvalidOperationException("Authenticated principal has no user id claim.");
    }
}
