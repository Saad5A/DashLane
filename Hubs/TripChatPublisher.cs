using DashLane.Models;
using Microsoft.AspNetCore.SignalR;

namespace DashLane.Hubs;

/// <summary>Delivers a saved chat message to the open conversation and a notification to the recipient's other pages.</summary>
public class TripChatPublisher(IHubContext<TripChatHub> hub)
{
    public async Task PublishAsync(Guid tripId, TripChatDelivery delivery, CancellationToken ct = default)
    {
        await hub.Clients.Group(TripChatHub.Group(tripId)).SendAsync("message", tripId, delivery.Message, ct);
        await hub.Clients.User(delivery.RecipientId.ToString()).SendAsync("notify", new
        {
            tripId,
            senderName = delivery.SenderName,
            message = delivery.Message
        }, ct);
    }
}
