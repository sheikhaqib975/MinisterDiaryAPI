using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MinisterDiary.Api.Data;
using MinisterDiary.Api.DTOs;
using MinisterDiary.Api.Models;

namespace MinisterDiary.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin")]
public partial class AdminController(AppDbContext db) : DiaryApiController(db)
{
    [HttpGet("dashboard")]
    [HttpGet("/api/dashboard/admin")]
    public async Task<IActionResult> GetDashboard()
    {
        var totalUsers = await Db.Users.CountAsync();
        var activeUsers = await Db.Users.CountAsync(u => u.IsActive);
        var inactiveUsers = totalUsers - activeUsers;
        var activeDiaries = await Db.Diaries.CountAsync(d => d.Status == "Active");
        return Ok(new { totalUsers, activeUsers, inactiveUsers, activeDiaries,
            active = activeUsers, inactive = inactiveUsers, diary = activeDiaries });
    }

    [HttpGet("users")]
    public async Task<IActionResult> GetUsers(string? status, string? role, string? search)
    {
        var query = Db.Users.AsQueryable();
        if (status is "Active" or "Inactive") query = query.Where(u => u.IsActive == (status == "Active"));
        if (!string.IsNullOrWhiteSpace(role) && role != "All roles") query = query.Where(u => u.Role == role);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim();
            query = query.Where(u => u.FullName.Contains(value) || u.Email.Contains(value));
        }
        return Ok(await query.OrderBy(u => u.FullName).Select(u => new
        {
            u.Id, u.FullName, u.Initials, u.Role, u.Email, u.IsActive,
            name = u.FullName, roleAndEmail = u.Role + " · " + u.Email,
            status = u.IsActive ? "Active" : "Inactive"
        }).ToListAsync());
    }

    private static bool ValidUser(string name, string email, string role) =>
        !string.IsNullOrWhiteSpace(name) && email.Contains('@') &&
        role is "Admin" or "Minister" or "PA" or "Secretariat" or "PM";

    [HttpPost("users")]
    public async Task<IActionResult> AddUser(CreateUserDto input)
    {
        if (!ValidUser(input.FullName, input.Email, input.Role))
            return BadRequest(new { message = "Enter a name, email and valid role." });

        var email = input.Email.Trim().ToLowerInvariant();
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (await Db.Users.AnyAsync(u => u.Email == email)) return Conflict(new { message = "Email already exists." });
        var password = string.IsNullOrWhiteSpace(input.Password) ? TemporaryPassword() : input.Password;
        if (password.Length < 8) return BadRequest(new { message = "Use at least eight password characters." });
        var user = new User
        {
            FullName = input.FullName.Trim(), Initials = string.IsNullOrWhiteSpace(input.Initials)
                ? Initials(input.FullName) : input.Initials,
            Email = email, Role = input.Role, IsActive = input.IsActive ?? true,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password), MustChangePassword = true,
            Designation = input.Designation, Portfolio = input.Portfolio
        };
        Db.Users.Add(user);
        await Db.SaveChangesAsync();

        if (input.AssignedMinisterId.HasValue && !await AssignUser(user, input.AssignedMinisterId.Value))
            return Conflict(new { message = "The selected diary cannot accept this assignment." });
        Audit("Account created", "User", user.FullName, email, subject: user);
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { id = user.Id, userId = user.Id, temporaryPassword = password });
    }

    [HttpPut("users/{id:int}")]
    public async Task<IActionResult> UpdateUser(int id, UpdateUserDto input)
    {
        if (!ValidUser(input.FullName, input.Email, input.Role))
            return BadRequest(new { message = "Enter a name, email and valid role." });
        var email = input.Email.Trim().ToLowerInvariant();
        await using var tx = await Db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var user = await Db.Users.FindAsync(id);
        if (user == null) return NotFound();
        if (id == UserId && (input.Role != "Admin" || input.IsActive == false)) return Forbid();
        if (await Db.Users.AnyAsync(u => u.Email == email && u.Id != id)) return Conflict(new { message = "Email already exists." });

        var previousRole = user.Role;
        var previousDesignation = user.Designation;
        if (previousRole != input.Role &&
            await Db.Diaries.AnyAsync(d => d.Status == "Active" && (d.MinisterId == id || d.PaId == id ||
                d.StaffMembers.Any(s => s.UserId == id))))
            return Conflict(new { message = "Remove active diary assignments before changing this role." });
        user.FullName = input.FullName.Trim();
        user.Initials = Initials(user.FullName);
        user.Email = email;
        user.Role = input.Role;
        user.Designation = input.Designation;
        user.Portfolio = input.Portfolio;
        if (input.IsActive.HasValue) user.IsActive = input.IsActive.Value;
        if (input.AssignedMinisterId.HasValue && !await AssignUser(user, input.AssignedMinisterId.Value))
            return Conflict(new { message = "The selected diary cannot accept this assignment." });
        var roleChanged = previousRole != user.Role || previousDesignation != user.Designation;
        Audit(roleChanged ? "Role changed" : "Account updated", "User", user.FullName, email,
            $"{previousRole} {previousDesignation}", $"{user.Role} {user.Designation}", user);
        await Db.SaveChangesAsync();
        await tx.CommitAsync();
        return await GetUser(id);
    }

    private async Task<bool> AssignUser(User user, int ministerId)
    {
        if (user.Role is not ("PA" or "Secretariat") || !user.IsActive) return false;
        var diary = await Db.Diaries.Include(d => d.StaffMembers).SingleOrDefaultAsync(d =>
            d.MinisterId == ministerId && d.Status == "Active");
        if (diary == null) return false;
        if (user.Role == "PA")
        {
            if (diary.PaId.HasValue && diary.PaId != user.Id) return false;
            if (await Db.Diaries.AnyAsync(d => d.PaId == user.Id && d.Status == "Active" && d.Id != diary.Id))
                return false;
            diary.PaId = user.Id;
        }
        else if (!diary.StaffMembers.Any(s => s.UserId == user.Id))
        {
            diary.StaffMembers.Add(new DiaryStaff { UserId = user.Id });
        }
        return true;
    }

    public record UserStatusInput(bool? IsActive);

    [HttpPut("users/{id:int}/status")]
    public async Task<IActionResult> UserStatus(int id, UserStatusInput input)
    {
        var user = await Db.Users.FindAsync(id);
        if (user == null) return NotFound();
        var active = input.IsActive ?? !user.IsActive;
        if (id == UserId && !active) return Forbid();
        user.IsActive = active;
        Audit(active ? "Account activated" : "Account deactivated", "User", user.FullName, user.Email, subject: user);
        await Db.SaveChangesAsync();
        return Ok(new { user.IsActive });
    }

    [HttpPost("changeover")]
    public Task<IActionResult> LegacyChangeover(MinisterChangeoverDto input) =>
        StartChangeover(new OutgoingInput(input.OutgoingMinisterId, input.TransitionDate, input.Reason));

    [HttpGet("audit-logs")]
    [HttpGet("audit")]
    public async Task<IActionResult> AuditList(string? search, string? category, int page = 1)
    {
        var query = Db.AuditLogs.AsQueryable();
        if (!string.IsNullOrWhiteSpace(category) && category != "All") query = query.Where(a => a.Category == category);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            query = query.Where(a => a.Action.Contains(text) || a.Description.Contains(text) ||
                a.SubjectName.Contains(text) || (a.AffectedRecord != null && a.AffectedRecord.Contains(text)));
        }
        return Ok(await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Skip((Math.Clamp(page, 1, 100000) - 1) * 50).Take(50).Select(a => new
            {
                a.Id, a.Action, a.Category, a.Description, a.ByName, a.CreatedAt, a.SubjectName,
                a.SubjectRole, role = a.SubjectRole, record = a.AffectedRecord, a.OldValue, a.NewValue,
                a.Device, a.IpAddress
            }).ToListAsync());
    }
}
