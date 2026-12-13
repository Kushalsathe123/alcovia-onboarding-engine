using Alcovia.Api.Infrastructure;
using Alcovia.Infrastructure.Data;
using Alcovia.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public class AuthController(AppDbContext db, JwtTokens tokens) : ApiController
{
    public record LoginRequest(string Email, string Password);

    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest req)
    {
        var email = (req.Email ?? "").Trim().ToLowerInvariant();
        var user = await db.AdminUsers.FirstOrDefaultAsync(u => u.Email == email && u.Active);
        if (user is null || !Passwords.Verify(req.Password ?? "", user.PasswordHash))
            throw new AppException(401, "Wrong email or password");
        return Ok(new { token = tokens.ForStaff(user), user = new { user.Id, user.Name, user.Email, role = user.Role } });
    }

    [Authorize(Policy = Policies.Staff)]
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var user = await db.AdminUsers.FirstOrDefaultAsync(u => u.Id == SubjectId) ?? throw new AppException(401, "User not found");
        return Ok(new { user.Id, user.Name, user.Email, role = user.Role });
    }
}
