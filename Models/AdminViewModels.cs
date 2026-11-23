using System.ComponentModel.DataAnnotations;

namespace DashLane.Models;

public class MemberNotice
{
    public int Id { get; set; }
    public int MemberId { get; set; }
    public string Message { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}
public class AdminAuditEntry
{
    public int Id { get; set; }
    public int AdminMemberId { get; set; }
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}
public record AdminRideRow(Guid Id, bool IsPosted, string Origin, string Destination, string Driver,
    string Plate, DateTime Departure, int Seats, decimal Fare, string Status, double? OriginLatitude,
    double? OriginLongitude, double? DestinationLatitude, double? DestinationLongitude)
{
    public bool IsChatFlagged { get; init; }
}
public record AdminModerationAlertViewModel(ChatModerationAlert Alert, string Rider, string Driver, string Sender);
public record AdminChatTranscriptLine(string Sender, string Text, DateTime CreatedUtc);
public record AdminPassenger(string Name, int Seats, string Status);
public record AdminRidesViewModel(IReadOnlyList<AdminRideRow> Rides, string? Query, string Status,
    AdminRideRow? Selected, IReadOnlyList<AdminPassenger> Passengers)
{
    public IReadOnlyList<Member> MatchingMembers { get; init; } = [];
    public IReadOnlyList<AdminModerationAlertViewModel> Alerts { get; init; } = [];
    public IReadOnlyList<AdminChatTranscriptLine> Transcript { get; init; } = [];
}
public record AdminMemberRow(Member Member, DriverProfile? Driver, int Trips);
public record AdminMembersViewModel(IReadOnlyList<AdminMemberRow> Members, string? Query, string Role);
public record AdminVerificationsViewModel(IReadOnlyList<DriverProfile> Applicants, DriverProfile? Selected, string Status);
public record AdminOverviewViewModel(int ActiveToday, int Pending, int TotalMembers, decimal GrossVolume,
    IReadOnlyList<DriverProfile> Queue, IReadOnlyList<AdminRideRow> Trips, IReadOnlyList<AdminRideRow> Corridors)
{
    public int SafetyFlags { get; init; }
    public IReadOnlyList<AdminModerationAlertViewModel> Alerts { get; init; } = [];
}
public class AdminReviewInput
{
    public int Id { get; set; }
    [Required, StringLength(20)] public string Decision { get; set; } = "";
    [Required, StringLength(1000)] public string Notes { get; set; } = "";
}
public class AdminMemberInput
{
    public int Id { get; set; }
    [Required, StringLength(20)] public string Action { get; set; } = "";
    [Required, StringLength(1000)] public string Reason { get; set; } = "";
}
public class AdminCancelInput
{
    public Guid Id { get; set; }
    public bool IsPosted { get; set; }
    [Required, StringLength(1000)] public string Reason { get; set; } = "";
}
