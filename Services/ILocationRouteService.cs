using DashLane.Models;

namespace DashLane.Services;

public interface ILocationRouteService
{
    Task<int?[]> PickupEstimatesAsync(IReadOnlyList<RideMapPoint> drivers, RideMapPoint pickup,
        CancellationToken ct);

    Task<ResolvedLocationRoute> ResolveAsync(LocationRouteInput input, string? originId,
        string? destinationId, IReadOnlyList<PostRouteStopInput>? stops, CancellationToken ct);
}
