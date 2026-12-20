namespace Messaging.Contracts;

public static class QueueNames
{
    public const string ShipmentEvents = "shipment.events.queue";
}

public static class ShipmentEventTypes
{
    public const string ShipmentCreated = "ShipmentCreated";
    public const string ShipmentStatusChanged = "ShipmentStatusChanged";
}

public sealed record ShipmentNotificationEvent(
    string EventId,
    string EventType,
    string TrackingCode,
    string? Sender,
    string? Receiver,
    string Location,
    string Status,
    string? Note,
    DateTimeOffset OccurredAt);
