using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

public partial class AdminController
{
    private static string TemporaryPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(9)) + "!a1";
    private static string Initials(string name) =>
        string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(part => part[0])).ToUpperInvariant();

    [HttpGet("users/{id:int}")]
    public async Task<IActionResult> GetUser(int id)
    {
        var user = await Db.Users.FindAsync(id);
        if (user == null) return NotFound();
        var assignedMinisterId = await Db.Diaries.Where(d => d.Status == "Active" &&
            (d.PaId == id || d.StaffMembers.Any(s => s.UserId == id)))
            .Select(d => (int?)d.MinisterId).FirstOrDefaultAsync();
        return Ok(new { user.Id, user.FullName, user.Email, user.Role, user.Initials,
            user.Designation, user.Portfolio, user.IsActive, assignedMinisterId });
    }

    [HttpPut("users/{id:int}/reset-password")]
    public async Task<IActionResult> ResetPassword(int id)
    {
        var user = await Db.Users.FindAsync(id);
        if (user == null) return NotFound();

        var password = TemporaryPassword();
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(password);
        user.MustChangePassword = true;
        Audit("Password reset", "User", "Temporary password issued", user.Email, subject: user);
        await Db.SaveChangesAsync();
        return Ok(new { temporaryPassword = password });
    }

    [HttpGet("ministers/{id:int}")]
    public async Task<IActionResult> GetOutgoingMinister(int id)
    {
        var diary = await Db.Diaries.Include(d => d.Minister)
            .SingleOrDefaultAsync(d => d.MinisterId == id && d.Status == "Active");
        if (diary == null) return NotFound();
        var count = await Db.Meetings.CountAsync(m => m.DiaryId == diary.Id &&
            m.Date >= DateTime.Today && m.Status != "Cancelled");
        return Ok(new { ministerId = id, diary.Minister!.FullName, diary.Minister.Initials,
            diary.Minister.Portfolio, diary.Status, futureAppointments = count });
    }

    public record OutgoingInput(int OutgoingMinisterId, DateTime EndDate, string Reason);
    public record IncomingInput(string Name, string Email, string Portfolio, DateTime StartDate);
    public record StaffInput(int UserId, string AccessLevel);
    public record DiaryInput(int MinisterId, int PaId, DateTime StartDate, int? ChangeoverId,
        List<int>? StaffIds, List<StaffInput>? Staff);
    public record DecisionInput(string Action, List<int> MeetingIds, DateTime? Date,
        string? StartTime, string? EndTime);

    [HttpPost("changeovers")]
    public async Task<IActionResult> StartChangeover(OutgoingInput input)
    {
        if (input.EndDate == default || string.IsNullOrWhiteSpace(input.Reason))
            return BadRequest(new { message = "End date and reason are required." });

        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var diary = await Db.Diaries.Include(d => d.Minister).SingleOrDefaultAsync(d =>
            d.MinisterId == input.OutgoingMinisterId && d.Status == "Active");
        if (diary == null) return NotFound();
        if (input.EndDate.Date < diary.StartDate.Date)
            return BadRequest(new { message = "End date must follow the diary start date." });

        var changeover = new MinisterChangeover
        {
            OutgoingMinisterId = diary.MinisterId, EndDate = input.EndDate.Date, Reason = input.Reason.Trim()
        };
        Db.MinisterChangeovers.Add(changeover);
        diary.Status = "ReadOnly";
        diary.EndDate = input.EndDate.Date;
        diary.Minister!.IsActive = false;
        await Db.SaveChangesAsync();

        var meetings = await Db.Meetings.Where(m => m.DiaryId == diary.Id &&
            m.Date >= input.EndDate.Date && m.Status != "Cancelled" && m.Status != "Completed").ToListAsync();
        foreach (var meeting in meetings)
        {
            meeting.ChangeoverId = changeover.Id;
            meeting.Decision = "Pending";
        }

        Audit("Minister deactivated", "Changeover", input.Reason, diary.Minister.Email, subject: diary.Minister);
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { changeoverId = changeover.Id, futureAppointments = meetings.Count });
    }

    [HttpPost("changeovers/{id:int}/incoming-minister")]
    public async Task<IActionResult> AddIncomingMinister(int id, IncomingInput input)
    {
        var changeover = await Db.MinisterChangeovers.FindAsync(id);
        if (changeover == null) return NotFound();
        if (changeover.IncomingMinisterId.HasValue) return Conflict(new { message = "Incoming minister already added." });
        var email = input.Email.Trim().ToLowerInvariant();
        if (!email.Contains('@') || string.IsNullOrWhiteSpace(input.Name) ||
            string.IsNullOrWhiteSpace(input.Portfolio) || input.StartDate.Date < changeover.EndDate.Date)
            return BadRequest(new { message = "Enter valid incoming minister details and a start date." });
        if (await Db.Users.AnyAsync(u => u.Email == email)) return Conflict(new { message = "Email already exists." });

        var password = TemporaryPassword();
        var user = new User
        {
            FullName = input.Name.Trim(), Email = email, Role = "Minister", Initials = Initials(input.Name),
            Portfolio = input.Portfolio.Trim(), PasswordHash = BCrypt.Net.BCrypt.HashPassword(password), MustChangePassword = true
        };
        changeover.IncomingMinister = user;
        changeover.Status = "IncomingAdded";
        changeover.StartDate = input.StartDate.Date;
        Audit("Incoming minister added", "Changeover", user.FullName, email, subject: user);
        await Db.SaveChangesAsync();
        return Ok(new { newMinisterId = user.Id, temporaryPassword = password });
    }

    [HttpGet("pas")]
    public async Task<IActionResult> ListPas([FromQuery] string? search)
    {
        search = search?.Trim() ?? "";
        var users = Db.Users.Where(u => u.IsActive && u.Role == "PA" &&
            (u.FullName.Contains(search) || u.Email.Contains(search)));
        var result = await users.OrderBy(u => u.FullName).Select(u => new
        {
            u.Id, u.FullName, u.Initials, u.Email,
            assignedTo = Db.Diaries.Where(d => d.PaId == u.Id && d.Status == "Active")
                .Select(d => d.Minister!.FullName).FirstOrDefault()
        }).ToListAsync();
        return Ok(result.Select(u => new { u.Id, u.FullName, u.Initials, u.Email, u.assignedTo,
            availability = u.assignedTo == null ? "Available" : "Assigned" }));
    }

    [HttpGet("secretariat-staff")]
    public async Task<IActionResult> ListStaff([FromQuery] string? search)
    {
        search = search?.Trim() ?? "";
        return Ok(await Db.Users.Where(u => u.IsActive && u.Role == "Secretariat" &&
                (u.FullName.Contains(search) || u.Email.Contains(search)))
            .OrderBy(u => u.FullName).Select(u => new { u.Id, u.FullName, u.Initials, u.Email, u.Designation })
            .ToListAsync());
    }

    [HttpGet("diaries")]
    public async Task<IActionResult> ListDiaries() =>
        Ok(await Db.Diaries.OrderBy(d => d.Status).ThenBy(d => d.Minister!.FullName).Select(d => new
        {
            d.Id, d.MinisterId, minister = d.Minister!.FullName, d.Minister.Initials, d.Minister.Portfolio,
            d.PaId, pa = d.Pa == null ? null : d.Pa.FullName, d.Status, d.StartDate, d.EndDate,
            staff = d.StaffMembers.Select(s => new { s.UserId, s.User!.FullName, s.AccessLevel }).ToList()
        }).ToListAsync());

    [HttpPost("diaries")]
    public async Task<IActionResult> CreateDiary(DiaryInput input)
    {
        var staff = input.Staff ?? (input.StaffIds ?? []).Select(id => new StaffInput(id, "ViewOnly")).ToList();
        if (input.StartDate == default || staff.Select(s => s.UserId).Distinct().Count() != staff.Count ||
            staff.Any(s => s.AccessLevel is not ("ViewOnly" or "ViewWithNotes" or "Configurable")))
            return BadRequest(new { message = "Enter a start date and valid, unique staff assignments." });

        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var minister = await Db.Users.FindAsync(input.MinisterId);
        var pa = await Db.Users.FindAsync(input.PaId);
        var staffIds = staff.Select(s => s.UserId).ToList();
        if (minister is not { Role: "Minister", IsActive: true } || pa is not { Role: "PA", IsActive: true } ||
            await Db.Users.CountAsync(u => staffIds.Contains(u.Id) && u.Role == "Secretariat" && u.IsActive) != staff.Count)
            return BadRequest(new { message = "Select an active minister, PA and Secretariat staff." });
        if (await Db.Diaries.AnyAsync(d => d.Status == "Active" && (d.MinisterId == minister.Id || d.PaId == pa.Id)))
            return Conflict(new { message = "The minister or PA already has an active diary." });
        var changeover = input.ChangeoverId.HasValue
            ? await Db.MinisterChangeovers.FindAsync(input.ChangeoverId.Value) : null;
        if (input.ChangeoverId.HasValue && (changeover?.IncomingMinisterId != minister.Id ||
                changeover.Status != "IncomingAdded" || input.StartDate.Date < changeover.EndDate.Date))
            return BadRequest(new { message = "Invalid changeover or start date for this minister." });

        var diary = new Diary { MinisterId = minister.Id, PaId = pa.Id, StartDate = input.StartDate.Date };
        foreach (var assignment in staff)
            diary.StaffMembers.Add(new DiaryStaff { UserId = assignment.UserId, AccessLevel = assignment.AccessLevel });
        Db.Diaries.Add(diary);
        if (changeover != null)
        {
            changeover.StartDate = diary.StartDate;
            changeover.Status = await Db.Meetings.AnyAsync(m => m.ChangeoverId == changeover.Id && m.Decision == "Pending")
                ? "DiaryCreated" : "Completed";
        }
        await Db.SaveChangesAsync();
        foreach (var recipient in staffIds.Append(pa.Id))
            Notify(recipient, "Diary created", $"You are assigned to {minister.FullName}'s diary.", "Diary", diary.Id);
        Audit("Diary created", "Changeover", minister.FullName, diary.Id.ToString(), subject: minister);
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return StatusCode(201, new { diaryId = diary.Id, ministerName = minister.FullName, minister.Portfolio,
            paName = pa.FullName, diary.CreatedAt });
    }

    [HttpGet("changeovers/{id:int}/appointments")]
    public async Task<IActionResult> FutureAppointments(int id, [FromQuery] string? status)
    {
        if (!await Db.MinisterChangeovers.AnyAsync(c => c.Id == id)) return NotFound();
        var list = await Db.Meetings.Where(m => m.ChangeoverId == id).OrderBy(m => m.Date).ThenBy(m => m.StartTime)
            .Select(m => new { m.Id, m.Title, m.Date, m.StartTime, m.EndTime, m.Venue, m.Priority,
                status = m.Decision == "Decided" && m.Source == "Transferred" ? "Transferred" : m.Decision ?? m.Status })
            .ToListAsync();
        return Ok(new
        {
            summary = new { total = list.Count, pending = list.Count(m => m.status == "Pending"),
                decided = list.Count(m => m.status != "Pending"), cancelled = list.Count(m => m.status == "Cancelled"),
                rescheduled = list.Count(m => m.status == "Rescheduled"), transferred = list.Count(m => m.status == "Transferred") },
            items = list.Where(m => string.IsNullOrEmpty(status) || status == "All" || m.status == status)
        });
    }

    [HttpPost("changeovers/{id:int}/appointments/decide")]
    public async Task<IActionResult> DecideAppointments(int id, DecisionInput input)
    {
        if (input.Action is not ("Transfer" or "Cancel" or "Reschedule") || input.MeetingIds.Count == 0)
            return BadRequest(new { message = "Choose appointments and a valid action." });
        if (input.Action == "Reschedule" && (!input.Date.HasValue ||
            (input.StartTime == null) != (input.EndTime == null) ||
            (input.StartTime != null && !ValidTimes(input.StartTime, input.EndTime!))))
            return BadRequest(new { message = "Choose a date and valid times to reschedule." });

        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var changeover = await Db.MinisterChangeovers.FindAsync(id);
        if (changeover == null) return NotFound();
        var diary = await Db.Diaries.SingleOrDefaultAsync(d =>
            d.MinisterId == changeover.IncomingMinisterId && d.Status == "Active");
        if (input.Action != "Cancel" && diary == null)
            return Conflict(new { message = "Create the incoming minister's diary first." });

        var conflicts = new List<object>();
        var done = 0;
        foreach (var meetingId in input.MeetingIds.Distinct())
        {
            var meeting = await Db.Meetings.Include(m => m.FreeSlot)
                .SingleOrDefaultAsync(m => m.Id == meetingId && m.ChangeoverId == id && m.Decision == "Pending");
            if (meeting == null)
            {
                conflicts.Add(new { meetingId, reason = "Appointment is not pending in this changeover." });
                continue;
            }
            if (input.Action != "Cancel")
            {
                var date = input.Date?.Date ?? meeting.Date.Date;
                var start = input.StartTime ?? meeting.StartTime;
                var end = input.EndTime ?? meeting.EndTime;
                if (date < diary!.StartDate.Date || await HasClash(diary.Id, date, start, end, meeting.Id))
                {
                    conflicts.Add(new { meetingId, reason = "Time conflicts with the new diary." });
                    continue;
                }
                if (input.Action == "Reschedule")
                {
                    meeting.PreviousDate = meeting.Date;
                    meeting.PreviousStartTime = meeting.StartTime;
                    meeting.PreviousEndTime = meeting.EndTime;
                    meeting.Status = "Rescheduled";
                    meeting.Decision = "Rescheduled";
                }
                else
                {
                    meeting.Source = "Transferred";
                    meeting.InheritedStatus = "Pending";
                    meeting.Decision = "Decided";
                }
                meeting.DiaryId = diary.Id;
                meeting.Date = date;
                meeting.StartTime = start;
                meeting.EndTime = end;
                meeting.DurationMinutes = Duration(start, end);
                Notify(diary.MinisterId, "Diary appointment updated", meeting.Title, "Meeting", meeting.Id);
                if (diary.PaId is int pa) Notify(pa, "Diary appointment updated", meeting.Title, "Meeting", meeting.Id);
            }
            else
            {
                meeting.Status = "Cancelled";
                meeting.Decision = "Cancelled";
            }
            if (meeting.FreeSlot != null) meeting.FreeSlot.IsBooked = false;
            meeting.FreeSlotId = null;
            Audit(input.Action, "Changeover", meeting.Title, meeting.Id.ToString());
            await Db.SaveChangesAsync();
            done++;
        }
        if (diary != null && !await Db.Meetings.AnyAsync(m => m.ChangeoverId == id && m.Decision == "Pending"))
            changeover.Status = "Completed";
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { done, conflicts });
    }

    [HttpGet("audit/{id:int}")]
    public async Task<IActionResult> AuditDetails(int id)
    {
        var log = await Db.AuditLogs.FindAsync(id);
        if (log == null) return NotFound();
        return Ok(new { log.Id, log.Action, user = log.SubjectName, role = log.SubjectRole,
            dateTime = log.CreatedAt, log.AffectedRecord, log.OldValue, log.NewValue,
            log.Device, log.IpAddress, log.ByName });
    }
}
