using Microsoft.EntityFrameworkCore;
using VentureHerdManager.Api.Data;
using VentureHerdManager.Api.Models;

namespace VentureHerdManager.Api.Services;

/// <summary>
/// Repairs the known obsolete gestation calculations on current services.
/// Past services, null due dates, failed pregnancies, and nonstandard
/// manually entered dates are not modified.
/// </summary>
public static class LegacyGestationDateRepair
{
    public static IQueryable<BreedingEvent> Candidates(
        ApplicationDbContext context, bool embryoTransfer)
    {
        var current = context.BreedingEvents
            .IgnoreQueryFilters()
            .CurrentReproductiveEvents(context)
            .Where(b => b.ExpectedDueDate.HasValue
                && (b.PregnancyStatus == PregnancyStatus.Pregnant
                    || b.PregnancyStatus == PregnancyStatus.Unconfirmed
                    || b.PregnancyStatus == PregnancyStatus.Recheck));

        // A linked embryo overrides the stored breeding type. If a linked
        // implant date disagrees with the breeding date, leave it for review.
        if (!embryoTransfer)
        {
            return current.Where(b =>
                b.BreedingType != BreedingType.EmbryoTransfer
                && !context.EmbryoRecords.Any(e => e.BreedingEventId == b.BreedingEventId)
                && b.ExpectedDueDate!.Value.Date == b.BreedingDate.Date.AddDays(280));
        }

        return current.Where(b =>
            (b.BreedingType == BreedingType.EmbryoTransfer
                || context.EmbryoRecords.Any(e => e.BreedingEventId == b.BreedingEventId))
            && !context.EmbryoRecords.Any(e => e.BreedingEventId == b.BreedingEventId
                && (!e.ImplantDate.HasValue
                    || e.ImplantDate.Value != DateOnly.FromDateTime(b.BreedingDate)))
            && (b.ExpectedDueDate!.Value.Date == b.BreedingDate.Date.AddDays(273)
                // The old heat service also used 287. Change such a record
                // only when an actual matching implant date is on file.
                || (b.ExpectedDueDate.Value.Date == b.BreedingDate.Date.AddDays(287)
                    && context.EmbryoRecords.Any(e => e.BreedingEventId == b.BreedingEventId
                        && e.ImplantDate == DateOnly.FromDateTime(b.BreedingDate)))));
    }

    // Called only in the production database initialization path. Set-based
    // updates re-evaluate the predicate atomically, so concurrent API edits
    // which already corrected a due date will not be overwritten.
    public static async Task<int> RepairAsync(ApplicationDbContext context)
    {
        var regular = await RepairTypeAsync(context, false,
            ReproductiveEventRules.StandardGestationDays);
        var embryo = await RepairTypeAsync(context, true,
            ReproductiveEventRules.EmbryoTransferGestationDays);
        return regular + embryo;
    }

    private static Task<int> RepairTypeAsync(
        ApplicationDbContext context, bool embryoTransfer, int gestationDays)
    {
        var dryOffDays = gestationDays - ReproductiveEventRules.DryPeriodDays;
        var closeUpDays = gestationDays - ReproductiveEventRules.CloseUpDays;
        return Candidates(context, embryoTransfer)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(b => b.ExpectedDueDate, b => (DateTime?)b.BreedingDate.AddDays(gestationDays))
                .SetProperty(b => b.RecommendedDryOffDate, b => (DateTime?)b.BreedingDate.AddDays(dryOffDays))
                .SetProperty(b => b.CloseUpDate, b => (DateTime?)b.BreedingDate.AddDays(closeUpDays))
                .SetProperty(b => b.UpdatedAt, b => DateTime.UtcNow)
                .SetProperty(b => b.UpdatedBy, "Gestation rules correction"));
    }
}
