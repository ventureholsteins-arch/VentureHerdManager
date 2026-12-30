using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VentureHerdManager.Api.Data;
using VentureHerdManager.Api.Models;
using VentureHerdManager.Api.Services;

namespace VentureHerdManager.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DryOffEventsController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public DryOffEventsController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpGet("animal/{animalId}")]
    public async Task<ActionResult<List<DryOffEvent>>> GetByAnimal(int animalId)
    {
        return await _context.DryOffEvents
            .Where(d => d.AnimalId == animalId)
            .OrderByDescending(d => d.DryOffDate)
            .ToListAsync();
    }

    public sealed record DryOffDateCorrection(DateOnly ExpectedDate, DateOnly CorrectedDate);

    [HttpPut("{dryOffEventId:int}/date")]
    public async Task<ActionResult<DryOffEvent>> CorrectDate(
        int dryOffEventId,
        DryOffDateCorrection correction,
        [FromServices] HerdDataAdminAccess admin,
        CancellationToken ct)
    {
        if (!admin.IsAuthorized(Request)) return Unauthorized();
        if (correction.ExpectedDate == default || correction.CorrectedDate == default ||
            correction.CorrectedDate > DateOnly.FromDateTime(DateTime.UtcNow))
            return BadRequest("A valid historical dry-off date is required.");

        var dry = await _context.DryOffEvents.FirstOrDefaultAsync(
            d => d.DryOffEventId == dryOffEventId, ct);
        if (dry == null) return NotFound();

        var previous = DateOnly.FromDateTime(dry.DryOffDate);
        if (previous == correction.CorrectedDate) return Ok(dry);
        if (previous != correction.ExpectedDate)
            return Conflict("This dry-off date has changed. Refresh before editing.");

        var corrected = dry.DryOffDate.AddDays(correction.CorrectedDate.DayNumber - previous.DayNumber);
        var duplicate = await _context.DryOffEvents.AnyAsync(d =>
            d.AnimalId == dry.AnimalId && d.DryOffEventId != dryOffEventId &&
            d.DryOffDate.Date == corrected.Date, ct);
        if (duplicate) return Conflict("A dry-off record already exists on that date.");

        dry.DryOffDate = corrected;
        dry.UpdatedAt = DateTime.UtcNow;
        dry.UpdatedBy = "Herd admin";
        _context.AnimalNotes.Add(new AnimalNote
        {
            AnimalId = dry.AnimalId,
            NoteDate = DateTime.UtcNow,
            NoteText = $"Dry-off date corrected: {previous:yyyy-MM-dd} → {correction.CorrectedDate:yyyy-MM-dd}. Original event #{dryOffEventId} retained.",
            CreatedBy = "Herd admin"
        });
        // Update the original record without changing the cow's current stage.
        await _context.SaveChangesAsync(ct);
        return Ok(dry);
    }

    [HttpPost]
    public async Task<ActionResult<DryOffEvent>> Create(DryOffEvent dryOff)
    {
        var animal = await _context.Animals
            .FirstOrDefaultAsync(a => a.AnimalId == dryOff.AnimalId);

        if (animal == null)
        {
            return NotFound($"Animal {dryOff.AnimalId} was not found.");
        }

        _context.DryOffEvents.Add(dryOff);

        animal.AnimalStage = AnimalStage.Dry;

        await _context.SaveChangesAsync();

        return CreatedAtAction(
            nameof(GetByAnimal),
            new { animalId = dryOff.AnimalId },
            dryOff
        );
    }
}