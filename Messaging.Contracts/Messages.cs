namespace Messaging.Contracts;

public static class EventNames
{
    public const string Exchange = "shipment.events";
}

public static class RoutingKeys
{
    public const string ShipmentCreated = "shipment.created";
    public const string ShipmentStatusChanged = "shipment.status.changed";
    public const string AllShipmentsPattern = "shipment.#";
}

public static class QueueNames
{
    public const string NotificationQueue = "shipment.notifications";
}

public sealed record ShipmentNotificationEvent(
    string EventId,
    string EventType,
    string Version,
    string TrackingCode,
    string? Sender,
    string? Receiver,
    string Location,
    string Status,
    string? Note,
    DateTimeOffset OccurredAt);
