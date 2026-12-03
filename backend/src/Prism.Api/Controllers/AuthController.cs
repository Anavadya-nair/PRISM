using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Prism.Api.Data;
using Prism.Api.Services;

namespace Prism.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : PrismController
{
    private readonly UserManager<AppUser> _users;
    private readonly TokenService _tokens;
    private readonly AuditService _audit;

    public AuthController(UserManager<AppUser> users, TokenService tokens, AuditService audit)
    {
        _users = users; _tokens = tokens; _audit = audit;
    }

    public record LoginDto(string Email, string Password);
    public record RefreshDto(string RefreshToken);

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> Login(LoginDto dto)
    {
        var user = await _users.FindByEmailAsync(dto.Email ?? "");
        if (user is null) return Unauthorized(new { error = "invalid email or password" });
        if (await _users.IsLockedOutAsync(user)) return Unauthorized(new { error = "account locked; try again later" });
        if (!await _users.CheckPasswordAsync(user, dto.Password ?? ""))
        {
            await _users.AccessFailedAsync(user);
            await _audit.AppendAsync(user.Id, "LOGIN_FAILED", "User", user.Id, new { email = user.Email });
            return Unauthorized(new { error = "invalid email or password" });
        }
        await _users.ResetAccessFailedCountAsync(user);
        var tokens = await _tokens.IssueAsync(user);
        await _audit.AppendAsync(user.Id, "LOGIN", "User", user.Id, new { email = user.Email });
        return Ok(await Payload(user, tokens));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh(RefreshDto dto)
    {
        var (user, tokens, error) = await _tokens.RefreshAsync(dto.RefreshToken ?? "");
        if (error is not null) return Unauthorized(new { error });
        return Ok(await Payload(user!, tokens!));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(RefreshDto dto)
    {
        await _tokens.RevokeAsync(dto.RefreshToken ?? "");
        await _audit.AppendAsync(UserId, "LOGOUT", "User", UserId, null);
        return NoContent();
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var user = await _users.FindByIdAsync(UserId);
        if (user is null) return Unauthorized();
        return Ok(new { user.Id, user.Email, user.FullName, user.MemberId, roles = await _users.GetRolesAsync(user) });
    }

    private async Task<object> Payload(AppUser user, TokenPair t) => new
    {
        accessToken = t.AccessToken, accessExpiresAt = t.AccessExpiresAt, refreshToken = t.RefreshToken, refreshExpiresAt = t.RefreshExpiresAt,
        user = new { user.Id, user.Email, user.FullName, user.MemberId, roles = await _users.GetRolesAsync(user) },
    };
}
