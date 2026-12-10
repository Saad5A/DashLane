using System.Security.Claims;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace DashLane.Hubs;

/// <summary>Real-time rider ↔ driver chat. Only the trip's rider and assigned driver may join or send.</summary>
[Authorize]
public class TripChatHub(RideService rides, TripChatPublisher publisher) : Hub
{
    public static string Group(Guid tripId) => "trip:" + tripId;

    public async Task<TripChatThread> Join(Guid tripId)
    {
        var thread = await rides.ChatThreadAsync(tripId, MemberId(), Context.ConnectionAborted)
            ?? throw new HubException("Trip unavailable.");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(tripId));
        // Typing and read receipts use the role recorded when this connection joined the trip.
        Context.Items[tripId] = thread.ViewerIsDriver;
        return thread;
    }

    public async Task<TripChatMessage> Send(Guid tripId, string text)
    {
        // Save the message before broadcasting so it is already in the trip history when clients receive it.
        var (error, delivery) = await rides.SendChatAsync(tripId, MemberId(), text ?? "", Context.ConnectionAborted);
        if (error != null || delivery == null) throw new HubException(error ?? "Message not sent.");
        await publisher.PublishAsync(tripId, delivery);
        return delivery.Message;
    }

    public Task Typing(Guid tripId) =>
        Context.Items.TryGetValue(tripId, out var isDriver)
            ? Clients.OthersInGroup(Group(tripId)).SendAsync("typing", tripId, isDriver)
            : Task.CompletedTask;

    public Task Seen(Guid tripId, int lastMessageId) =>
        Context.Items.TryGetValue(tripId, out var isDriver)
            ? Clients.OthersInGroup(Group(tripId)).SendAsync("seen", tripId, isDriver, lastMessageId)
            : Task.CompletedTask;

    private int MemberId() =>
        int.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id : throw new HubException("Sign in to chat.");
}
