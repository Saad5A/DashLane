namespace DashLane.Models;

public class ChatModerationAlert
{
    public int Id { get; set; }
    public Guid RideBookingId { get; set; }
    public Guid? PostedRideId { get; set; }
    public int SenderMemberId { get; set; }
    public int RiderMemberId { get; set; }
    public int DriverMemberId { get; set; }
    public string OriginalMessage { get; set; } = "";
    public string ViolationCategory { get; set; } = "";
    public string MatchedTrigger { get; set; } = "";
    public string SanitizedPreview { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public bool IsResolved { get; set; }
    public string? ResolvedByAdminEmail { get; set; }
    public string? ResolutionNotes { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
}
