using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/notifications")]
public class NotificationsController(AppDbContext db) : DiaryApiController(db)
{
    [HttpGet]
    public async Task<IActionResult> List(string filter = "All")
    {
        var query = Db.Notifications.Where(n => n.UserId == UserId);
        if (filter == "Unread") query = query.Where(n => !n.IsRead);
        if (filter == "Requests") query = query.Where(n => n.Category == "Request" || n.Category == "MinisterSchedulingRequest");
        return Ok(await query.OrderByDescending(n => n.CreatedAt).Take(100).Select(n => new
        {
            n.Id, n.Title, n.Message, n.Category, n.RelatedId, n.IsRead, n.CreatedAt
        }).ToListAsync());
    }

    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount() =>
        Ok(new { unreadCount = await Db.Notifications.CountAsync(n => n.UserId == UserId && !n.IsRead) });

    [HttpPut("{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id)
    {
        var record = await Db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == UserId);
        if (record == null) return NotFound();
        record.IsRead = true;
        await Db.SaveChangesAsync();
        return Ok(new { message = "Notification marked as read." });
    }

    [HttpPut("read-all")]
    public async Task<IActionResult> MarkAllRead()
    {
        var updated = await Db.Notifications.Where(n => n.UserId == UserId && !n.IsRead)
            .ExecuteUpdateAsync(update => update.SetProperty(n => n.IsRead, true));
        return Ok(new { updated });
    }
}
