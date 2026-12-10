using DashLane.Models;

namespace DashLane.Services;

/// <summary>
/// Admin-configured tier rates shared by rider quotes and driver payout estimates.
/// Rates are HST-inclusive and designed for low-cost rideshare. Wheelchair-accessible
/// trips use the Standard defaults.
/// </summary>
public static class FareSchedule
{
    public static readonly FareRate[] Rates =
    [
        new(VehicleTier.Standard, 1m, .25m, .04m, 2.50m, 4),
        new(VehicleTier.Comfort, 1.25m, .30m, .05m, 3m, 4),
        new(VehicleTier.XL, 1.50m, .36m, .06m, 3.75m, 6),
        new(VehicleTier.WheelchairAccessible, 1m, .25m, .04m, 2.50m, 4)
    ];

    internal static readonly FareRate[] PreviousRates =
    [
        new(VehicleTier.Standard, 4.00m, .92m, .22m, 8.50m, 4),
        new(VehicleTier.Comfort, 5.00m, 1.15m, .28m, 11m, 4),
        new(VehicleTier.XL, 6.50m, 1.45m, .34m, 14m, 6),
        new(VehicleTier.WheelchairAccessible, 4.00m, .92m, .22m, 8.50m, 4)
    ];

    /// <summary>Earlier defaults; rows still holding these values are upgraded at startup.</summary>
    public static readonly FareRate[] LegacyRates =
    [
        new(VehicleTier.Standard, 5m, 1.25m, .35m, 8m, 4),
        new(VehicleTier.Comfort, 6m, 1.50m, .40m, 11m, 4),
        new(VehicleTier.XL, 8m, 1.80m, .50m, 15m, 6),
        new(VehicleTier.WheelchairAccessible, 8m, 1.80m, .50m, 15m, 4)
    ];

    /// <summary>Kilometres beyond this are highway driving and billed at <see cref="LongDistanceFactor"/>.</summary>
    public const decimal LongDistanceFromKm = 60m;
    public const decimal LongDistanceFactor = .6m;
    public const decimal MaxSurge = 1.5m;
    public const decimal MinimumSeatPrice = 1m;

    public static FareRate? Find(VehicleTier tier) =>
        Rates.SingleOrDefault(rate => rate.Tier == tier);

    public static decimal EstimateTripFare(VehicleTier tier, decimal distanceKm, decimal durationMin,
        decimal surgeMultiplier = 1m)
    {
        var rate = Find(tier) ?? throw new ArgumentOutOfRangeException(nameof(tier));
        return EstimateTripFare(new RideFareRate { Tier = rate.Tier, BaseFee = rate.BaseFee,
            PerKm = rate.PerKm, PerMin = rate.PerMin, Minimum = rate.Minimum, Capacity = rate.Capacity },
            distanceKm, durationMin, surgeMultiplier);
    }

    public static decimal EstimateTripFare(RideFareRate rate, decimal distanceKm, decimal durationMin,
        decimal surgeMultiplier = 1m)
    {
        if (distanceKm <= 0 || durationMin <= 0) throw new ArgumentOutOfRangeException(nameof(distanceKm));
        var surge = Math.Clamp(surgeMultiplier, 1m, MaxSurge);
        return Money(Math.Max(rate.Minimum,
            (rate.BaseFee + DistanceCharge(rate.PerKm, distanceKm) + durationMin * rate.PerMin) * surge));
    }

    /// <summary>Distance portion of a fare, with the highway taper applied past <see cref="LongDistanceFromKm"/>.</summary>
    public static decimal DistanceCharge(decimal perKm, decimal distanceKm)
    {
        var city = Math.Min(distanceKm, LongDistanceFromKm);
        var highway = Math.Max(0m, distanceKm - LongDistanceFromKm);
        return city * perKm + highway * perKm * LongDistanceFactor;
    }

    /// <summary>A posted ride shares the trip cost across the vehicle's seats.</summary>
    public static decimal EstimateSeatPrice(VehicleTier tier, decimal distanceKm, decimal durationMin,
        decimal surgeMultiplier = 1m)
    {
        var rate = Find(tier) ?? throw new ArgumentOutOfRangeException(nameof(tier));
        var trip = EstimateTripFare(tier, distanceKm, durationMin, surgeMultiplier);
        return Money(Math.Max(MinimumSeatPrice, trip / rate.Capacity));
    }

    /// <summary>Gentle demand pricing: no surge until riders outnumber drivers 1.5 to 1, capped at 1.5×.</summary>
    public static decimal Surge(int riders, int drivers)
    {
        if (riders == 0) return 1m;
        var ratio = drivers == 0 ? 2m : (decimal)riders / drivers;
        return ratio <= 1.5m ? 1m : Math.Round(Math.Clamp(1m + (ratio - 1.5m) * .25m, 1m, MaxSurge), 2);
    }

    public static decimal Money(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}

public record FareRate(VehicleTier Tier, decimal BaseFee, decimal PerKm, decimal PerMin,
    decimal Minimum, int Capacity);
