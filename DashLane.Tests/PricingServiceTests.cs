using DashLane.Models;
using DashLane.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DashLane.Tests;

[TestClass]
public class PricingServiceTests
{
    [TestMethod]
    public void EstimateTripFare_OakvilleToUnionStandard_ReturnsCorridorFare()
    {
        // Arrange
        var route = RideRouteCatalog.Find("oakville", "union");

        // Act
        var fare = FareSchedule.EstimateTripFare(VehicleTier.Standard, route!.DistanceKm, route.DurationMin);

        // Assert
        Assert.AreEqual(47.37m, fare);
    }

    [TestMethod]
    public void EstimateTripFare_DistanceBeyondSixtyKilometres_AppliesHighwayRate()
    {
        // Arrange
        const decimal distanceKm = 80m;
        const decimal durationMin = 60m;

        // Act
        var fare = FareSchedule.EstimateTripFare(VehicleTier.Standard, distanceKm, durationMin);

        // Assert
        Assert.AreEqual(83.44m, fare);
    }

    [TestMethod]
    public void EstimatePayout_ThreeSeatsOnOakvilleToUnion_MultipliesPerSeatPrice()
    {
        // Arrange
        var route = RideRouteCatalog.Find("oakville", "union")!;
        var service = new DriverService(null!, TimeProvider.System, null!, null!);
        var request = new EstimatePayoutRequest
        {
            Tier = VehicleTier.Standard,
            DistanceKm = route.DistanceKm,
            DurationMin = route.DurationMin,
            AvailableSeats = 3
        };

        // Act
        var payout = service.EstimatePayout(request);

        // Assert
        Assert.AreEqual(11.84m, payout.EstimatedPricePerSeat);
        Assert.AreEqual(3, payout.AvailableSeats);
        Assert.AreEqual(35.52m, payout.EstimatedTotalEarnings);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void EstimateTripFare_NonPositiveDistance_ThrowsArgumentOutOfRangeException(int distanceKm)
    {
        // Arrange
        const decimal durationMin = 20m;

        // Act
        Action estimate = () => FareSchedule.EstimateTripFare(VehicleTier.Standard, distanceKm, durationMin);

        // Assert
        var exception = Assert.ThrowsException<ArgumentOutOfRangeException>(estimate);
        Assert.AreEqual("distanceKm", exception.ParamName);
    }

    [TestMethod]
    public void EstimateSeatPrice_ShortTrip_AppliesMinimumSeatPrice()
    {
        // Arrange
        const decimal distanceKm = 1m;
        const decimal durationMin = 5m;

        // Act
        var price = FareSchedule.EstimateSeatPrice(VehicleTier.Standard, distanceKm, durationMin);

        // Assert
        Assert.AreEqual(5m, price);
    }
}
