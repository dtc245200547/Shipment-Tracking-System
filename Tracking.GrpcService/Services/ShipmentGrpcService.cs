using Grpc.Core;

namespace Tracking.GrpcService.Services;

/// <summary>
/// gRPC service implementing core shipment tracking RPCs.
/// </summary>
public sealed class ShipmentGrpcService : ShipmentGrpc.ShipmentGrpcBase
{
    private readonly ShipmentStore _store;

    public ShipmentGrpcService(ShipmentStore store)
    {
        _store = store;
    }

    public override Task<ShipmentReply> CreateShipment(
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

        var created = _store.CreateShipment(request.Sender, request.Receiver, request.Location, request.Note);
        return Task.FromResult(ToReply(created));
    }

    public override Task<ShipmentEventReply> AddShipmentEvent(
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

        var createdEvent = _store.AddEvent(request.TrackingCode, request.Location, request.Status, request.Note);
        if (createdEvent is null)
        {
            var code = ShipmentStore.NormalizeCode(request.TrackingCode);
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        return Task.FromResult(ToEventReply(createdEvent));
    }

    public override Task<ShipmentReply> GetShipmentByCode(
        GetShipmentByCodeRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.TrackingCode))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã bưu gửi không được để trống."));
        }

        var shipment = _store.GetByCode(request.TrackingCode);
        if (shipment is null)
        {
            var code = ShipmentStore.NormalizeCode(request.TrackingCode);
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        return Task.FromResult(ToReply(shipment));
    }

    public override Task<ShipmentHistoryReply> GetShipmentHistory(
        GetShipmentHistoryRequest request,
        ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.TrackingCode))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã bưu gửi không được để trống."));
        }

        var code = ShipmentStore.NormalizeCode(request.TrackingCode);
        var history = _store.GetHistory(code);
        if (history is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Không tìm thấy bưu gửi với mã {code}."));
        }

        var reply = new ShipmentHistoryReply { TrackingCode = code };
        reply.Events.AddRange(history.Select(ToEventReply));
        return Task.FromResult(reply);
    }

    public override Task<GetAllShipmentsReply> GetAllShipments(
        GetAllShipmentsRequest request,
        ServerCallContext context)
    {
        var shipments = _store.GetAll(request.Keyword);
        var reply = new GetAllShipmentsReply();
        reply.Shipments.AddRange(shipments.Select(ToReply));
        return Task.FromResult(reply);
    }

    private static ShipmentReply ToReply(ShipmentRecord shipment) => new()
    {
        TrackingCode = shipment.TrackingCode,
        Sender = shipment.Sender,
        Receiver = shipment.Receiver,
        CurrentLocation = shipment.CurrentLocation,
        Status = shipment.Status,
        UpdatedAt = shipment.UpdatedAt.ToString("O")
    };

    private static ShipmentEventReply ToEventReply(ShipmentEventRecord ev) => new()
    {
        TrackingCode = ev.TrackingCode,
        Location = ev.Location,
        Status = ev.Status,
        Timestamp = ev.Timestamp.ToString("O"),
        Note = ev.Note
    };
}
