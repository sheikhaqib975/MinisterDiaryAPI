using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Route("api/minister-scheduling-requests")]
public class MinisterSchedulingController(AppDbContext db) : DiaryApiController(db)
{
    public record RequestInput(string MeetingWith, string? NoteForPa);

    [Authorize(Roles = "Minister")]
    [HttpPost]
    public async Task<IActionResult> Submit(RequestInput input)
    {
        var meetingWith = input.MeetingWith.Trim();
        var note = input.NoteForPa?.Trim() ?? "";
        if (meetingWith.Length is < 1 or > 200 || note.Length > 2000)
            return BadRequest(new { message = "Enter a name up to 200 characters and a note up to 2000 characters." });

        await using var transaction = await Db.Database.BeginTransactionAsync();
        var diary = await ActiveDiary();
        if (diary?.PaId is not int paId ||
            !await Db.Users.AnyAsync(u => u.Id == paId && u.Role == "PA" && u.IsActive))
            return Conflict(new { message = "Your active diary needs an assigned PA." });

        var request = new MinisterSchedulingRequest
        {
            DiaryId = diary.Id, MinisterId = UserId, AssignedPaId = paId,
            MeetingWith = meetingWith, NoteForPa = note
        };
        Db.MinisterSchedulingRequests.Add(request);
        await Db.SaveChangesAsync();
        Notify(paId, "Minister asks you to arrange a meeting", meetingWith, "MinisterSchedulingRequest", request.Id);
        await Db.SaveChangesAsync();
        await transaction.CommitAsync();
        return StatusCode(201, new { requestId = request.Id, request.Status });
    }

    [Authorize(Roles = "PA")]
    [HttpGet]
    public async Task<IActionResult> GetRequests([FromQuery] string? status = "Pending")
    {
        var query = Db.MinisterSchedulingRequests.Where(r =>
            r.AssignedPaId == UserId && MyDiaries().Any(d => d.Id == r.DiaryId && d.Status == "Active"));
        if (!string.IsNullOrEmpty(status) && status != "All")
            query = query.Where(r => r.Status == status);

        return Ok(await (from request in query
                         join minister in Db.Users on request.MinisterId equals minister.Id
                         orderby request.CreatedAt descending
                         select new
                         {
                             request.Id, request.DiaryId, request.MinisterId, minister = minister.FullName,
                             request.MeetingWith, request.NoteForPa, request.Status, request.CreatedAt,
                             request.ScheduledMeetingId, request.MeetingRequestId, request.CompletedAt
                         }).ToListAsync());
    }
}
