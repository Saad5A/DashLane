using DashLane.Models;

namespace DashLane.Services;

public interface IRideService
{
    Task<DispatchResult?> AcceptAsync(Guid id, int driverMemberId, CancellationToken ct);
    Task<string?> AdvanceTripAsync(Guid id, int memberId, RideStatus expected, bool demo, CancellationToken ct);
    Task<string?> CancelTripAsync(Guid id, int memberId, decimal expectedFee, CancellationToken ct);
    Task<IReadOnlyList<TripChatInboxItem>> ChatInboxAsync(int memberId, CancellationToken ct);
    Task<TripChatThread?> ChatThreadAsync(Guid id, int memberId, CancellationToken ct);
    Task<CheckoutResult> CheckoutAsync(RideDraft draft, int riderId, CheckoutInput input, CancellationToken ct);
    Task<(Promotion? Promotion, CheckoutFare Fare, string? Error)> CheckoutPromoAsync(
        RideDraft draft, int riderId, string code, CancellationToken ct);
    Task<DispatchResult?> DispatchAsync(int riderId, RideDispatchRequest request, CancellationToken ct);
    Task<IReadOnlyList<DriverProfile>> EligibleDriversAsync(double latitude, double longitude,
        VehicleTier tier, int passengers, bool accessible, int riderId, CancellationToken ct);
    Task<IReadOnlyList<RideFareRate>> FareRatesAsync(CancellationToken ct);
    Task<string?> IncidentAsync(Guid id, int memberId, string text, bool sos, CancellationToken ct,
        bool notifyContact = false);
    Task<IReadOnlyList<PostedRide>> PostedOptionsAsync(RideDraft draft, int riderId, CancellationToken ct);
    Task<IReadOnlyList<TierFare>> QuoteAsync(RideQuoteRequest request, CancellationToken ct);
    Task<Dictionary<int, RideRating>> RatingsAsync(int[] ids, CancellationToken ct);
    Task<string?> ReviewTripAsync(Guid id, int memberId, TripReviewInput input, CancellationToken ct);
    Task<RideBooking?> RiderBookingAsync(Guid id, int riderId, CancellationToken ct);
    Task<RideDraft?> SelectPostedAsync(RideDraft draft, Guid postedId, int riderId, CancellationToken ct);
    Task<(string? Error, TripChatDelivery? Delivery)> SendChatAsync(Guid id, int memberId, string text,
        CancellationToken ct);
    Task<TripStatusViewModel?> TripAsync(Guid id, int memberId, bool demo, CancellationToken ct);
    Task<string?> UpdateTripLocationAsync(Guid id, int memberId, TripLocationInput input, CancellationToken ct);
}
