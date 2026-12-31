using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VentureHerdManager.Api.Data;
using VentureHerdManager.Api.DTOs;
using VentureHerdManager.Api.Models;
using VentureHerdManager.Api.Services;
using Xunit;

namespace VentureHerdManager.Api.Tests;

public sealed class LegacyGestationDateRepairTests
{
    [Fact]
    public async Task RepairTargetsOnlyConfirmedLegacyOffsetsOnCurrentServices()
    {
        await using var context = CreateContext();
        var date = new DateTime(2026, 11, 15);
        BreedingEvent Add(int animalId, BreedingType type, int? days,
            PregnancyStatus status = PregnancyStatus.Pregnant, DateTime? service = null)
        {
            var bred = service ?? date;
            var record = new BreedingEvent
            {
                AnimalId = animalId, BreedingDate = bred, SireUsed = "Test",
                BreedingType = type, PregnancyStatus = status,
                ExpectedDueDate = days.HasValue ? bred.AddDays(days.Value) : null
            };
            context.BreedingEvents.Add(record);
            return record;
        }

        // The exact production issue plus a normal day-seven implant.
        var major = Add(1, BreedingType.AI, 280);
        var implant = Add(2, BreedingType.EmbryoTransfer, 273);
        Add(3, BreedingType.AI, 283); // already correct
        Add(4, BreedingType.AI, 281); // custom date
        Add(5, BreedingType.AI, 280, PregnancyStatus.Open);
        Add(6, BreedingType.AI, null); // completed/null projection
        Add(7, BreedingType.AI, 280); // superseded
        Add(7, BreedingType.AI, 283, service: date.AddDays(21));
        Add(8, BreedingType.AI, 280); // later calving
        context.CalvingEvents.Add(new CalvingEvent
        {
            AnimalId = 8, CalvingDate = date.AddDays(281)
        });
        Add(9, BreedingType.EmbryoTransfer, 287); // ambiguous heat/implant date
        var verifiedImplant = Add(10, BreedingType.EmbryoTransfer, 287);
        await context.SaveChangesAsync();
        context.EmbryoRecords.Add(new EmbryoRecord
        {
            BreedingEventId = verifiedImplant.BreedingEventId,
            ImplantDate = DateOnly.FromDateTime(date),
            Status = EmbryoStatus.Successful
        });
        await context.SaveChangesAsync();

        var regular = await LegacyGestationDateRepair.Candidates(context, false).ToListAsync();
        var embryos = await LegacyGestationDateRepair.Candidates(context, true).ToListAsync();
        Assert.Equal(major.BreedingEventId, Assert.Single(regular).BreedingEventId);
        Assert.Equal(
            new[] { implant.BreedingEventId, verifiedImplant.BreedingEventId }.OrderBy(id => id),
            embryos.Select(b => b.BreedingEventId).OrderBy(id => id));
    }

    [Fact]
    public async Task LegacyHeatServiceUsesTheSharedGestationRules()
    {
        await using var context = CreateContext();
        var heatService = new HeatService(context);
        heatService.RecordHeat(1, new RecordHeatRequest
        {
            HeatDateTime = new DateTime(2026, 11, 15), WasBred = true,
            BreedingType = BreedingType.AI, SireUsed = "Major"
        });
        var breeding = await context.BreedingEvents.SingleAsync();
        Assert.Equal(new DateTime(2027, 8, 25), breeding.ExpectedDueDate);
        Assert.Equal(new DateTime(2027, 6, 26), breeding.RecommendedDryOffDate);
        Assert.Equal(new DateTime(2027, 8, 4), breeding.CloseUpDate);
    }

    [Fact]
    public void RepairCandidatePredicatesTranslateForSqlServer()
    {
        using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer("Server=localhost;Database=Test;Integrated Security=true;TrustServerCertificate=true")
                .Options, CreateDemoContext());
        Assert.Contains("DATEADD", LegacyGestationDateRepair.Candidates(context, false).ToQueryString());
        Assert.Contains("DATEADD", LegacyGestationDateRepair.Candidates(context, true).ToQueryString());
    }

    private static DemoSessionContext CreateDemoContext() => new(
        new HttpContextAccessor(),
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DemoMode:Enabled"] = "false" }).Build());

    private static ApplicationDbContext CreateContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"gestation-repair-{Guid.NewGuid():N}").Options,
        CreateDemoContext());
}
