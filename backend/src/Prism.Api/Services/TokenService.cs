using System.IdentityModel.Tokens.Jwt;
using SecurityClaim = System.Security.Claims.Claim;
using ClaimTypes = System.Security.Claims.ClaimTypes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Prism.Api.Data;

namespace Prism.Api.Services;

public record TokenPair(string AccessToken, DateTimeOffset AccessExpiresAt, string RefreshToken, DateTimeOffset RefreshExpiresAt);

/// <summary>Short-lived JWT access tokens + rotating, revocable refresh tokens (stored only as SHA-256 hashes).</summary>
public class TokenService
{
    public const string MemberClaim = "prism:member";
    private readonly IConfiguration _cfg;
    private readonly PrismDbContext _db;
    private readonly UserManager<AppUser> _users;

    public TokenService(IConfiguration cfg, PrismDbContext db, UserManager<AppUser> users)
    {
        _cfg = cfg;
        _db = db;
        _users = users;
    }

    public static SymmetricSecurityKey SigningKey(IConfiguration cfg)
    {
        var key = cfg["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(key) || key.Length < 32)
            throw new InvalidOperationException("Jwt:Key must be set (>= 32 characters) via configuration or the Jwt__Key environment variable.");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<TokenPair> IssueAsync(AppUser user, string? replacing = null)
    {
        var roles = await _users.GetRolesAsync(user);
        var claims = new List<SecurityClaim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id),
            new(JwtRegisteredClaimNames.Email, user.Email ?? ""),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("name", user.FullName),
        };
        claims.AddRange(roles.Select(r => new SecurityClaim(ClaimTypes.Role, r)));
        if (user.MemberId is not null) claims.Add(new SecurityClaim(MemberClaim, user.MemberId));

        var accessExp = DateTimeOffset.UtcNow.AddMinutes(int.Parse(_cfg["Jwt:AccessMinutes"] ?? "30"));
        var jwt = new JwtSecurityToken(_cfg["Jwt:Issuer"], _cfg["Jwt:Audience"], claims, expires: accessExp.UtcDateTime,
            signingCredentials: new SigningCredentials(SigningKey(_cfg), SecurityAlgorithms.HmacSha256));

        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var refreshExp = DateTimeOffset.UtcNow.AddDays(int.Parse(_cfg["Jwt:RefreshDays"] ?? "7"));
        _db.RefreshTokens.Add(new RefreshToken { UserId = user.Id, TokenHash = Hash(refresh), CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = refreshExp });
        await _db.SaveChangesAsync();
        return new TokenPair(new JwtSecurityTokenHandler().WriteToken(jwt), accessExp, refresh, refreshExp);
    }

    /// <summary>Rotates a refresh token. Re-use of a revoked token revokes every token of that user (theft response).</summary>
    public async Task<(AppUser? User, TokenPair? Tokens, string? Error)> RefreshAsync(string refreshToken)
    {
        var hash = Hash(refreshToken);
        var row = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (row is null) return (null, null, "invalid refresh token");
        if (row.RevokedAt is not null)
        {
            var all = await _db.RefreshTokens.Where(t => t.UserId == row.UserId && t.RevokedAt == null).ToListAsync();
            foreach (var t in all) t.RevokedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
            return (null, null, "refresh token reuse detected; all sessions revoked");
        }
        if (row.ExpiresAt < DateTimeOffset.UtcNow) return (null, null, "refresh token expired");
        var user = await _users.FindByIdAsync(row.UserId);
        if (user is null) return (null, null, "user not found");
        var pair = await IssueAsync(user);
        row.RevokedAt = DateTimeOffset.UtcNow;
        row.ReplacedByHash = Hash(pair.RefreshToken);
        await _db.SaveChangesAsync();
        return (user, pair, null);
    }

    public async Task RevokeAsync(string refreshToken)
    {
        var hash = Hash(refreshToken);
        var row = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (row is not null && row.RevokedAt is null)
        {
            row.RevokedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
        }
    }
}
