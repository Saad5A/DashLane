namespace DashLane.Models;

public record ActivityViewModel(IReadOnlyList<RecentTripItemViewModel> Trips)
{
    public IReadOnlyList<MemberNotice> Notices { get; init; } = [];
}
