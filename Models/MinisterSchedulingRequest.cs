namespace MinisterDiary.Api.Models;

public class MinisterSchedulingRequest
{
    public int Id { get; set; }
    public int DiaryId { get; set; }
    public int MinisterId { get; set; }
    public int AssignedPaId { get; set; }
    public string MeetingWith { get; set; } = "";
    public string NoteForPa { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public int? ScheduledMeetingId { get; set; }
    public int? MeetingRequestId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}
