using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.DTOs;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Route("api/cabinet")]
public class CabinetController(AppDbContext db) : DiaryApiController(db)
{
    [Authorize(Roles = "PM")]
    [HttpGet("/api/dashboard/pm")]
    [HttpGet("/api/cabinet-meetings")]
    public async Task<IActionResult> Dashboard()
    {
        var meetings = await Db.CabinetMeetings.OrderBy(c => c.Date).ThenBy(c => c.StartTime)
            .Select(c => new { c.Id, c.Title, c.Status, c.Date, c.StartTime, c.EndTime, c.Venue,
                awaitingReply = c.Attendees.Count(a => a.Status == "Pending") }).ToListAsync();
        var today = DateTime.Today;
        var upcoming = meetings.Where(c => c.Status == "Active" && c.Date >= today).ToList();
        return Ok(new
        {
            counts = new { cabinet = meetings.Count(c => c.Status == "Active"),
                thisWeek = upcoming.Count(c => c.Date < today.AddDays(7)),
                ministers = await Db.Users.CountAsync(u => u.Role == "Minister" && u.IsActive),
                awaitingReply = meetings.Where(c => c.Status == "Active").Sum(c => c.awaitingReply) },
            upcomingCabinetMeetings = upcoming, meetings
        });
    }

    [Authorize(Roles = "PM")]
    [HttpGet("/api/cabinet-meetings/{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var meeting = await Db.CabinetMeetings.Where(c => c.Id == id).Select(c => new
        {
            c.Id, c.Title, c.Date, c.StartTime, c.EndTime, c.Venue, c.Agenda, c.Status,
            attendees = c.Attendees.Select(a => new
            {
                a.MinisterId, ministerName = a.Minister!.FullName, a.Minister.Portfolio,
                a.Status, a.RejectReason, a.RespondedAt
            }).ToList()
        }).SingleOrDefaultAsync();
        return meeting == null ? NotFound() : Ok(meeting);
    }

    private IQueryable<Diary> AttendeeDiaries(List<int> ids) => Db.Diaries.Where(d =>
        d.Status == "Active" && d.Minister!.IsActive && d.Minister.Role == "Minister" &&
        (ids.Count == 0 || ids.Contains(d.MinisterId)));

    private IQueryable<Meeting> Clashes(int diaryId, ScheduleCabinetMeetingDto dto) =>
        Db.Meetings.Where(m => m.DiaryId == diaryId && m.Date == dto.Date.Date &&
            m.Status != "Cancelled" && m.Status != "Completed" &&
            string.Compare(m.StartTime, dto.EndTime) < 0 && string.Compare(m.EndTime, dto.StartTime) > 0);

    [Authorize(Roles = "PM")]
    [HttpPost("/api/cabinet-meetings/clash-check")]
    public async Task<IActionResult> ClashCheck(ScheduleCabinetMeetingDto dto)
    {
        if (dto.Date == default || !ValidTimes(dto.StartTime, dto.EndTime))
            return BadRequest(new { message = "Enter a date and valid times." });
        var diaries = await AttendeeDiaries(dto.MinisterIds).ToListAsync();
        var clashes = new List<object>();
        foreach (var diary in diaries)
        {
            var meetings = await Clashes(diary.Id, dto).Select(m => new
            {
                meetingId = m.Id, m.Title, m.StartTime, m.EndTime
            }).ToListAsync();
            if (meetings.Count > 0) clashes.Add(new { diary.MinisterId, meetings });
        }
        return Ok(new { clashes });
    }

    [Authorize(Roles = "PM")]
    [HttpPost("schedule")]
    [HttpPost("/api/cabinet-meetings")]
    public async Task<IActionResult> Schedule(ScheduleCabinetMeetingDto dto)
    {
        if (dto.Date == default || string.IsNullOrWhiteSpace(dto.Title) ||
            string.IsNullOrWhiteSpace(dto.Venue) || !ValidTimes(dto.StartTime, dto.EndTime))
            return BadRequest(new { message = "Enter a title, date, venue and valid times." });
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var diaries = await AttendeeDiaries(dto.MinisterIds).ToListAsync();
        if (diaries.Count == 0 || (dto.MinisterIds.Count > 0 && diaries.Count != dto.MinisterIds.Distinct().Count()))
            return BadRequest(new { message = "Each selected minister needs an active diary." });

        var diaryIds = diaries.Select(d => d.Id).ToList();
        if (await Db.CabinetMeetingAttendees.AnyAsync(a => diaryIds.Contains(a.DiaryId) &&
            a.CabinetMeeting!.Status == "Active" && a.CabinetMeeting.Date == dto.Date.Date &&
            string.Compare(a.CabinetMeeting.StartTime, dto.EndTime) < 0 &&
            string.Compare(a.CabinetMeeting.EndTime, dto.StartTime) > 0))
            return Conflict(new { message = "A selected minister already has a Cabinet meeting at that time." });

        var cabinet = new CabinetMeeting
        {
            Title = dto.Title.Trim(), Date = dto.Date.Date, StartTime = dto.StartTime, EndTime = dto.EndTime,
            Venue = dto.Venue.Trim(), Agenda = dto.Agenda, CreatedByUserId = UserId
        };
        Db.CabinetMeetings.Add(cabinet);
        foreach (var diary in diaries)
            cabinet.Attendees.Add(new CabinetMeetingAttendee { MinisterId = diary.MinisterId, DiaryId = diary.Id });
        await Db.SaveChangesAsync();
        foreach (var diary in diaries)
        {
            foreach (var meeting in await Clashes(diary.Id, dto).ToListAsync())
            {
                meeting.StatusBeforeCabinet = meeting.Status;
                meeting.OverriddenByCabinetId = cabinet.Id;
                meeting.Status = "Overridden";
            }
            Notify(diary.MinisterId, "Cabinet meeting request", cabinet.Title, "Cabinet", cabinet.Id);
            if (diary.PaId is int pa) Notify(pa, "Cabinet meeting scheduled", cabinet.Title, "Cabinet", cabinet.Id);
        }
        Audit("Cabinet meeting scheduled", "Cabinet", cabinet.Title, cabinet.Id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { cabinetMeetingId = cabinet.Id });
    }

    [Authorize(Roles = "Minister")]
    [HttpGet("active-request")]
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetRequest(int? id)
    {
        var attendee = await Db.CabinetMeetingAttendees.Include(a => a.CabinetMeeting).Where(a =>
                a.MinisterId == UserId && (id.HasValue ? a.CabinetMeetingId == id : a.CabinetMeeting!.Status == "Active"))
            .OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync();
        if (attendee == null)
        {
            if (id.HasValue) return NotFound();
            return Ok(new { hasActiveRequest = false });
        }
        var cabinet = attendee.CabinetMeeting!;
        var overridden = await Db.Meetings.Where(m => m.DiaryId == attendee.DiaryId &&
                m.OverriddenByCabinetId == cabinet.Id)
            .Select(m => new { m.Id, m.Title, m.Date, m.StartTime, m.EndTime, m.Venue }).ToListAsync();
        return Ok(new { hasActiveRequest = true, cabinetMeetingId = cabinet.Id, cabinet.Title, cabinet.Date,
            cabinet.StartTime, cabinet.EndTime, cabinet.Venue, cabinet.Agenda, attendee.Status,
            attendee.RejectReason, overriddenMeetings = overridden });
    }

    [Authorize(Roles = "Minister")]
    [HttpPost("acknowledge")]
    public Task<IActionResult> LegacyReply(AcknowledgeCabinetDto dto) =>
        Reply(dto.CabinetMeetingId, dto.Action, dto.Reason);

    public record RejectInput(string Reason);

    [Authorize(Roles = "Minister")]
    [HttpPut("{id:int}/acknowledge")]
    public Task<IActionResult> Acknowledge(int id) => Reply(id, "Acknowledge", null);

    [Authorize(Roles = "Minister")]
    [HttpPut("{id:int}/reject")]
    public Task<IActionResult> Reject(int id, RejectInput input) => Reply(id, "Reject", input.Reason);

    private async Task<IActionResult> Reply(int id, string action, string? reason)
    {
        if (action is not ("Acknowledge" or "Reject") || (action == "Reject" && string.IsNullOrWhiteSpace(reason)))
            return BadRequest(new { message = "A rejection needs a reason." });
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var attendee = await Db.CabinetMeetingAttendees.Include(a => a.CabinetMeeting).SingleOrDefaultAsync(a =>
            a.MinisterId == UserId && a.CabinetMeetingId == id && a.CabinetMeeting!.Status == "Active");
        if (attendee == null) return NotFound();
        if (attendee.Status != "Pending") return Conflict(new { message = "A reply was already recorded." });
        attendee.Status = action == "Reject" ? "Rejected" : "Acknowledged";
        attendee.RejectReason = action == "Reject" ? reason!.Trim() : null;
        attendee.RespondedAt = DateTime.UtcNow;
        if (action == "Reject") await Restore(id, attendee.DiaryId);
        Notify(attendee.CabinetMeeting!.CreatedByUserId, "Cabinet reply", attendee.Status, "Cabinet", id);
        Audit("Cabinet reply", "Cabinet", attendee.Status, id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { attendee.Status });
    }

    private async Task Restore(int cabinetId, int? diaryId = null)
    {
        var meetings = await Db.Meetings.Where(m => m.OverriddenByCabinetId == cabinetId &&
            (!diaryId.HasValue || m.DiaryId == diaryId)).ToListAsync();
        foreach (var meeting in meetings)
        {
            if (meeting.Status == "Overridden") meeting.Status = meeting.StatusBeforeCabinet ?? "Scheduled";
            meeting.StatusBeforeCabinet = null;
            meeting.OverriddenByCabinetId = null;
        }
    }

    [Authorize(Roles = "PM")]
    [HttpPost("cancel/{id:int}")]
    public async Task<IActionResult> Cancel(int id)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var cabinet = await Db.CabinetMeetings.Include(c => c.Attendees).SingleOrDefaultAsync(c => c.Id == id);
        if (cabinet == null) return NotFound();
        if (cabinet.Status == "Cancelled") return Ok(new { cabinet.Status });
        cabinet.Status = "Cancelled";
        await Restore(id);
        foreach (var attendee in cabinet.Attendees)
            Notify(attendee.MinisterId, "Cabinet meeting cancelled", cabinet.Title, "Cabinet", id);
        Audit("Cabinet meeting cancelled", "Cabinet", cabinet.Title, id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { cabinet.Status });
    }
}
