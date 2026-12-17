using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Organizers;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;
using static TixFlow.Api.Modules.Events.CatalogResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class OrganizerManagementHandlers
{
    public static async Task<IResult> GetMyOrganizerAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        Organizer? organizer = await dbContext.Organizers.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OwnerUserId == user.Id, cancellationToken);
        return organizer is null ? NotFound("ORGANIZER_NOT_FOUND", "Organizer profile was not found.")
            : Results.Ok(ToResponse(organizer));
    }

    public static async Task<IResult> CreateMyOrganizerAsync(
        OrganizerRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        if (await dbContext.Organizers.AnyAsync(item => item.OwnerUserId == user.Id, cancellationToken))
            return Conflict("ORGANIZER_ALREADY_EXISTS", "This user already has an organizer profile.");

        return await CreateOrganizerCoreAsync(user.Id, request, dbContext, cancellationToken);
    }

    public static async Task<IResult> UpdateMyOrganizerAsync(
        OrganizerRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        Organizer? organizer = await dbContext.Organizers
            .SingleOrDefaultAsync(item => item.OwnerUserId == user.Id, cancellationToken);
        return organizer is null ? NotFound("ORGANIZER_NOT_FOUND", "Organizer profile was not found.")
            : await UpdateOrganizerCoreAsync(organizer, request, dbContext, cancellationToken);
    }

    public static async Task<IResult> GetOrganizersAsync(
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        OrganizerResponse[] organizers = await dbContext.Organizers.AsNoTracking()
            .OrderBy(item => item.Name)
            .Select(item => new OrganizerResponse(
                item.Id, item.OwnerUserId, item.Name, item.Slug, item.Description,
                item.ContactEmail, item.CreatedAtUtc, item.UpdatedAtUtc))
            .ToArrayAsync(cancellationToken);
        return Results.Ok(organizers);
    }

    public static async Task<IResult> GetOrganizerAsync(
        Guid organizerId,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Organizer? organizer = await dbContext.Organizers.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == organizerId, cancellationToken);
        return organizer is null ? NotFound("ORGANIZER_NOT_FOUND", "Organizer profile was not found.")
            : Results.Ok(ToResponse(organizer));
    }

    public static async Task<IResult> CreateOrganizerAsync(
        AdminOrganizerRequest request,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        User? owner = await dbContext.Users.SingleOrDefaultAsync(item => item.Id == request.OwnerUserId, cancellationToken);
        if (owner is null || owner.Role != UserRole.Organizer)
            return BadRequest("INVALID_ORGANIZER_OWNER", "Owner must be an existing Organizer user.");
        if (await dbContext.Organizers.AnyAsync(item => item.OwnerUserId == owner.Id, cancellationToken))
            return Conflict("ORGANIZER_ALREADY_EXISTS", "This user already has an organizer profile.");
        return await CreateOrganizerCoreAsync(owner.Id, request.Profile, dbContext, cancellationToken);
    }

    public static async Task<IResult> UpdateOrganizerAsync(
        Guid organizerId,
        OrganizerRequest request,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Organizer? organizer = await dbContext.Organizers
            .SingleOrDefaultAsync(item => item.Id == organizerId, cancellationToken);
        return organizer is null ? NotFound("ORGANIZER_NOT_FOUND", "Organizer profile was not found.")
            : await UpdateOrganizerCoreAsync(organizer, request, dbContext, cancellationToken);
    }

    public static async Task<IResult> DeleteOrganizerAsync(
        Guid organizerId,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Organizer? organizer = await dbContext.Organizers
            .Include(item => item.Events).Include(item => item.Venues)
            .SingleOrDefaultAsync(item => item.Id == organizerId, cancellationToken);
        if (organizer is null) return NotFound("ORGANIZER_NOT_FOUND", "Organizer profile was not found.");
        if (organizer.Events.Count > 0 || organizer.Venues.Count > 0)
            return Conflict("ORGANIZER_IN_USE", "Organizer profiles with events or venues cannot be deleted.");
        dbContext.Organizers.Remove(organizer);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    public static async Task<IResult> GetUsersAsync(
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        ManagedUserResponse[] users = await dbContext.Users.AsNoTracking()
            .OrderBy(item => item.Role)
            .ThenBy(item => item.Email)
            .Select(item => new ManagedUserResponse(
                item.Id,
                item.Email,
                item.DisplayName,
                item.PhoneNumber,
                item.Role.ToString(),
                item.Status.ToString(),
                item.CreatedAtUtc))
            .ToArrayAsync(cancellationToken);
        return Results.Ok(users);
    }

    private static async Task<IResult> CreateOrganizerCoreAsync(
        Guid ownerUserId,
        OrganizerRequest request,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        string slug = Slug(request.Slug, request.Name);
        try
        {
            var organizer = new Organizer(ownerUserId, request.Name, slug, request.ContactEmail);
            organizer.Update(request.Name, slug, request.Description ?? string.Empty, request.ContactEmail);
            dbContext.Organizers.Add(organizer);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/v1/management/organizers/{organizer.Id}", ToResponse(organizer));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_ORGANIZER", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("ORGANIZER_CONFLICT", "Organizer slug or owner is already in use.");
        }
    }

    private static async Task<IResult> UpdateOrganizerCoreAsync(
        Organizer organizer,
        OrganizerRequest request,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        try
        {
            organizer.Update(request.Name, Slug(request.Slug, request.Name),
                request.Description ?? string.Empty, request.ContactEmail);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToResponse(organizer));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_ORGANIZER", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("ORGANIZER_CONFLICT", "Organizer slug is already in use.");
        }
    }
}
