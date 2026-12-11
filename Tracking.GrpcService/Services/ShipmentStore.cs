namespace Tracking.GrpcService.Services;

/// <summary>
/// Thread-safe in-memory store for shipments and their tracking events.
/// </summary>
public sealed class ShipmentStore
{
    private readonly object _syncLock = new();
    private int _sequence = 3;
    private readonly List<ShipmentRecord> _shipments;
    private readonly List<ShipmentEventRecord> _events;

    public ShipmentStore()
    {
        var now = DateTimeOffset.UtcNow;

        _shipments =
        [
            new("BG001", "Nguyen Van A", "Tran Thi B", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-3)),
            new("BG002", "Le Van C", "Pham Thi D", "Kho trung chuyen Da Nang", ShipmentStatus.InTransit, now.AddHours(-2)),
            new("BG003", "Hoang Van E", "Vo Thi F", "Buu cuc Quan 1, TP.HCM", ShipmentStatus.Delivered, now.AddHours(-1))
        ];

        _events =
        [
            new("BG001", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-3), "Tiep nhan buu gui"),
            new("BG002", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-5), "Tiep nhan buu gui"),
            new("BG002", "Kho trung chuyen Da Nang", ShipmentStatus.InTransit, now.AddHours(-2), "Dang van chuyen tuyen Bac - Nam"),
            new("BG003", "Buu cuc Quan 3, TP.HCM", ShipmentStatus.Created, now.AddHours(-4), "Tiep nhan buu gui"),
            new("BG003", "Kho trung chuyen TP.HCM", ShipmentStatus.AtHub, now.AddHours(-2), "Da den kho phan loai"),
            new("BG003", "Buu cuc Quan 1, TP.HCM", ShipmentStatus.Delivered, now.AddHours(-1), "Giao hang thanh cong")
        ];
    }

    public static string NormalizeCode(string trackingCode) => trackingCode.Trim().ToUpperInvariant();

    public ShipmentRecord CreateShipment(string sender, string receiver, string location, string? note)
    {
        lock (_syncLock)
        {
            var code = $"BG{++_sequence:D3}";
            var timestamp = DateTimeOffset.UtcNow;
            var trimmedLocation = location.Trim();

            var created = new ShipmentRecord(
                code,
                sender.Trim(),
                receiver.Trim(),
                trimmedLocation,
                ShipmentStatus.Created,
                timestamp);

            _shipments.Add(created);
            _events.Add(new ShipmentEventRecord(
                code,
                trimmedLocation,
                ShipmentStatus.Created,
                timestamp,
                string.IsNullOrWhiteSpace(note) ? "Tạo bưu gửi mới" : note.Trim()));

            return created;
        }
    }

    public ShipmentEventRecord? AddEvent(string trackingCode, string location, ShipmentStatus status, string? note)
    {
        var code = NormalizeCode(trackingCode);
        lock (_syncLock)
        {
            var index = _shipments.FindIndex(s => s.TrackingCode == code);
            if (index < 0)
            {
                return null;
            }

            var timestamp = DateTimeOffset.UtcNow;
            var trimmedLocation = location.Trim();
            var trimmedNote = string.IsNullOrWhiteSpace(note) ? string.Empty : note.Trim();

            _shipments[index] = _shipments[index] with
            {
                CurrentLocation = trimmedLocation,
                Status = status,
                UpdatedAt = timestamp
            };

            var createdEvent = new ShipmentEventRecord(code, trimmedLocation, status, timestamp, trimmedNote);
            _events.Add(createdEvent);
            return createdEvent;
        }
    }

    public ShipmentRecord? GetByCode(string trackingCode)
    {
        var code = NormalizeCode(trackingCode);
        lock (_syncLock)
        {
            return _shipments.FirstOrDefault(s => s.TrackingCode == code);
        }
    }

    public IReadOnlyList<ShipmentRecord> GetAll(string? keyword)
    {
        lock (_syncLock)
        {
            if (string.IsNullOrWhiteSpace(keyword))
            {
                return _shipments.ToList();
            }

            var term = keyword.Trim();
            return _shipments
                .Where(s =>
                    s.TrackingCode.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.Sender.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.Receiver.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public IReadOnlyList<ShipmentEventRecord>? GetHistory(string trackingCode)
    {
        var code = NormalizeCode(trackingCode);
        lock (_syncLock)
        {
            if (_shipments.All(s => s.TrackingCode != code))
            {
                return null;
            }

            return _events
                .Where(e => e.TrackingCode == code)
                .OrderBy(e => e.Timestamp)
                .ToList();
        }
    }
}

public sealed record ShipmentRecord(
    string TrackingCode,
    string Sender,
    string Receiver,
    string CurrentLocation,
    ShipmentStatus Status,
    DateTimeOffset UpdatedAt);

public sealed record ShipmentEventRecord(
    string TrackingCode,
    string Location,
    ShipmentStatus Status,
    DateTimeOffset Timestamp,
    string Note);
