using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;
using static TixFlow.Api.Modules.Events.CatalogResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class VenueManagementHandlers
{
    public static async Task<IResult> GetVenuesAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        IQueryable<Venue> query = Scope(dbContext.Venues.AsNoTracking(), context);
        Venue[] items = await query.OrderBy(item => item.Name).ToArrayAsync(cancellationToken);
        VenueResponse[] venues = items.Select(ToResponse).ToArray();
        return Results.Ok(venues);
    }

    public static async Task<IResult> GetVenueAsync(
        Guid venueId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Venue? venue = await Scope(dbContext.Venues.AsNoTracking(), context)
            .SingleOrDefaultAsync(item => item.Id == venueId, cancellationToken);
        return venue is null ? NotFound("VENUE_NOT_FOUND", "Venue was not found.") : Results.Ok(ToResponse(venue));
    }

    public static async Task<IResult> CreateVenueAsync(
        VenueRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Guid? organizerId = await ResolveOrganizerIdAsync(request.OrganizerId, context, dbContext, cancellationToken);
        if (!organizerId.HasValue) return BadRequest("ORGANIZER_REQUIRED", "Create an organizer profile first.");
        try
        {
            var venue = new Venue(organizerId.Value, request.Name, request.AddressLine, request.City);
            venue.Update(request.Name, request.AddressLine, request.Ward, request.District, request.City,
                request.CountryCode ?? "VN", request.TimeZone ?? "Asia/Ho_Chi_Minh");
            dbContext.Venues.Add(venue);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/v1/management/venues/{venue.Id}", ToResponse(venue));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_VENUE", exception.Message);
        }
    }

    public static async Task<IResult> UpdateVenueAsync(
        Guid venueId,
        VenueRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Venue? venue = await Scope(dbContext.Venues, context)
            .SingleOrDefaultAsync(item => item.Id == venueId, cancellationToken);
        if (venue is null) return NotFound("VENUE_NOT_FOUND", "Venue was not found.");
        try
        {
            venue.Update(request.Name, request.AddressLine, request.Ward, request.District, request.City,
                request.CountryCode ?? "VN", request.TimeZone ?? "Asia/Ho_Chi_Minh");
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToResponse(venue));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_VENUE", exception.Message);
        }
    }

    public static async Task<IResult> DeleteVenueAsync(
        Guid venueId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Venue? venue = await Scope(dbContext.Venues, context)
            .SingleOrDefaultAsync(item => item.Id == venueId, cancellationToken);
        if (venue is null) return NotFound("VENUE_NOT_FOUND", "Venue was not found.");
        dbContext.Venues.Remove(venue);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }
}
