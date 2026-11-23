using System.ComponentModel.DataAnnotations;

namespace DashLane.Models;

public class LocationRouteInput
{
    [StringLength(200)] public string? OriginAddress { get; set; }
    [StringLength(200)] public string? DestinationAddress { get; set; }
    [Range(-90d, 90d)] public double? OriginLatitude { get; set; }
    [Range(-180d, 180d)] public double? OriginLongitude { get; set; }
    [Range(-90d, 90d)] public double? DestinationLatitude { get; set; }
    [Range(-180d, 180d)] public double? DestinationLongitude { get; set; }
}

public record ResolvedLocationRoute(RidePlace Origin, RidePlace Destination, RidePreview Route, bool Estimated);
