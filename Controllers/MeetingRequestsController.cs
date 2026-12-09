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
[Route("api/meeting-requests")]
[Route("api/MeetingRequests")]
public class MeetingRequestsController(AppDbContext db) : DiaryApiController(db)
{
    [Authorize(Roles = "Admin,PA,PM")]
    [HttpGet("ministers")]
    [HttpGet("/api/ministers")]
    public async Task<IActionResult> GetMinisters(string? search)
    {
        var query = Db.Diaries.Where(d => d.Status == "Active" && d.Minister!.Role == "Minister" && d.Minister.IsActive);
        if (User.IsInRole("PA")) query = query.Where(d => d.PaId != UserId);
        foreach (var word in (search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            query = query.Where(d => d.Minister!.Portfolio != null && d.Minister.Portfolio.Contains(word));
        return Ok(await query.OrderBy(d => d.Minister!.Portfolio).Select(d => new
        {
            id = d.MinisterId, d.MinisterId, diaryId = d.Id, fullName = d.Minister!.FullName,
            ministerName = d.Minister.FullName, d.Minister.Portfolio, d.Minister.Designation,
            paName = d.Pa == null ? null : d.Pa.FullName
        }).ToListAsync());
    }

    [Authorize(Roles = "PA")]
    [HttpGet("ministers/{id:int}/free-slots")]
    public async Task<IActionResult> GetMinisterSlots(int id, DateTime? from, DateTime? to)
    {
        var diary = await Db.Diaries.SingleOrDefaultAsync(d => d.MinisterId == id && d.Status == "Active");
        return diary == null ? NotFound() : await GetDiarySlots(diary.Id, from, to);
    }

    [Authorize(Roles = "PA")]
    [HttpGet("/api/ministers/{diaryId:int}/freeslots")]
    public async Task<IActionResult> GetDiarySlots(int diaryId, DateTime? from, DateTime? to)
    {
        if (!await Db.Diaries.AnyAsync(d => d.Id == diaryId && d.Status == "Active")) return NotFound();
        var query = Db.FreeSlots.Where(s => s.DiaryId == diaryId && !s.IsBooked);
        if (from.HasValue) query = query.Where(s => s.Date >= from.Value.Date);
        if (to.HasValue) query = query.Where(s => s.Date <= to.Value.Date);
        return Ok(await query.OrderBy(s => s.Date).ThenBy(s => s.StartTime)
            .Select(s => new { s.Id, s.Date, s.StartTime, s.EndTime }).ToListAsync());
    }

    [Authorize(Roles = "PA")]
    [HttpPost]
    [HttpPost("/api/requests")]
    public async Task<IActionResult> Create(CreateMeetingRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Purpose)) return BadRequest(new { message = "Enter a purpose." });
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var mine = await ActiveDiary();
        if (mine == null) return NotFound();
        var target = await Db.Diaries.SingleOrDefaultAsync(d => d.Status == "Active" &&
            (dto.ToDiaryId > 0 ? d.Id == dto.ToDiaryId : d.MinisterId == dto.TargetMinisterId));
        if (target == null || target.Id == mine.Id || target.PaId is not int targetPa ||
            !await Db.Users.AnyAsync(u => u.Id == targetPa && u.Role == "PA" && u.IsActive))
            return BadRequest(new { message = "Choose another active diary with an assigned PA." });

        var slot = await Db.FreeSlots.SingleOrDefaultAsync(s => s.Id == dto.FreeSlotId && s.DiaryId == target.Id);
        if (slot == null || slot.IsBooked) return Conflict(new { message = "That slot is unavailable." });
        if (await Db.MeetingRequests.AnyAsync(r => r.FromDiaryId == mine.Id && r.FreeSlotId == slot.Id && r.Status == "Pending"))
            return Conflict(new { message = "A request for this slot is already pending." });
        var ministerRequest = dto.MinisterSchedulingRequestId.HasValue
            ? await Db.MinisterSchedulingRequests.SingleOrDefaultAsync(r => r.Id == dto.MinisterSchedulingRequestId &&
                r.DiaryId == mine.Id && r.AssignedPaId == UserId && r.Status == "Pending") : null;
        if (dto.MinisterSchedulingRequestId.HasValue && ministerRequest == null)
            return Conflict(new { message = "This minister request is no longer pending." });

        var request = new MeetingRequest
        {
            FromDiaryId = mine.Id, ToDiaryId = target.Id, FromPaId = UserId, ToPaId = targetPa,
            FreeSlotId = slot.Id, Purpose = dto.Purpose.Trim()
        };
        Db.MeetingRequests.Add(request);
        await Db.SaveChangesAsync();
        if (ministerRequest != null)
        {
            ministerRequest.Status = "Sent";
            ministerRequest.MeetingRequestId = request.Id;
        }
        Notify(targetPa, "Meeting request received", request.Purpose, "Request", request.Id);
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { message = "Meeting request sent to PA.", requestId = request.Id });
    }

    [Authorize(Roles = "PA")]
    [HttpGet]
    public async Task<IActionResult> GetRequests(string type = "incoming")
    {
        if (type is not ("incoming" or "sent")) return BadRequest();
        var incoming = type == "incoming";
        var list = await Db.MeetingRequests.Where(r => incoming ? r.ToPaId == UserId : r.FromPaId == UserId)
            .OrderByDescending(r => r.CreatedAt).Select(r => new
            {
                r.Id, r.Status, r.Purpose, r.RejectReason, r.CreatedAt, r.RespondedAt,
                fromMinisterName = r.FromDiary!.Minister!.FullName, toMinisterName = r.ToDiary!.Minister!.FullName,
                r.FreeSlot!.Date, r.FreeSlot.StartTime, r.FreeSlot.EndTime
            }).ToListAsync();
        return Ok(list);
    }

    [Authorize(Roles = "PA")]
    [HttpGet("/api/requests/incoming")]
    public Task<IActionResult> Incoming() => GetRequests("incoming");

    [Authorize(Roles = "PA")]
    [HttpGet("/api/requests/sent")]
    public Task<IActionResult> Sent() => GetRequests("sent");

    [Authorize(Roles = "PA")]
    [HttpPut("{id:int}/action")]
    public Task<IActionResult> Handle(int id, MeetingRequestActionDto input) => Decide(id, input.Action, input.RejectReason);

    [Authorize(Roles = "PA")]
    [HttpPut("/api/requests/{id:int}/confirm")]
    public Task<IActionResult> Confirm(int id) => Decide(id, "Confirm", null);

    public record MeetingRequestRejectInput(string? Reason);

    [Authorize(Roles = "PA")]
    [HttpPut("/api/requests/{id:int}/reject")]
    public Task<IActionResult> Reject(int id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] MeetingRequestRejectInput? input) =>
        Decide(id, "Reject", input?.Reason);

    private async Task<IActionResult> Decide(int id, string action, string? reason)
    {
        if (action is not ("Confirm" or "Reject")) return BadRequest();
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var request = await Db.MeetingRequests.Include(r => r.FreeSlot).Include(r => r.ToDiary).ThenInclude(d => d!.Minister)
            .Include(r => r.FromDiary).ThenInclude(d => d!.Minister)
            .SingleOrDefaultAsync(r => r.Id == id && r.ToPaId == UserId);
        if (request == null) return NotFound();
        if (request.Status != "Pending" || request.ToDiary?.PaId != UserId ||
            request.FromDiary?.PaId != request.FromPaId || request.ToDiary.Status != "Active" ||
            request.FromDiary.Status != "Active")
            return Conflict(new { message = "This request or its diary assignment changed." });
        var sourceRequest = await Db.MinisterSchedulingRequests.SingleOrDefaultAsync(r => r.MeetingRequestId == id);
        Meeting? senderMeeting = null;
        Meeting? receivingMeeting = null;
        if (action == "Confirm")
        {
            var slot = request.FreeSlot!;
            if (slot.IsBooked || await HasClash(request.FromDiaryId, slot.Date, slot.StartTime, slot.EndTime) ||
                await HasClash(request.ToDiaryId, slot.Date, slot.StartTime, slot.EndTime))
                return Conflict(new { message = "The slot or one of the diaries is no longer available." });
            slot.IsBooked = true;
            var scheduled = FindDetails(request, request.FromDiaryId, request.ToDiary.Minister!.FullName);
            senderMeeting = scheduled;
            receivingMeeting = FindDetails(request, request.ToDiaryId, request.FromDiary.Minister!.FullName);
            receivingMeeting.FreeSlotId = slot.Id;
            Db.Meetings.AddRange(senderMeeting, receivingMeeting);
        }
        request.Status = action == "Confirm" ? "Confirmed" : "Rejected";
        request.RejectReason = action == "Reject" ? reason?.Trim() : null;
        request.RespondedAt = DateTime.UtcNow;
        await Db.SaveChangesAsync();

        if (sourceRequest != null)
        {
            sourceRequest.Status = senderMeeting == null ? "Pending" : "Scheduled";
            sourceRequest.ScheduledMeetingId = senderMeeting?.Id;
            sourceRequest.CompletedAt = senderMeeting == null ? null : request.RespondedAt;
            if (senderMeeting == null) sourceRequest.MeetingRequestId = null;
        }
        Notify(request.FromPaId, $"Meeting request {request.Status.ToLowerInvariant()}", request.Purpose, "Request", id);
        if (senderMeeting != null && receivingMeeting != null)
        {
            Notify(request.FromDiary.MinisterId, "Meeting request confirmed", request.Purpose, "Meeting", senderMeeting.Id);
            Notify(request.ToDiary.MinisterId, "Meeting request confirmed", request.Purpose, "Meeting", receivingMeeting.Id);
        }
        Audit($"Request {request.Status.ToLowerInvariant()}", "Meetings", request.Purpose, id.ToString());
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { requestId = id, request.Status, meetingId = receivingMeeting?.Id });
    }

    private Meeting FindDetails(MeetingRequest request, int diaryId, string attendee)
    {
        var slot = request.FreeSlot!;
        return new Meeting
        {
            DiaryId = diaryId, Title = request.Purpose, Date = slot.Date, StartTime = slot.StartTime,
            EndTime = slot.EndTime, DurationMinutes = Duration(slot.StartTime, slot.EndTime),
            Venue = "Minister's Office", AttendeeName = attendee, Source = "PARequest",
            ScheduledByUserId = UserId, ScheduledByName = User.Identity?.Name, ScheduledByRole = "PA"
        };
    }
}
