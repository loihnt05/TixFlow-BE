using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;

namespace TixFlow.Infrastructure.Persistence.Configurations;

internal static class BookingAndInventoryConfigurations
{
    public static void ConfigureBooking(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TicketInventory>(entity =>
        {
            entity.ToTable(
                "ticket_inventories",
                table =>
                {
                    table.HasCheckConstraint("ck_ticket_inventories_total", "total_quantity > 0");
                    table.HasCheckConstraint("ck_ticket_inventories_held", "held_quantity >= 0");
                    table.HasCheckConstraint("ck_ticket_inventories_sold", "sold_quantity >= 0");
                    table.HasCheckConstraint(
                        "ck_ticket_inventories_available",
                        "held_quantity + sold_quantity <= total_quantity");
                });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => item.TicketTypeId).IsUnique();
            entity.HasOne(item => item.TicketType)
                .WithOne(item => item.Inventory)
                .HasForeignKey<TicketInventory>(item => item.TicketTypeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Hold>(entity =>
        {
            entity.ToTable(
                "holds",
                table => table.HasCheckConstraint("ck_holds_total", "total_amount >= 0"));
            entity.HasKey(item => item.Id);
            entity.Property(item => item.IdempotencyKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(item => item.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            entity.Property(item => item.TotalAmount).HasPrecision(14, 2);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => new { item.UserId, item.IdempotencyKey }).IsUnique();
            entity.HasIndex(item => item.AdmissionQueueId).IsUnique()
                .HasDatabaseName("ux_holds_admission_queue_id");
            entity.HasIndex(item => new { item.Status, item.ExpiresAtUtc });
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.EventSession)
                .WithMany()
                .HasForeignKey(item => item.EventSessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<HoldItem>(entity =>
        {
            entity.ToTable(
                "hold_items",
                table =>
                {
                    table.HasCheckConstraint("ck_hold_items_quantity", "quantity > 0");
                    table.HasCheckConstraint("ck_hold_items_price", "unit_price >= 0");
                });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.UnitPrice).HasPrecision(14, 2);
            entity.Property(item => item.TicketTypeNameSnapshot).HasMaxLength(160).IsRequired();
            entity.Property(item => item.ServiceFee).HasPrecision(14, 2);
            entity.HasIndex(item => item.HoldId);
            entity.HasOne(item => item.Hold)
                .WithMany(item => item.Items)
                .HasForeignKey(item => item.HoldId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.TicketType)
                .WithMany()
                .HasForeignKey(item => item.TicketTypeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SeatAllocation>(entity =>
        {
            entity.ToTable("seat_allocations");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.HasIndex(item => item.SeatId)
                .IsUnique()
                .HasFilter("status IN ('Held', 'Sold')");
            entity.HasIndex(item => new { item.Status, item.ExpiresAtUtc });
            entity.HasOne(item => item.Seat)
                .WithMany(item => item.Allocations)
                .HasForeignKey(item => item.SeatId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.HoldItem)
                .WithMany(item => item.SeatAllocations)
                .HasForeignKey(item => item.HoldItemId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.OrderItem)
                .WithMany(item => item.SeatAllocations)
                .HasForeignKey(item => item.OrderItemId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
