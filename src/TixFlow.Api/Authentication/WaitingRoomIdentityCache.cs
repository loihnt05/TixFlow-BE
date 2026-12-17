using Microsoft.Extensions.Caching.Memory;
using TixFlow.Application.Identity;
using TixFlow.Domain.Identity;

namespace TixFlow.Api.Authentication;

/// <summary>
/// Short-TTL, bounded read cache for verified Active users used strictly by high-frequency
/// read-only waiting-room status polling (GET /api/v1/waiting-room/status).
/// Non-active users are never cached, and any claim change forces a live PostgreSQL sync.
/// </summary>
public sealed class WaitingRoomIdentityCache : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 20_000 });
    private readonly TimeSpan ttl;

    public WaitingRoomIdentityCache(IConfiguration configuration)
        : this(TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("WaitingRoom:IdentityCacheSeconds", 5), 0, 30)))
    {
    }

    public WaitingRoomIdentityCache(TimeSpan ttl)
    {
        this.ttl = ttl < TimeSpan.Zero ? TimeSpan.Zero : ttl;
    }

    public bool IsEnabled => ttl > TimeSpan.Zero;

    public bool TryGetActive(IdentityProfile profile, out User user)
    {
        user = null!;
        if (!IsEnabled || string.IsNullOrWhiteSpace(profile.Subject))
            return false;

        if (!cache.TryGetValue(profile.Subject, out User? cached) || cached is null)
            return false;

        string email = profile.Email.Trim();
        string normalizedEmail = email.ToUpperInvariant();
        if (cached.Status != UserStatus.Active
            || cached.Email != email
            || cached.NormalizedEmail != normalizedEmail
            || cached.DisplayName != profile.Name
            || cached.Role != profile.PrimaryRole
            || (cached.PhoneNumber is null && profile.PhoneNumber is not null))
        {
            return false;
        }

        user = cached;
        return true;
    }

    public void RememberActive(User user)
    {
        if (!IsEnabled || user.Status != UserStatus.Active || string.IsNullOrWhiteSpace(user.IdentitySubject))
            return;

        cache.Set(user.IdentitySubject, user, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Size = 1
        });
    }

    public void Invalidate(string subject)
    {
        if (!string.IsNullOrWhiteSpace(subject))
            cache.Remove(subject);
    }

    public void Dispose() => cache.Dispose();
}
