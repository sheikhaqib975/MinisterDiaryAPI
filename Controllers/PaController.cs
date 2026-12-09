using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.DTOs;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/pa")]
public class PaController(AppDbContext db) : DiaryApiController(db)
{
    [Authorize(Roles = "PA")]
    [HttpGet("dashboard-stats")]
    [HttpGet("/api/dashboard/pa")]
    public async Task<IActionResult> GetDashboard()
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var today = DateTime.Today;
        var start = today.AddDays(-((int)today.DayOfWeek + 6) % 7);
        var end = start.AddDays(7);
        var week = Db.Meetings.Where(m => m.DiaryId == diary.Id && m.Date >= start && m.Date < end);
        var freeSlots = await Db.FreeSlots.Where(s => s.DiaryId == diary.Id && s.Date >= start &&
            s.Date < end && !s.IsBooked).Select(s => new { s.Id, s.Date, s.StartTime, s.EndTime }).ToListAsync();
        var newSlots = freeSlots.Count;
        var reschedule = await week.CountAsync(m => m.Status == "RescheduleRequested" || m.Status == "Rescheduled");
        var cancel = await week.CountAsync(m => m.Status == "Cancelled");
        var schedule = await week.CountAsync(m => m.Status == "Scheduled");
        var firstPendingRequest = await Db.MeetingRequests.Where(r => r.ToPaId == UserId && r.Status == "Pending")
            .OrderBy(r => r.CreatedAt).Select(r => new { r.Id, r.Purpose, r.FreeSlotId }).FirstOrDefaultAsync();
        var firstChangedByMinister = await week.Where(m => m.Status == "RescheduleRequested" && !m.AttendeeInformed)
            .Select(m => new { m.Id, m.Title, m.Date, m.StartTime, m.EndTime }).FirstOrDefaultAsync();
        return Ok(new { newSlots, reschedule, cancel, schedule, diaryId = diary.Id,
            counts = new { newSlots, reschedule, cancel, schedule }, freeSlotsThisWeek = freeSlots,
            firstPendingRequest, firstChangedByMinister });
    }

    [HttpGet("free-slots")]
    [HttpGet("/api/freeslots")]
    [Authorize(Roles = "Minister,PA")]
    public async Task<IActionResult> GetFreeSlots(DateTime? date, DateTime? from, DateTime? to)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var slots = Db.FreeSlots.Where(s => s.DiaryId == diary.Id && !s.IsBooked);
        if (date.HasValue) slots = slots.Where(s => s.Date == date.Value.Date);
        if (from.HasValue) slots = slots.Where(s => s.Date >= from.Value.Date);
        if (to.HasValue) slots = slots.Where(s => s.Date <= to.Value.Date);
        return Ok(await slots.OrderBy(s => s.Date).ThenBy(s => s.StartTime)
            .Select(s => new { s.Id, s.Date, s.StartTime, s.EndTime, s.IsBooked }).ToListAsync());
    }

    public record PublishSlotsInput(List<AddFreeSlotDto> Slots);

    [Authorize(Roles = "PA")]
    [HttpPost("/api/freeslots")]
    public Task<IActionResult> PublishSlots(PublishSlotsInput input) => SaveSlots(input.Slots);

    [Authorize(Roles = "PA")]
    [HttpPost("free-slots")]
    public Task<IActionResult> AddFreeSlot(AddFreeSlotDto input)
    {
        if (input.Date == default || input.Repeat is not ("Once" or "Daily" or "Weekdays"))
            return Task.FromResult<IActionResult>(BadRequest(new { message = "Choose a date and valid repeat option." }));
        var count = input.Repeat == "Once" ? 1 : 5;
        var slots = Enumerable.Range(0, count).Select(day => new AddFreeSlotDto
        {
            DiaryId = input.DiaryId, Date = input.Date.Date.AddDays(day), StartTime = input.StartTime, EndTime = input.EndTime
        }).Where(s => input.Repeat != "Weekdays" || s.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        return SaveSlots(slots.ToList());
    }

    private async Task<IActionResult> SaveSlots(List<AddFreeSlotDto> slots)
    {
        if (slots.Count is < 1 or > 100 || slots.Any(s => s.Date == default || !ValidTimes(s.StartTime, s.EndTime)))
            return BadRequest(new { message = "Enter dates and valid times for 1 to 100 slots." });
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        if (slots.Any(s => s.DiaryId > 0 && s.DiaryId != diary.Id)) return Forbid();
        var created = 0;
        foreach (var slot in slots)
        {
            var date = slot.Date.Date;
            if (await Db.FreeSlots.AnyAsync(s => s.DiaryId == diary.Id && s.Date == date &&
                string.Compare(s.StartTime, slot.EndTime) < 0 && string.Compare(s.EndTime, slot.StartTime) > 0))
                continue;
            Db.FreeSlots.Add(new FreeSlot { DiaryId = diary.Id, Date = date, StartTime = slot.StartTime, EndTime = slot.EndTime });
            await Db.SaveChangesAsync();
            created++;
        }
        Audit("Free slots published", "Meetings", $"{created} free slots published", diary.Id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { created, skipped = slots.Count - created, message = $"{created} slot(s) published successfully." });
    }

    [Authorize(Roles = "PA")]
    [HttpDelete("free-slots/{id:int}")]
    public async Task<IActionResult> DeleteFreeSlot(int id)
    {
        var diary = await ActiveDiary();
        var slot = await Db.FreeSlots.FindAsync(id);
        if (slot == null || diary == null || slot.DiaryId != diary.Id) return NotFound();
        if (slot.IsBooked || await Db.MeetingRequests.AnyAsync(r => r.FreeSlotId == id) ||
            await Db.Meetings.AnyAsync(m => m.FreeSlotId == id)) return Conflict();
        Db.FreeSlots.Remove(slot);
        await Db.SaveChangesAsync();
        return Ok(new { message = "Free slot removed." });
    }

    [Authorize(Roles = "PA")]
    [HttpPost("schedule-meeting")]
    [HttpPost("/api/meetings")]
    public async Task<IActionResult> ScheduleMeeting(ScheduleMeetingDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.Venue) ||
            !ValidTimes(input.StartTime, input.EndTime))
            return BadRequest(new { message = "Enter a meeting title, venue and valid times." });
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        if (input.DiaryId > 0 && input.DiaryId != diary.Id) return Forbid();

        var slot = input.FreeSlotId.HasValue
            ? await Db.FreeSlots.SingleOrDefaultAsync(s => s.Id == input.FreeSlotId && s.DiaryId == diary.Id)
            : await Db.FreeSlots.OrderBy(s => s.StartTime).FirstOrDefaultAsync(s => s.DiaryId == diary.Id &&
                s.Date == input.Date.Date && !s.IsBooked &&
                string.Compare(s.StartTime, input.StartTime) <= 0 && string.Compare(s.EndTime, input.EndTime) >= 0);
        if (slot == null || slot.IsBooked ||
            string.CompareOrdinal(slot.StartTime, input.StartTime) > 0 ||
            string.CompareOrdinal(slot.EndTime, input.EndTime) < 0 ||
            await HasClash(diary.Id, slot.Date, input.StartTime, input.EndTime))
            return Conflict(new { message = "Select a free slot that contains the requested time." });

        var request = input.MinisterSchedulingRequestId.HasValue
            ? await Db.MinisterSchedulingRequests.SingleOrDefaultAsync(r => r.Id == input.MinisterSchedulingRequestId &&
                r.DiaryId == diary.Id && r.AssignedPaId == UserId && r.Status == "Pending") : null;
        if (input.MinisterSchedulingRequestId.HasValue && request == null)
            return Conflict(new { message = "This request is no longer pending for your diary." });

        var meeting = new Meeting
        {
            DiaryId = diary.Id, FreeSlotId = slot.Id, Title = input.Title.Trim(), Date = slot.Date,
            StartTime = input.StartTime, EndTime = input.EndTime, DurationMinutes = Duration(input.StartTime, input.EndTime),
            Venue = input.Venue.Trim(), AttendeeName = input.AttendeeName, AttendeeOrganisation = input.AttendeeOrganisation,
            AttendeeEmail = input.AttendeeEmail, Notes = input.Notes, ScheduledByUserId = UserId,
            ScheduledByName = User.Identity?.Name, ScheduledByRole = "PA"
        };
        Db.Meetings.Add(meeting);
        slot.IsBooked = true;
        await Db.SaveChangesAsync();
        if (request != null)
        {
            request.Status = "Scheduled";
            request.ScheduledMeetingId = meeting.Id;
            request.CompletedAt = DateTime.UtcNow;
        }
        await NotifyDiary(diary.Id, "Meeting added by PA", meeting);
        Audit("Meeting scheduled", "Meetings", meeting.Title, meeting.Id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { message = "Meeting scheduled successfully.", meetingId = meeting.Id });
    }

    [Authorize(Roles = "PA")]
    [HttpPut("reschedule-meeting/{id:int}")]
    [HttpPut("/api/meetings/{id:int}/reschedule")]
    public async Task<IActionResult> RescheduleMeeting(int id, RescheduleMeetingDto input)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var meeting = await Db.Meetings.Include(m => m.FreeSlot)
            .SingleOrDefaultAsync(m => m.Id == id && m.DiaryId == diary.Id);
        if (meeting == null) return NotFound();
        if (meeting.Status is "Cancelled" or "Completed" or "Overridden") return Conflict();
        var slot = await Db.FreeSlots.SingleOrDefaultAsync(s => s.Id == input.NewFreeSlotId && s.DiaryId == diary.Id);
        if (slot == null || slot.IsBooked) return Conflict(new { message = "The new slot is unavailable." });
        var start = string.IsNullOrWhiteSpace(input.NewStartTime) ? slot.StartTime : input.NewStartTime;
        var end = string.IsNullOrWhiteSpace(input.NewEndTime) ? slot.EndTime : input.NewEndTime;
        if (!ValidTimes(start, end) || string.CompareOrdinal(start, slot.StartTime) < 0 ||
            string.CompareOrdinal(end, slot.EndTime) > 0 || await HasClash(diary.Id, slot.Date, start, end, id))
            return Conflict(new { message = "The requested time does not fit the slot." });
        if (meeting.FreeSlot != null) meeting.FreeSlot.IsBooked = false;
        meeting.FreeSlotId = slot.Id;
        meeting.PreviousDate = meeting.Date;
        meeting.PreviousStartTime = meeting.StartTime;
        meeting.PreviousEndTime = meeting.EndTime;
        meeting.Date = slot.Date;
        meeting.StartTime = start;
        meeting.EndTime = end;
        meeting.DurationMinutes = Duration(start, end);
        meeting.Status = "Rescheduled";
        meeting.AttendeeInformed = false;
        slot.IsBooked = true;
        await NotifyDiary(diary.Id, "Meeting rescheduled", meeting);
        Audit("Meeting rescheduled", "Meetings", meeting.Title, meeting.Id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { meetingId = meeting.Id, meeting.Date, meeting.StartTime, meeting.EndTime, meeting.Status });
    }

    [Authorize(Roles = "PA")]
    [HttpPost("inform-attendee")]
    public Task<IActionResult> InformAttendee(InformAttendeeDto input) => MarkInformed(input.MeetingId);

    [Authorize(Roles = "PA")]
    [HttpPut("/api/meetings/{id:int}/inform-attendee")]
    public async Task<IActionResult> MarkInformed(int id)
    {
        var diary = await ActiveDiary();
        if (diary == null) return NotFound();
        var meeting = await Db.Meetings.SingleOrDefaultAsync(m => m.Id == id && m.DiaryId == diary.Id);
        if (meeting == null) return NotFound();
        meeting.AttendeeInformed = true;
        Audit("Attendee informed", "Meetings", meeting.Title, id.ToString());
        await Db.SaveChangesAsync();
        return Ok(new { message = "Attendee marked as informed." });
    }

    private async Task NotifyDiary(int diaryId, string title, Meeting meeting)
    {
        var diary = await Db.Diaries.Include(d => d.StaffMembers).SingleAsync(d => d.Id == diaryId);
        foreach (var recipient in diary.StaffMembers.Select(s => s.UserId).Append(diary.MinisterId).Distinct())
            Notify(recipient, title, meeting.Title, "Meeting", meeting.Id);
    }
}
