using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Common;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Messaging;
using TixFlow.Domain.Orders;
using TixFlow.Domain.Organizers;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence.Configurations;

namespace TixFlow.Infrastructure.Persistence;

public sealed class TixFlowDbContext(DbContextOptions<TixFlowDbContext> options)
    : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Organizer> Organizers => Set<Organizer>();

    public DbSet<Venue> Venues => Set<Venue>();

    public DbSet<Event> Events => Set<Event>();

    public DbSet<EventSession> EventSessions => Set<EventSession>();

    public DbSet<TicketType> TicketTypes => Set<TicketType>();

    public DbSet<Seat> Seats => Set<Seat>();

    public DbSet<TicketInventory> TicketInventories => Set<TicketInventory>();

    public DbSet<Hold> Holds => Set<Hold>();

    public DbSet<HoldItem> HoldItems => Set<HoldItem>();

    public DbSet<SeatAllocation> SeatAllocations => Set<SeatAllocation>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderItem> OrderItems => Set<OrderItem>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<Ticket> Tickets => Set<Ticket>();

    public DbSet<PaymentWebhookEvent> PaymentWebhookEvents => Set<PaymentWebhookEvent>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<WaitingRoomPolicy> WaitingRoomPolicies => Set<WaitingRoomPolicy>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        IdentityAndCatalogConfigurations.ConfigureIdentity(modelBuilder);
        IdentityAndCatalogConfigurations.ConfigureVenuesAndEvents(modelBuilder);
        BookingAndInventoryConfigurations.ConfigureBooking(modelBuilder);
        OrdersAndOperationsConfigurations.ConfigureOrders(modelBuilder);
        OrdersAndOperationsConfigurations.ConfigureOperationalTables(modelBuilder);
    }
}
