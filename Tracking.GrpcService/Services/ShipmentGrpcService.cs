using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Tracking.GrpcService.Data;

namespace Tracking.GrpcService.Services;

/// <summary>
/// gRPC service implementing core shipment tracking RPCs backed by SQLite via EF Core.
/// </summary>
public sealed class ShipmentGrpcService : ShipmentGrpc.ShipmentGrpcBase
{
    private static readonly SemaphoreSlim CreateLock = new(1, 1);
    private readonly TrackingDbContext _db;
    private readonly ILogger<ShipmentGrpcService> _logger;

    public ShipmentGrpcService(TrackingDbContext db, ILogger<ShipmentGrpcService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public override async Task<ShipmentReply> CreateShipment(
        CreateShipmentRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.Sender) ||
            string.IsNullOrWhiteSpace(request.Receiver) ||
            string.IsNullOrWhiteSpace(request.Location))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Người gửi, người nhận và vị trí ban đầu không được để trống."));
        }

        var ct = context.CancellationToken;
        ShipmentEntity entity;

        await CreateLock.WaitAsync(ct);
        try
        {
            var nextNumber = (await _db.Shipments.MaxAsync(s => (int?)s.Id, ct) ?? 0) + 1;
            var code = $"BG{nextNumber:D3}";
            var timestamp = DateTimeOffset.UtcNow;
            var trimmedLocation = request.Location.Trim();

            entity = new ShipmentEntity
            {
                TrackingCode = code,
                Sender = request.Sender.Trim(),
                Receiver = request.Receiver.Trim(),
                CurrentLocation = trimmedLocation,
                Status = ShipmentStatus.Created,
                UpdatedAt = timestamp
            };

            _db.Shipments.Add(entity);
            _db.ShipmentEvents.Add(new ShipmentEventEntity
            {
                TrackingCode = code,
                Location = trimmedLocation,
                Status = ShipmentStatus.Created,
                Timestamp = timestamp,
                Note = string.IsNullOrWhiteSpace(request.Note) ? "Tạo bưu gửi mới" : request.Note.Trim()
            });

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            CreateLock.Release();
        }

        _logger.LogInformation(
            "gRPC CreateShipment: {TrackingCode} ({Sender} -> {Receiver}) tại {Location}.",
            entity.TrackingCode,
            entity.Sender,
            entity.Receiver,
            entity.CurrentLocation);

        return ToReply(entity);
    }

    public override async Task<ShipmentEventReply> AddShipmentEvent(
        AddShipmentEventRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.TrackingCode))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã bưu gửi không được để trống."));
        }

        if (string.IsNullOrWhiteSpace(request.Location))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Vị trí xử lý không được để trống."));
        }

        if (!Enum.IsDefined(request.Status))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Trạng thái không hợp lệ. Chỉ chấp nhận: Created, InTransit, AtHub, Delivered, Failed."));
        }

        var ct = context.CancellationToken;
        var code = NormalizeCode(request.TrackingCode);
        var shipment = await _db.Shipments.FirstOrDefaultAsync(s => s.TrackingCode == code, ct);
        if (shipment is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        var timestamp = DateTimeOffset.UtcNow;
        var trimmedLocation = request.Location.Trim();
        var trimmedNote = string.IsNullOrWhiteSpace(request.Note) ? string.Empty : request.Note.Trim();

        shipment.CurrentLocation = trimmedLocation;
        shipment.Status = request.Status;
        shipment.UpdatedAt = timestamp;

        var ev = new ShipmentEventEntity
        {
            TrackingCode = code,
            Location = trimmedLocation,
            Status = request.Status,
            Timestamp = timestamp,
            Note = trimmedNote
        };

        _db.ShipmentEvents.Add(ev);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "gRPC AddShipmentEvent: {TrackingCode} -> {Status} tại {Location}.",
            code,
            ev.Status,
            ev.Location);

        return ToEventReply(ev);
    }

    public override async Task<ShipmentReply> GetShipmentByCode(
        GetShipmentByCodeRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.TrackingCode))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã bưu gửi không được để trống."));
        }

        var code = NormalizeCode(request.TrackingCode);
        var shipment = await _db.Shipments
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.TrackingCode == code, context.CancellationToken);

        if (shipment is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        return ToReply(shipment);
    }

    public override async Task<ShipmentHistoryReply> GetShipmentHistory(
        GetShipmentHistoryRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.TrackingCode))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã bưu gửi không được để trống."));
        }

        var ct = context.CancellationToken;
        var code = NormalizeCode(request.TrackingCode);
        var exists = await _db.Shipments.AsNoTracking().AnyAsync(s => s.TrackingCode == code, ct);
        if (!exists)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        var events = await _db.ShipmentEvents
            .AsNoTracking()
            .Where(e => e.TrackingCode == code)
            .OrderBy(e => e.Id)
            .ToListAsync(ct);

        var reply = new ShipmentHistoryReply { TrackingCode = code };
        reply.Events.AddRange(events.Select(ToEventReply));
        return reply;
    }

    public override async Task<GetAllShipmentsReply> GetAllShipments(
        GetAllShipmentsRequest request,
        ServerCallContext context)
    {
        var shipments = await _db.Shipments
            .AsNoTracking()
            .OrderBy(s => s.Id)
            .ToListAsync(context.CancellationToken);

        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var term = request.Keyword.Trim();
            shipments = shipments
                .Where(s =>
                    s.TrackingCode.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.Sender.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.Receiver.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var reply = new GetAllShipmentsReply();
        reply.Shipments.AddRange(shipments.Select(ToReply));
        return reply;
    }

    private static string NormalizeCode(string trackingCode) => trackingCode.Trim().ToUpperInvariant();

    private static ShipmentReply ToReply(ShipmentEntity shipment) => new()
    {
        TrackingCode = shipment.TrackingCode,
        Sender = shipment.Sender,
        Receiver = shipment.Receiver,
        CurrentLocation = shipment.CurrentLocation,
        Status = shipment.Status,
        UpdatedAt = shipment.UpdatedAt.ToString("O")
    };

    private static ShipmentEventReply ToEventReply(ShipmentEventEntity ev) => new()
    {
        TrackingCode = ev.TrackingCode,
        Location = ev.Location,
        Status = ev.Status,
        Timestamp = ev.Timestamp.ToString("O"),
        Note = ev.Note
    };
}
