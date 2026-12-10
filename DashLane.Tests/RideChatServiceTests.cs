using DashLane.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DashLane.Tests;

[TestClass]
public class RideChatServiceTests
{
    private RideService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _service = new RideService(null!, TimeProvider.System, null!, new ChatModerationService());
    }

    [TestMethod]
    public async Task SendChatAsync_WhitespaceOnlyMessage_ReturnsValidationError()
    {
        // Arrange
        const string message = "   ";
        var tripId = Guid.NewGuid();

        // Act
        var result = await _service.SendChatAsync(tripId, 42, message, CancellationToken.None);

        // Assert
        Assert.AreEqual("Enter a message of 1 to 500 characters.", result.Error);
        Assert.IsTrue(result.Delivery is null);
    }

    [TestMethod]
    public async Task SendChatAsync_MessageOverFiveHundredCharacters_ReturnsValidationError()
    {
        // Arrange
        var message = new string('a', 501);
        var tripId = Guid.NewGuid();

        // Act
        var result = await _service.SendChatAsync(tripId, 42, message, CancellationToken.None);

        // Assert
        Assert.AreEqual("Enter a message of 1 to 500 characters.", result.Error);
        Assert.IsTrue(result.Delivery is null);
    }
}
