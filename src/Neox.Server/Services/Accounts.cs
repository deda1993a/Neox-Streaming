using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Neox.Server.Data;

namespace Neox.Server.Services;

public static class ClaimsExtensions
{
    public static int UserId(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}

public sealed class Accounts(IDbContextFactory<NeoxDb> factory, IMemoryCache cache)
{
    public const string AdminRole = "Admin";
    public const int MinPasswordLength = 8;
    private const string StampClaim = "stamp";
    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly string DecoyHash = Hasher.HashPassword(null!, Guid.NewGuid().ToString());

    /// <summary>Preferences and rights of a user, at most a few seconds old.</summary>
    public async Task<User?> GetAsync(int id) => await cache.GetOrCreateAsync($"user:{id}", async item =>
    {
        item.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
        await using var db = await factory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
    });

    public async Task<ClaimsPrincipal?> SignInAsync(string name, string password)
    {
        await using var db = await factory.CreateDbContextAsync();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Name.ToLower() == name.Trim().ToLower());
        // The password is always checked, so the answer takes as long for a name that doesn't exist.
        var result = Hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? DecoyHash, password);
        return user is null || result == PasswordVerificationResult.Failed ? null : Principal(user);
    }

    public static ClaimsPrincipal Principal(User user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Name),
            new(StampClaim, user.Stamp.ToString()),
        };
        if (user.IsAdmin)
            claims.Add(new Claim(ClaimTypes.Role, AdminRole));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    /// <summary>Ends logins of users who were removed, changed or got a new password.</summary>
    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var user = await GetAsync(context.Principal!.UserId());
        if (user is null
            || context.Principal!.FindFirstValue(StampClaim) != user.Stamp.ToString()
            || context.Principal!.IsInRole(AdminRole) != user.IsAdmin)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync();
        }
    }

    /// <summary>Changes a user and returns it, or null when it doesn't exist.</summary>
    public async Task<User?> UpdateAsync(int id, Action<User> change)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Users.FindAsync(id) is not { } user)
            return null;
        change(user);
        await db.SaveChangesAsync();
        cache.Remove($"user:{id}");
        return user;
    }

    public static void SetPassword(User user, string password)
    {
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.Stamp = Guid.NewGuid();
    }

    public static bool CheckPassword(User user, string password) =>
        Hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;

    /// <summary>Makes the first admin when the database has no users.</summary>
    public async Task CreateFirstAdminAsync(string? password, ILogger logger)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Users.AnyAsync())
            return;
        var generated = string.IsNullOrEmpty(password);
        if (generated)
            password = RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 14);
        var admin = new User { Name = "admin", IsAdmin = true };
        SetPassword(admin, password!);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        if (generated)
            logger.LogWarning("Created the first user. Log in as \"admin\" with the password {Password} and change it.", password);
    }
}
