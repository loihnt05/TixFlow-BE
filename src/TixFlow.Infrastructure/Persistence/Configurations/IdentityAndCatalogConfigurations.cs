using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Organizers;

namespace TixFlow.Infrastructure.Persistence.Configurations;

internal static class IdentityAndCatalogConfigurations
{
    public static void ConfigureIdentity(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Email).HasMaxLength(320).IsRequired();
            entity.Property(item => item.NormalizedEmail).HasMaxLength(320).IsRequired();
            entity.Property(item => item.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(item => item.PhoneNumber).HasMaxLength(32);
            entity.Property(item => item.PasswordHash).HasMaxLength(500);
            entity.Property(item => item.IdentitySubject).HasMaxLength(255);
            entity.HasIndex(item => item.IdentitySubject).IsUnique()
                .HasDatabaseName("ux_users_identity_subject");
            entity.Property(item => item.Role).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.HasIndex(item => item.NormalizedEmail).IsUnique();
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("refresh_tokens");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TokenHash).HasMaxLength(128).IsRequired();
            entity.Property(item => item.ReplacedByTokenHash).HasMaxLength(128);
            entity.Property(item => item.CreatedByIp).HasMaxLength(64);
            entity.Property(item => item.RevokedByIp).HasMaxLength(64);
            entity.HasIndex(item => item.TokenHash).IsUnique();
            entity.HasIndex(item => new { item.UserId, item.ExpiresAtUtc });
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Organizer>(entity =>
        {
            entity.ToTable("organizers");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(180).IsRequired();
            entity.Property(item => item.Slug).HasMaxLength(180).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(2000).IsRequired();
            entity.Property(item => item.ContactEmail).HasMaxLength(320).IsRequired();
            entity.Property(item => item.AvatarUrl).HasMaxLength(1000);
            entity.Property(item => item.WebsiteUrl).HasMaxLength(500);
            entity.Property(item => item.IsVerified);
            entity.Property(item => item.FollowerCount);
            entity.Property(item => item.EventCount);
            entity.HasIndex(item => item.Slug).IsUnique();
            entity.HasIndex(item => item.OwnerUserId).IsUnique();
            entity.HasOne(item => item.OwnerUser)
                .WithMany()
                .HasForeignKey(item => item.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    public static void ConfigureVenuesAndEvents(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Venue>(entity =>
        {
            entity.ToTable("venues");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(180).IsRequired();
            entity.Property(item => item.AddressLine).HasMaxLength(300).IsRequired();
            entity.Property(item => item.Ward).HasMaxLength(120);
            entity.Property(item => item.District).HasMaxLength(120);
            entity.Property(item => item.City).HasMaxLength(120).IsRequired();
            entity.Property(item => item.CountryCode).HasMaxLength(2).IsRequired();
            entity.Property(item => item.TimeZone).HasMaxLength(80).IsRequired();
            entity.HasIndex(item => new { item.OrganizerId, item.Name });
            entity.HasOne(item => item.Organizer)
                .WithMany(item => item.Venues)
                .HasForeignKey(item => item.OrganizerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Event>(entity =>
        {
            entity.ToTable("events");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(240).IsRequired();
            entity.Property(item => item.Slug).HasMaxLength(240).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(5000).IsRequired();
            entity.Property(item => item.Category).HasMaxLength(100).IsRequired();
            entity.Property(item => item.ImageUrl).HasMaxLength(1000);
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => new { item.OrganizerId, item.Slug }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.SaleStartsAtUtc });
            entity.HasOne(item => item.Organizer)
                .WithMany(item => item.Events)
                .HasForeignKey(item => item.OrganizerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Venue)
                .WithMany(item => item.Events)
                .HasForeignKey(item => item.VenueId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<EventSession>(entity =>
        {
            entity.ToTable(
                "event_sessions",
                table => table.HasCheckConstraint(
                    "ck_event_sessions_time",
                    "ends_at_utc > starts_at_utc"));
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(180).IsRequired();
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => new { item.EventId, item.StartsAtUtc }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.StartsAtUtc });
            entity.HasOne(item => item.Event)
                .WithMany(item => item.Sessions)
                .HasForeignKey(item => item.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketType>(entity =>
        {
            entity.ToTable(
                "ticket_types",
                table =>
                {
                    table.HasCheckConstraint("ck_ticket_types_price", "price >= 0");
                    table.HasCheckConstraint("ck_ticket_types_capacity", "capacity > 0");
                    table.HasCheckConstraint("ck_ticket_types_max_per_order", "max_per_order > 0");
                });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Code).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(1000);
            entity.Property(item => item.Price).HasPrecision(14, 2);
            entity.Property(item => item.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            entity.Property(item => item.InventoryMode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => new { item.EventSessionId, item.Code }).IsUnique();
            entity.HasOne(item => item.EventSession)
                .WithMany(item => item.TicketTypes)
                .HasForeignKey(item => item.EventSessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Seat>(entity =>
        {
            entity.ToTable("seats");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Section).HasMaxLength(80).IsRequired();
            entity.Property(item => item.RowLabel).HasMaxLength(20).IsRequired();
            entity.Property(item => item.SeatNumber).HasMaxLength(20).IsRequired();
            entity.HasIndex(item => new
            {
                item.EventSessionId,
                item.Section,
                item.RowLabel,
                item.SeatNumber
            }).IsUnique();
            entity.HasIndex(item => item.TicketTypeId);
            entity.HasOne(item => item.EventSession)
                .WithMany(item => item.Seats)
                .HasForeignKey(item => item.EventSessionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.TicketType)
                .WithMany(item => item.Seats)
                .HasForeignKey(item => item.TicketTypeId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
