using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.DTOs;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize(Roles = "Minister,PA,Secretariat")]
[Route("api/meetings")]
public class MeetingsController(AppDbContext db) : DiaryApiController(db)
{
    [HttpGet]
    [HttpGet("/api/secretariat/schedule")]
    public async Task<IActionResult> List(string? status, string? filter, DateTime? from, DateTime? to, bool bookedOnly = false)
    {
        var query = MyMeetings();
        status ??= filter;
        if (status is "Accepted" or "Scheduled") query = query.Where(m => m.Status == "Scheduled" || m.Status == "Accepted");
        else if (!string.IsNullOrEmpty(status) && status != "All") query = query.Where(m => m.Status == status);
        if (from.HasValue) query = query.Where(m => m.Date >= from.Value.Date);
        if (to.HasValue) query = query.Where(m => m.Date <= to.Value.Date);
        if (bookedOnly) query = query.Where(m => m.Status == "Scheduled" || m.Status == "Accepted" || m.Status == "Rescheduled");
        return Ok(await query.OrderBy(m => m.Date).ThenBy(m => m.StartTime)
            .Select(m => new { m.Id, m.Date, m.StartTime, m.EndTime, m.Status, m.Title, m.Venue })
            .ToListAsync());
    }

    [HttpGet("{id:int}")]
    [HttpGet("/api/secretariat/meetings/{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var meeting = await MyMeetings().SingleOrDefaultAsync(m => m.Id == id);
        if (meeting == null) return NotFound();
        var canSeeNotes = !User.IsInRole("Secretariat") || await Db.DiaryStaff.AnyAsync(s =>
            s.DiaryId == meeting.DiaryId && s.UserId == UserId && s.AccessLevel == "ViewWithNotes");
        return Ok(new { meeting.Id, meeting.Title, meeting.Date, meeting.StartTime, meeting.EndTime,
            meeting.DurationMinutes, meeting.Venue, meeting.AttendeeName, meeting.AttendeeOrganisation,
            attendeeEmail = User.IsInRole("Secretariat") ? null : meeting.AttendeeEmail,
            notes = canSeeNotes ? meeting.Notes : null, meeting.Status, meeting.ScheduledByName,
            meeting.ScheduledByRole, meeting.RescheduleReason });
    }

    [Authorize(Roles = "Minister")]
    [HttpPost("{id:int}/reschedule-request")]
    [HttpPut("{id:int}/reschedule-request")]
    public async Task<IActionResult> RequestReschedule(int id, RescheduleRequestDto dto)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var meeting = await Db.Meetings.SingleOrDefaultAsync(m => m.Id == id && m.DiaryId == diary.Id);
        if (meeting == null) return NotFound();
        if (meeting.Status is "Cancelled" or "Completed" or "Overridden") return Conflict();
        if (string.IsNullOrWhiteSpace(dto.Reason)) return BadRequest(new { message = "Enter a reason." });
        if (diary.PaId is not int pa) return Conflict(new { message = "Assign a PA first." });

        meeting.Status = "RescheduleRequested";
        meeting.RescheduleReason = dto.Reason.Trim();
        if (meeting.InheritedStatus != null) meeting.InheritedStatus = "Rescheduled";
        Notify(pa, "Minister requested reschedule", meeting.Title, "Meeting", id);
        Audit("Meeting reschedule requested", "Meetings", meeting.Title, id.ToString());
        await Db.SaveChangesAsync();
        return Ok(new { message = "Reschedule request recorded. PA notified." });
    }

    [Authorize(Roles = "Minister,PA")]
    [HttpPut("{id:int}/cancel")]
    public async Task<IActionResult> Cancel(int id, CancelMeetingDto dto)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var meeting = await Db.Meetings.Include(m => m.FreeSlot)
            .SingleOrDefaultAsync(m => m.Id == id && m.DiaryId == diary.Id);
        if (meeting == null) return NotFound();
        if (meeting.Status == "Cancelled") return Ok(new { meetingId = id, meeting.Status });
        if (meeting.Status == "Completed") return Conflict();
        meeting.Status = "Cancelled";
        meeting.CancelReason = dto.Reason;
        if (meeting.InheritedStatus != null) meeting.InheritedStatus = "Cancelled";
        if (meeting.FreeSlot != null) meeting.FreeSlot.IsBooked = false;
        meeting.FreeSlotId = null;
        var staff = await Db.DiaryStaff.Where(s => s.DiaryId == diary.Id).Select(s => s.UserId).ToListAsync();
        var recipients = staff.Append(diary.MinisterId);
        if (diary.PaId is int pa) recipients = recipients.Append(pa);
        if (User.IsInRole("Minister"))
            recipients = recipients.Concat(await Db.Users.Where(u => u.Role == "Admin" && u.IsActive)
                .Select(u => u.Id).ToListAsync());
        foreach (var user in recipients.Distinct().Where(user => user != UserId))
            Notify(user, "Meeting cancelled", meeting.Title, "Meeting", id);
        Audit("Meeting cancelled", "Meetings", meeting.Title, id.ToString());
        await Db.SaveChangesAsync();
        return Ok(new { message = "Meeting cancelled. Slot released.", meetingId = id });
    }
}
