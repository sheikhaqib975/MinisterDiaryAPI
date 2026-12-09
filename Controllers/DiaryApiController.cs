using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

public abstract class DiaryApiController(AppDbContext db) : ControllerBase
{
    protected AppDbContext Db { get; } = db;
    protected int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    protected IQueryable<Diary> MyDiaries()
    {
        if (User.IsInRole("Minister")) return Db.Diaries.Where(d => d.MinisterId == UserId);
        if (User.IsInRole("PA")) return Db.Diaries.Where(d => d.PaId == UserId);
        return Db.Diaries.Where(d => d.StaffMembers.Any(s => s.UserId == UserId));
    }

    protected Task<Diary?> ActiveDiary() =>
        MyDiaries().SingleOrDefaultAsync(d => d.Status == "Active");

    protected IQueryable<Meeting> MyMeetings() =>
        Db.Meetings.Where(m => MyDiaries().Any(d => d.Id == m.DiaryId));

    protected void Notify(int userId, string title, string message, string category, int? relatedId = null)
    {
        Db.Notifications.Add(new Notification
        {
            UserId = userId, Title = title, Message = message, Category = category, RelatedId = relatedId
        });
    }

    protected void Audit(string action, string category, string description, string? record = null,
        string? oldValue = null, string? newValue = null, User? subject = null)
    {
        Db.AuditLogs.Add(new AuditLog
        {
            Action = action, Category = category, Description = description,
            ByUserId = UserId, ByName = User.Identity?.Name ?? "", AffectedRecord = record,
            SubjectName = subject?.FullName ?? User.Identity?.Name ?? "",
            SubjectRole = subject?.Role ?? User.FindFirstValue(ClaimTypes.Role) ?? "",
            OldValue = oldValue, NewValue = newValue,
            Device = Request.Headers.UserAgent.ToString(), IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString()
        });
    }

    protected static bool ValidTimes(string start, string end) =>
        TryTime(start, out var startTime) && TryTime(end, out var endTime) && startTime < endTime;

    protected static bool TryTime(string value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);

    protected static int Duration(string start, string end) =>
        (int)(TimeOnly.ParseExact(end, "HH:mm") - TimeOnly.ParseExact(start, "HH:mm")).TotalMinutes;

    protected async Task<bool> HasClash(int diaryId, DateTime date, string start, string end, int? exceptId = null)
    {
        if (await Db.Meetings.AnyAsync(m => m.DiaryId == diaryId && m.Date == date.Date &&
            m.Id != exceptId && m.Status != "Cancelled" &&
            string.Compare(m.StartTime, end) < 0 && string.Compare(m.EndTime, start) > 0))
        {
            return true;
        }

        return await Db.CabinetMeetingAttendees.AnyAsync(a => a.DiaryId == diaryId && a.Status != "Rejected" &&
            a.CabinetMeeting!.Status == "Active" && a.CabinetMeeting.Date == date.Date &&
            string.Compare(a.CabinetMeeting.StartTime, end) < 0 && string.Compare(a.CabinetMeeting.EndTime, start) > 0);
    }
}
