using System.Security.Claims;
using DashLane.Controllers;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace DashLane.Tests;

[TestClass]
public class RidesControllerTests
{
    private const int MemberId = 42;
    private static readonly CancellationToken Token = CancellationToken.None;
    private Mock<IRideService> _rides = null!;
    private Mock<IMembershipService> _members = null!;
    private Mock<ILocationRouteService> _locations = null!;
    private RidesController _controller = null!;

    [TestInitialize]
    public void Initialize()
    {
        _rides = new Mock<IRideService>(MockBehavior.Strict);
        _members = new Mock<IMembershipService>(MockBehavior.Strict);
        _locations = new Mock<ILocationRouteService>(MockBehavior.Strict);
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(host => host.EnvironmentName).Returns("Production");
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, MemberId.ToString())], "Test"))
        };
        _controller = new RidesController(_rides.Object, TimeProvider.System, _members.Object,
            environment.Object, _locations.Object, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, Mock.Of<ITempDataProvider>())
        };
    }

    [TestMethod]
    public async Task Status_ExistingTrip_ReturnsViewWithTrip()
    {
        // Arrange
        var trip = AssignedTrip(Guid.NewGuid());
        _members.Setup(service => service.FindAsync(MemberId)).ReturnsAsync(new Member { Id = MemberId });
        _rides.Setup(service => service.TripAsync(trip.Id, MemberId, false, Token)).ReturnsAsync(trip);

        // Act
        var result = await _controller.Status(trip.Id, Token, autoRefresh: true);

        // Assert
        Assert.IsInstanceOfType(result, typeof(ViewResult));
        var view = (ViewResult)result;
        Assert.AreEqual(trip, view.Model);
        Assert.AreEqual(true, view.ViewData["AutoRefresh"]);
        _members.Verify(service => service.FindAsync(MemberId), Times.Once());
        _rides.Verify(service => service.TripAsync(trip.Id, MemberId, false, Token), Times.Once());
    }

    [TestMethod]
    public async Task Status_UnknownTrip_ReturnsNotFound()
    {
        // Arrange
        var id = Guid.NewGuid();
        _members.Setup(service => service.FindAsync(MemberId)).ReturnsAsync(new Member { Id = MemberId });
        _rides.Setup(service => service.TripAsync(id, MemberId, false, Token)).ReturnsAsync((TripStatusViewModel?)null);

        // Act
        var result = await _controller.Status(id, Token);

        // Assert
        Assert.IsInstanceOfType(result, typeof(NotFoundResult));
        _members.Verify(service => service.FindAsync(MemberId), Times.Once());
        _rides.Verify(service => service.TripAsync(id, MemberId, false, Token), Times.Once());
    }

    [TestMethod]
    public async Task Cancel_ValidTrip_RedirectsToStatus()
    {
        // Arrange
        var trip = AssignedTrip(Guid.NewGuid());
        var input = new TripCancelInput(0m);
        _members.Setup(service => service.FindAsync(MemberId)).ReturnsAsync(new Member { Id = MemberId });
        _rides.Setup(service => service.TripAsync(trip.Id, MemberId, false, Token)).ReturnsAsync(trip);
        _rides.Setup(service => service.CancelTripAsync(trip.Id, MemberId, input.ExpectedFee, Token))
            .ReturnsAsync((string?)null);

        // Act
        var result = await _controller.Cancel(trip.Id, input, Token);

        // Assert
        Assert.IsInstanceOfType(result, typeof(RedirectToActionResult));
        var redirect = (RedirectToActionResult)result;
        Assert.AreEqual(nameof(RidesController.Status), redirect.ActionName);
        Assert.IsNotNull(redirect.RouteValues);
        Assert.AreEqual(trip.Id, redirect.RouteValues["id"]);
        Assert.AreEqual("Your trip was updated.", _controller.TempData["RideNotice"]);
        _members.Verify(service => service.FindAsync(MemberId), Times.Once());
        _rides.Verify(service => service.TripAsync(trip.Id, MemberId, false, Token), Times.Once());
        _rides.Verify(service => service.CancelTripAsync(trip.Id, MemberId, input.ExpectedFee, Token), Times.Once());
    }

    [TestMethod]
    public async Task Cancel_ChangedCancellationFee_RedirectsWithBusinessRuleNotice()
    {
        // Arrange
        var trip = AssignedTrip(Guid.NewGuid());
        var input = new TripCancelInput(0m);
        const string error = "The cancellation fee changed. Review the updated fee and confirm again.";
        _members.Setup(service => service.FindAsync(MemberId)).ReturnsAsync(new Member { Id = MemberId });
        _rides.Setup(service => service.TripAsync(trip.Id, MemberId, false, Token)).ReturnsAsync(trip);
        _rides.Setup(service => service.CancelTripAsync(trip.Id, MemberId, input.ExpectedFee, Token)).ReturnsAsync(error);

        // Act
        var result = await _controller.Cancel(trip.Id, input, Token);

        // Assert
        Assert.IsInstanceOfType(result, typeof(RedirectToActionResult));
        Assert.AreEqual(nameof(RidesController.Status), ((RedirectToActionResult)result).ActionName);
        Assert.AreEqual(error, _controller.TempData["RideNotice"]);
        _members.Verify(service => service.FindAsync(MemberId), Times.Once());
        _rides.Verify(service => service.TripAsync(trip.Id, MemberId, false, Token), Times.Once());
        _rides.Verify(service => service.CancelTripAsync(trip.Id, MemberId, input.ExpectedFee, Token), Times.Once());
    }

    [TestMethod]
    public async Task Cancel_InvalidModel_RedirectsWithoutCancelling()
    {
        // Arrange
        var trip = AssignedTrip(Guid.NewGuid());
        var input = new TripCancelInput(-1m);
        _controller.ModelState.AddModelError(nameof(input.ExpectedFee), "The fee must be between 0 and 5.");
        _members.Setup(service => service.FindAsync(MemberId)).ReturnsAsync(new Member { Id = MemberId });
        _rides.Setup(service => service.TripAsync(trip.Id, MemberId, false, Token)).ReturnsAsync(trip);

        // Act
        var result = await _controller.Cancel(trip.Id, input, Token);

        // Assert
        Assert.IsInstanceOfType(result, typeof(RedirectToActionResult));
        Assert.AreEqual(nameof(RidesController.Status), ((RedirectToActionResult)result).ActionName);
        Assert.IsFalse(_controller.ModelState.IsValid);
        Assert.AreEqual("Check the submitted values and try again.", _controller.TempData["RideNotice"]);
        _members.Verify(service => service.FindAsync(MemberId), Times.Once());
        _rides.Verify(service => service.TripAsync(trip.Id, MemberId, false, Token), Times.Once());
        _rides.Verify(service => service.CancelTripAsync(It.IsAny<Guid>(), It.IsAny<int>(),
            It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    public async Task SaveRequest_InvalidRoute_ReturnsRequestViewWithModelStateError()
    {
        // Arrange
        var form = new RideRequestForm { PickupId = "oakville", DestinationId = "oakville" };
        const string error = "Choose different locations for every stop.";
        _rides.Setup(service => service.FareRatesAsync(Token)).ReturnsAsync(Array.Empty<RideFareRate>());
        _rides.Setup(service => service.QuoteAsync(It.IsAny<RideQuoteRequest>(), Token))
            .ReturnsAsync(Array.Empty<TierFare>());
        _locations.Setup(service => service.ResolveAsync(form, form.PickupId, form.DestinationId, null, Token))
            .ThrowsAsync(new ArgumentException(error));

        // Act
        var result = await _controller.SaveRequest(form, "continue", Token);

        // Assert
        Assert.IsInstanceOfType(result, typeof(ViewResult));
        var view = (ViewResult)result;
        Assert.AreEqual(nameof(RidesController.Request), view.ViewName);
        Assert.IsInstanceOfType(view.Model, typeof(RideRequestViewModel));
        Assert.IsFalse(_controller.ModelState.IsValid);
        var destinationState = _controller.ModelState["Form.DestinationId"];
        Assert.IsNotNull(destinationState);
        Assert.AreEqual(error, destinationState.Errors.Single().ErrorMessage);
        _rides.Verify(service => service.FareRatesAsync(Token), Times.Once());
        _locations.Verify(service => service.ResolveAsync(form, form.PickupId, form.DestinationId, null, Token),
            Times.Once());
    }

    [TestMethod]
    [DataRow("6.50", true)]
    [DataRow("12.00", true)]
    [DataRow("12.01", false)]
    [DataRow("0.00", false)]
    [DataRow("1.001", false)]
    public async Task SaveRequest_ValidatesRiderPriceAgainstServerMaximum(string amount, bool accepted)
    {
        var price = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        var form = new RideRequestForm
        {
            PickupId = "oakville", DestinationId = "union", RiderPrice = price,
            ExpectedFare = 12m, ExpectedSurge = 1m
        };
        var route = RideRouteCatalog.Find("oakville", "union")!;
        var origin = RideRouteCatalog.View.Places.Single(p => p.Id == route.PickupId);
        var destination = RideRouteCatalog.View.Places.Single(p => p.Id == route.DestinationId);
        _locations.Setup(service => service.ResolveAsync(form, form.PickupId, form.DestinationId, null, Token))
            .ReturnsAsync(new ResolvedLocationRoute(origin, destination, route, false));
        _rides.Setup(service => service.FareRatesAsync(Token))
            .ReturnsAsync(new[] { new RideFareRate { Tier = VehicleTier.Standard, Capacity = 4 } });
        _rides.Setup(service => service.QuoteAsync(It.IsAny<RideQuoteRequest>(), Token))
            .ReturnsAsync(new[] { new TierFare(VehicleTier.Standard, 1m, .25m, .04m, 2.50m, 1m, 12m, 0m, 12m) });

        var result = await _controller.SaveRequest(form, "continue", Token);

        if (accepted)
        {
            Assert.AreEqual(nameof(RidesController.Confirm), ((RedirectToActionResult)result).ActionName);
            var draft = System.Text.Json.JsonSerializer.Deserialize<RideDraft>((string)_controller.TempData["RideDraft"]!)!;
            Assert.IsTrue(draft.RiderChoseFare);
            Assert.AreEqual(price, CheckoutFare.From(draft).Total);
        }
        else
        {
            Assert.AreEqual(nameof(RidesController.Request), ((ViewResult)result).ViewName);
            Assert.IsTrue(_controller.ModelState["Form.RiderPrice"]!.Errors.Count > 0);
            Assert.IsFalse(_controller.TempData.ContainsKey("RideDraft"));
        }
    }

    private static TripStatusViewModel AssignedTrip(Guid id) =>
        new(id, "Assigned", IsDriver: false, Driver: "Taylor", Vehicle: null, Plate: null,
            Pickup: new RideMapPoint(43.4551, -79.6824), Destination: new RideMapPoint(43.6453, -79.3806),
            DriverPosition: null, PickupInstructions: null, AcceptanceDeadlineUtc: null, PickupEtaUtc: null,
            ServerUtc: DateTime.UnixEpoch, DriverLate: false, CancellationQuote: 0m, CancellationFee: null,
            CancellationReason: null, LockedFare: 47.37m, Surge: 1m, Discount: 0m, IncludedTax: null,
            Paid: null, PaymentMethod: null, PaymentReference: null, Reviewed: false, Messages: [], CanAdvance: false);
}
