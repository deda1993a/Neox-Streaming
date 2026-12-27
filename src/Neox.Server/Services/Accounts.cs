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

public sealed class Accounts(IDbContextFactory<NeoxDb> factory, IMemoryCache cache, Logins logins)
{
    public const string AdminRole = "Admin";
    public const int MinPasswordLength = 8;
    private const string StampClaim = "stamp";
    private const string LoginClaim = "login";
    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly string DecoyHash = Hasher.HashPassword(null!, Guid.NewGuid().ToString());
    private volatile bool _firstPasswordInLog;

    /// <summary>
    /// This run of the server made the first user and wrote the password into its log, and nobody has logged in since.
    /// The login page then says where that password is.
    /// </summary>
    public bool FirstPasswordInLog => _firstPasswordInLog;

    /// <summary>Preferences and rights of a user, at most a few seconds old.</summary>
    public async Task<User?> GetAsync(int id) => await cache.GetOrCreateAsync($"user:{id}", async item =>
    {
        item.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
        await using var db = await factory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
    });

    /// <summary>The user whose stream link has this key, at most a few seconds old.</summary>
    public async Task<User?> GetByStreamKeyAsync(string key)
    {
        if (key.Length is < 20 or > 64)
            return null;
        return await cache.GetOrCreateAsync($"stream:{key}", async item =>
        {
            item.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
            await using var db = await factory.CreateDbContextAsync();
            return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.StreamKey == key);
        });
    }

    /// <summary>Gives the user a new stream link, or with <paramref name="remove"/> takes it away. The old link stops at once.</summary>
    public async Task<User?> ChangeStreamKeyAsync(int id, bool remove = false)
    {
        string? old = null;
        var user = await UpdateAsync(id, u =>
        {
            old = u.StreamKey;
            // 32 random bytes: nobody finds a link by guessing.
            u.StreamKey = remove ? null : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        });
        if (old is not null)
            cache.Remove($"stream:{old}");
        return user;
    }

    /// <summary>Checks the name and password and starts a login.</summary>
    public async Task<ClaimsPrincipal?> SignInAsync(string name, string password)
    {
        await using var db = await factory.CreateDbContextAsync();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Name.ToLower() == name.Trim().ToLower());
        // The password is always checked, so the answer takes as long for a name that doesn't exist.
        var result = Hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? DecoyHash, password);
        if (user is null || result == PasswordVerificationResult.Failed)
            return null;
        _firstPasswordInLog = false;
        return await StartLoginAsync(user);
    }

    /// <summary>Starts a login for a user who has proven who they are.</summary>
    public async Task<ClaimsPrincipal> StartLoginAsync(User user) => Principal(user, await logins.StartAsync(user.Id));

    public static ClaimsPrincipal Principal(User user, Guid login)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Name),
            new(StampClaim, user.Stamp.ToString()),
            new(LoginClaim, login.ToString()),
        };
        if (user.IsAdmin)
            claims.Add(new Claim(ClaimTypes.Role, AdminRole));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    /// <summary>The login that a logged in browser belongs to.</summary>
    public static Guid? LoginId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(LoginClaim), out var id) ? id : null;

    /// <summary>
    /// Runs on every request of a logged in browser. It notes the activity, and turns away users who were removed,
    /// changed or got a new password, and logins that ended.
    /// </summary>
    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal!;
        var user = await GetAsync(principal.UserId());
        var login = LoginId(principal);
        var valid = user is not null
            && principal.FindFirstValue(StampClaim) == user.Stamp.ToString()
            && principal.IsInRole(AdminRole) == user.IsAdmin;
        if (valid && login is { } id && logins.Touch(id, user!.Id))
            return;
        if (login is { } ended)
            await logins.EndAsync(ended);
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync();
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
        if (!generated)
            return;
        logger.LogWarning("Created the first user. Log in as \"admin\" with the password {Password} and change it.", password);
        _firstPasswordInLog = true;
    }
}
