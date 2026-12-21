using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TixFlow.Api.Authentication;
using TixFlow.Application.Identity;
using TixFlow.Domain.Identity;

namespace TixFlow.Api.Tests;

public sealed class WaitingRoomPerformanceAndCacheTests
{
    private static User CreateUser(
        string subject,
        string email = "alice@tixflow.test",
        string name = "Alice",
        UserRole role = UserRole.Customer,
        UserStatus status = UserStatus.Active,
        string? phone = null)
    {
        var user = new User(email, name, "oidc-placeholder", role);
        typeof(User).GetProperty(nameof(User.IdentitySubject))!.SetValue(user, subject);
        typeof(User).GetProperty(nameof(User.Status))!.SetValue(user, status);
        typeof(User).GetProperty(nameof(User.PhoneNumber))!.SetValue(user, phone);
        return user;
    }

    [Fact]
    public void IdentityCache_ReturnsCachedActiveUserWhenClaimsMatch()
    {
        using var cache = new WaitingRoomIdentityCache(TimeSpan.FromSeconds(5));
        User user = CreateUser("sub-1", "alice@tixflow.test", "Alice", UserRole.Customer);
        var profile = new IdentityProfile("sub-1", "alice@tixflow.test", "Alice", ["Customer"]);

        cache.RememberActive(user);

        Assert.True(cache.TryGetActive(profile, out User cached));
        Assert.Same(user, cached);
    }

    [Fact]
    public void IdentityCache_MissesWhenClaimEmailNameRoleOrPhoneChanges()
    {
        using var cache = new WaitingRoomIdentityCache(TimeSpan.FromSeconds(5));
        User user = CreateUser("sub-2", "alice@tixflow.test", "Alice", UserRole.Customer, phone: null);
        cache.RememberActive(user);

        Assert.False(cache.TryGetActive(new IdentityProfile("sub-2", "new@tixflow.test", "Alice", ["Customer"]), out _));
        Assert.False(cache.TryGetActive(new IdentityProfile("sub-2", "alice@tixflow.test", "Alice New", ["Customer"]), out _));
        Assert.False(cache.TryGetActive(new IdentityProfile("sub-2", "alice@tixflow.test", "Alice", ["Organizer"]), out _));
        Assert.False(cache.TryGetActive(new IdentityProfile("sub-2", "alice@tixflow.test", "Alice", ["Customer"], "+84901234567"), out _));
    }

    [Theory]
    [InlineData(UserStatus.Suspended)]
    [InlineData(UserStatus.Disabled)]
    public void IdentityCache_NeverCachesNonActiveUsers(UserStatus nonActiveStatus)
    {
        using var cache = new WaitingRoomIdentityCache(TimeSpan.FromSeconds(5));
        User user = CreateUser("sub-blocked", status: nonActiveStatus);
        var profile = new IdentityProfile("sub-blocked", "alice@tixflow.test", "Alice", ["Customer"]);

        cache.RememberActive(user);

        Assert.False(cache.TryGetActive(profile, out _));
    }

    [Fact]
    public void IdentityCache_InvalidateEvictsImmediatelyAndZeroTtlDisablesCache()
    {
        using var cache = new WaitingRoomIdentityCache(TimeSpan.FromSeconds(5));
        User user = CreateUser("sub-evict");
        var profile = new IdentityProfile("sub-evict", "alice@tixflow.test", "Alice", ["Customer"]);
        cache.RememberActive(user);
        Assert.True(cache.TryGetActive(profile, out _));

        cache.Invalidate("sub-evict");
        Assert.False(cache.TryGetActive(profile, out _));

        using var disabled = new WaitingRoomIdentityCache(TimeSpan.Zero);
        Assert.False(disabled.IsEnabled);
        disabled.RememberActive(user);
        Assert.False(disabled.TryGetActive(profile, out _));
    }

    [Fact]
    public async Task LocalUserMiddleware_UsesCacheOnlyOnWaitingRoomStatusPollsAndAlwaysSyncsMutations()
    {
        using var cache = new WaitingRoomIdentityCache(TimeSpan.FromSeconds(5));
        User activeUser = CreateUser("sub-poll", "poll@tixflow.test", "Poller", UserRole.Customer);
        var sync = new CountingUserSynchronizer(activeUser);
        var config = new ConfigurationBuilder().Build();
        var middleware = new LocalUserMiddleware(_ => Task.CompletedTask, config, NullLogger<LocalUserMiddleware>.Instance);

        IServiceProvider services = new ServiceCollection()
            .AddSingleton(cache)
            .BuildServiceProvider();

        // 1. POST /waiting-room/join always hits synchronizer and warms cache.
        await middleware.InvokeAsync(CreateAuthedContext("POST", "/api/v1/waiting-room/join", services, activeUser), sync);
        Assert.Equal(1, sync.Calls);

        // 2. Subsequent GET /waiting-room/status polls hit cache with 0 DB synchronizer calls.
        await middleware.InvokeAsync(CreateAuthedContext("GET", "/api/v1/waiting-room/status", services, activeUser), sync);
        await middleware.InvokeAsync(CreateAuthedContext("GET", "/api/v1/waiting-room/status", services, activeUser), sync);
        Assert.Equal(1, sync.Calls);

        // 3. POST /holds NEVER uses cache and always verifies live user state in PostgreSQL.
        await middleware.InvokeAsync(CreateAuthedContext("POST", "/api/v1/holds", services, activeUser), sync);
        Assert.Equal(2, sync.Calls);
    }

    private static DefaultHttpContext CreateAuthedContext(
        string method, string path, IServiceProvider services, User user)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = method;
        context.Request.Path = path;
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute { Policy = "Customer" }),
            "test-endpoint"));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", user.IdentitySubject!),
            new Claim("email", user.Email),
            new Claim("preferred_username", "poller"),
            new Claim("name", user.DisplayName),
            new Claim("roles", user.Role.ToString())
        ], "Bearer"));
        return context;
    }

    private sealed class CountingUserSynchronizer(User user) : ILocalUserSynchronizer
    {
        public int Calls { get; private set; }

        public Task<User> SynchronizeAsync(IdentityProfile profile, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(user);
        }
    }
}
