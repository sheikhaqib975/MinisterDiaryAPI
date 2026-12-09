using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.DTOs;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize(Roles = "Minister,PA")]
[Route("api/diary")]
public class DiaryController(AppDbContext db) : DiaryApiController(db)
{
    [HttpGet("minister")]
    public async Task<IActionResult> GetMinisterDiary()
    {
        var diary = await MyDiaries().Where(d => d.Status == "Active").Select(d => new
        {
            diaryId = d.Id, d.MinisterId, ministerName = d.Minister!.FullName,
            d.Minister.Portfolio, d.PaId, paName = d.Pa == null ? null : d.Pa.FullName, d.Status
        }).SingleOrDefaultAsync();
        return diary == null ? NotFound() : Ok(diary);
    }

    [HttpGet]
    public async Task<IActionResult> Diary(DateTime? date)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var day = (date ?? DateTime.Today).Date;
        var items = await TimelineItems(diary.Id, day);
        return Ok(new { date = day, hours = "09:00–17:00", items });
    }

    [HttpGet("{diaryId:int}/timeline")]
    public async Task<IActionResult> Timeline(int diaryId, DateTime? date)
    {
        if (!await MyDiaries().AnyAsync(d => d.Id == diaryId)) return NotFound();
        return Ok(await TimelineItems(diaryId, (date ?? DateTime.Today).Date));
    }

    private async Task<object> TimelineItems(int diaryId, DateTime date) =>
        await Db.Meetings.Where(m => m.DiaryId == diaryId && m.Date == date)
            .OrderBy(m => m.StartTime).Select(m => new { m.Id, m.Date, m.StartTime, m.EndTime, m.Status, m.Title, m.Venue })
            .ToListAsync();

    [Authorize(Roles = "Minister")]
    [HttpGet("dashboard-stats")]
    [HttpGet("/api/dashboard/minister")]
    public async Task<IActionResult> Dashboard()
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var date = DateTime.Today;
        var monday = date.AddDays(-((int)date.DayOfWeek + 6) % 7);
        var sunday = monday.AddDays(7);
        var query = Db.Meetings.Where(m => m.DiaryId == diary.Id);
        var meetings = await query.CountAsync();
        var thisWeek = await query.CountAsync(m => m.Date >= monday && m.Date < sunday);
        var cancelled = await query.CountAsync(m => m.Date >= monday && m.Date < sunday && m.Status == "Cancelled");
        var todayMeetings = await TimelineItems(diary.Id, date);
        var today = await query.CountAsync(m => m.Date == date);
        return Ok(new { meetings, today, thisWeek, cancelled, counts = new { meetings, today, thisWeek, cancelled }, todayMeetings });
    }

    [Authorize(Roles = "Minister")]
    [HttpGet("inherited-meetings")]
    [HttpGet("/api/inherited")]
    public async Task<IActionResult> GetInheritedMeetings()
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        return Ok(await Db.Meetings.Where(m => m.DiaryId == diary.Id && m.InheritedStatus != null)
            .OrderBy(m => m.Date).ThenBy(m => m.StartTime)
            .Select(m => new { m.Id, m.Title, m.Date, m.StartTime, m.EndTime, m.Venue, m.Status, m.InheritedStatus })
            .ToListAsync());
    }

    [Authorize(Roles = "Minister")]
    [HttpPut("/api/inherited/{id:int}/keep")]
    public Task<IActionResult> Keep(int id) => HandleInherited(id, new InheritedMeetingActionDto());

    [Authorize(Roles = "Minister")]
    [HttpPut("inherited-meetings/{id:int}/action")]
    public async Task<IActionResult> HandleInherited(int id, InheritedMeetingActionDto dto)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var meeting = await Db.Meetings.Include(m => m.FreeSlot).SingleOrDefaultAsync(m =>
            m.Id == id && m.DiaryId == diary.Id && m.InheritedStatus != null);
        if (meeting == null) return NotFound();
        if (meeting.InheritedStatus != "Pending") return Conflict(new { message = "This meeting was already reviewed." });
        switch (dto.Action)
        {
            case "Keep":
                meeting.InheritedStatus = "Keep";
                break;
            case "Reschedule":
                if (diary.PaId is not int pa) return Conflict(new { message = "Assign a PA first." });
                meeting.InheritedStatus = "Rescheduled";
                meeting.Status = "RescheduleRequested";
                meeting.RescheduleReason = dto.Reason;
                Notify(pa, "Inherited meeting reschedule requested", meeting.Title, "Meeting", id);
                break;
            case "Cancel":
                meeting.InheritedStatus = "Cancelled";
                meeting.Status = "Cancelled";
                meeting.CancelReason = dto.Reason;
                if (meeting.FreeSlot != null) meeting.FreeSlot.IsBooked = false;
                meeting.FreeSlotId = null;
                if (diary.PaId is int recipient) Notify(recipient, "Inherited meeting cancelled", meeting.Title, "Meeting", id);
                break;
            default:
                return BadRequest(new { message = "Choose Keep, Reschedule or Cancel." });
        }
        Audit("Inherited meeting reviewed", "Meetings", meeting.Title, id.ToString(), newValue: dto.Action);
        await Db.SaveChangesAsync();
        return Ok(new { meetingId = meeting.Id, meeting.Status, meeting.InheritedStatus });
    }
}
