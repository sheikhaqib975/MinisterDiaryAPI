using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize(Roles = "Secretariat")]
[Route("api/secretariat")]
public class SecretariatController(AppDbContext db) : DiaryApiController(db)
{
    [HttpGet("dashboard")]
    [HttpGet("/api/dashboard/secretariat")]
    public async Task<IActionResult> Dashboard()
    {
        var query = MyMeetings();
        var meetings = await query.CountAsync();
        var reschedules = await query.CountAsync(m => m.Status == "Rescheduled" || m.Status == "RescheduleRequested");
        var cancelled = await query.CountAsync(m => m.Status == "Cancelled");
        var scheduled = await query.CountAsync(m => m.Status == "Scheduled" || m.Status == "Accepted");
        var upcoming = await query.Where(m => m.Date >= DateTime.Today).OrderBy(m => m.Date).ThenBy(m => m.StartTime)
            .Take(20).Select(m => new { m.Id, m.Title, m.Date, m.StartTime, m.EndTime, m.Status, m.Venue }).ToListAsync();
        return Ok(new { meetings, reschedules, cancelled, scheduled,
            counts = new { meetings, reschedule = reschedules, cancel = cancelled, schedule = scheduled },
            upcomingMeetings = upcoming });
    }
}
