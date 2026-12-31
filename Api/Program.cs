using System.Text.Json.Serialization;
using Api.Services;
using Grpc.Core;
using Grpc.Net.Client;
using Messaging.Contracts;
using GrpcShipment = Tracking.GrpcService;

var builder = WebApplication.CreateBuilder(args);

// Cấu hình JSON trả enum dạng chuỗi (Created, InTransit, ...)
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

// Đọc địa chỉ Tracking.GrpcService từ cấu hình và đăng ký gRPC Client dạng Singleton
var trackingGrpcUrl = builder.Configuration["GrpcSettings:TrackingServiceUrl"];
if (string.IsNullOrWhiteSpace(trackingGrpcUrl))
{
    throw new InvalidOperationException("Chưa cấu hình GrpcSettings:TrackingServiceUrl trong appsettings.json.");
}

builder.Services.AddSingleton(_ => GrpcChannel.ForAddress(trackingGrpcUrl));
builder.Services.AddSingleton(sp =>
    new GrpcShipment.ShipmentGrpc.ShipmentGrpcClient(sp.GetRequiredService<GrpcChannel>()));

// Đăng ký RabbitMQ Publisher dạng Singleton và Health Check
builder.Services.AddSingleton<RabbitMqEventPublisher>();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new { service = "Shipment Tracking API", status = "Running" }));

// Tra cứu danh sách bưu gửi qua gRPC (hỗ trợ lọc theo keyword)
app.MapGet("/shipments", async (
    string? keyword,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    HttpContext httpContext) =>
{
    try
    {
        var reply = await grpcClient.GetAllShipmentsAsync(
            new GrpcShipment.GetAllShipmentsRequest { Keyword = keyword?.Trim() ?? string.Empty },
            CreateGrpcOptions(httpContext));

        var result = reply.Shipments.Select(ToShipmentDto).ToList();
        return Results.Ok(result);
    }
    catch (RpcException ex)
    {
        return MapRpcException(ex);
    }
});

// Tra cứu trạng thái hiện tại theo mã bưu gửi qua gRPC
app.MapGet("/shipments/{trackingCode}", async (
    string trackingCode,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    HttpContext httpContext) =>
{
    var code = NormalizeCode(trackingCode);
    try
    {
        var reply = await grpcClient.GetShipmentByCodeAsync(
            new GrpcShipment.GetShipmentByCodeRequest { TrackingCode = code },
            CreateGrpcOptions(httpContext));

        return Results.Ok(ToShipmentDto(reply));
    }
    catch (RpcException ex)
    {
        return MapRpcException(ex);
    }
});

// Tạo bưu gửi mới qua gRPC và publish sự kiện lên RabbitMQ
app.MapPost("/shipments", async (
    CreateShipmentRequest request,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    RabbitMqEventPublisher eventPublisher,
    HttpContext httpContext) =>
{
    if (string.IsNullOrWhiteSpace(request.Sender) ||
        string.IsNullOrWhiteSpace(request.Receiver) ||
        string.IsNullOrWhiteSpace(request.Location))
    {
        return Results.BadRequest(new ApiError("INVALID_SHIPMENT", "Người gửi, người nhận và vị trí ban đầu không được để trống."));
    }

    Shipment createdShipment;
    try
    {
        var reply = await grpcClient.CreateShipmentAsync(
            new GrpcShipment.CreateShipmentRequest
            {
                Sender = request.Sender.Trim(),
                Receiver = request.Receiver.Trim(),
                Location = request.Location.Trim(),
                Note = request.Note?.Trim() ?? string.Empty
            },
            CreateGrpcOptions(httpContext));

        createdShipment = ToShipmentDto(reply);
    }
    catch (RpcException ex)
    {
        return MapRpcException(ex);
    }

    var notificationEvent = new ShipmentNotificationEvent(
        EventId: $"EVT-{Guid.NewGuid():N}"[..16],
        EventType: RoutingKeys.ShipmentCreated,
        Version: "1.0",
        TrackingCode: createdShipment.TrackingCode,
        Sender: createdShipment.Sender,
        Receiver: createdShipment.Receiver,
        Location: createdShipment.CurrentLocation,
        Status: createdShipment.Status.ToString(),
        Note: string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
        OccurredAt: createdShipment.UpdatedAt);

    await eventPublisher.PublishAsync(RoutingKeys.ShipmentCreated, notificationEvent, httpContext.RequestAborted);

    return Results.Created($"/shipments/{createdShipment.TrackingCode}", createdShipment);
});

// Cập nhật vị trí/trạng thái qua gRPC và publish sự kiện lên RabbitMQ
app.MapPost("/shipments/{trackingCode}/events", async (
    string trackingCode,
    AddShipmentEventRequest request,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    RabbitMqEventPublisher eventPublisher,
    HttpContext httpContext) =>
{
    var code = NormalizeCode(trackingCode);

    if (string.IsNullOrWhiteSpace(request.Location))
    {
        return Results.BadRequest(new ApiError("INVALID_EVENT", "Vị trí xử lý không được để trống."));
    }

    if (!Enum.TryParse<ShipmentStatus>(request.Status?.Trim(), ignoreCase: true, out var newStatus) ||
        !Enum.IsDefined(newStatus))
    {
        var validStatuses = string.Join(", ", Enum.GetNames<ShipmentStatus>());
        return Results.BadRequest(new ApiError("INVALID_STATUS", $"Trạng thái không hợp lệ. Chỉ chấp nhận: {validStatuses}."));
    }

    ShipmentEvent createdEvent;
    try
    {
        var reply = await grpcClient.AddShipmentEventAsync(
            new GrpcShipment.AddShipmentEventRequest
            {
                TrackingCode = code,
                Location = request.Location.Trim(),
                Status = ToGrpcStatus(newStatus),
                Note = request.Note?.Trim() ?? string.Empty
            },
            CreateGrpcOptions(httpContext));

        createdEvent = ToShipmentEventDto(reply);
    }
    catch (RpcException ex)
    {
        return MapRpcException(ex);
    }

    var notificationEvent = new ShipmentNotificationEvent(
        EventId: $"EVT-{Guid.NewGuid():N}"[..16],
        EventType: RoutingKeys.ShipmentStatusChanged,
        Version: "1.0",
        TrackingCode: createdEvent.TrackingCode,
        Sender: null,
        Receiver: null,
        Location: createdEvent.Location,
        Status: createdEvent.Status.ToString(),
        Note: createdEvent.Note,
        OccurredAt: createdEvent.Timestamp);

    await eventPublisher.PublishAsync(RoutingKeys.ShipmentStatusChanged, notificationEvent, httpContext.RequestAborted);

    return Results.Created($"/shipments/{code}/history", createdEvent);
});

// Tra cứu toàn bộ lịch sử hành trình qua gRPC
app.MapGet("/shipments/{trackingCode}/history", async (
    string trackingCode,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    HttpContext httpContext) =>
{
    var code = NormalizeCode(trackingCode);
    try
    {
        var reply = await grpcClient.GetShipmentHistoryAsync(
            new GrpcShipment.GetShipmentHistoryRequest { TrackingCode = code },
            CreateGrpcOptions(httpContext));

        var history = reply.Events.Select(ToShipmentEventDto).ToList();
        return Results.Ok(history);
    }
    catch (RpcException ex)
    {
        return MapRpcException(ex);
    }
});

app.Run();

static string NormalizeCode(string trackingCode) => trackingCode.Trim().ToUpperInvariant();

static CallOptions CreateGrpcOptions(HttpContext httpContext) =>
    new(deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: httpContext.RequestAborted);

static IResult MapRpcException(RpcException ex) => ex.StatusCode switch
{
    StatusCode.InvalidArgument => Results.BadRequest(new ApiError("INVALID_REQUEST", ex.Status.Detail)),
    StatusCode.NotFound => Results.NotFound(new ApiError("SHIPMENT_NOT_FOUND", ex.Status.Detail)),
    StatusCode.Unavailable => Results.Json(
        new ApiError("GRPC_SERVICE_UNAVAILABLE", "Không thể kết nối tới Tracking.GrpcService."),
        statusCode: StatusCodes.Status503ServiceUnavailable),
    StatusCode.DeadlineExceeded => Results.Json(
        new ApiError("GRPC_TIMEOUT", "Quá thời gian chờ phản hồi từ Tracking.GrpcService."),
        statusCode: StatusCodes.Status504GatewayTimeout),
    StatusCode.Cancelled => Results.StatusCode(StatusCodes.Status499ClientClosedRequest),
    _ => Results.Json(
        new ApiError("GRPC_ERROR", ex.Status.Detail),
        statusCode: StatusCodes.Status502BadGateway)
};

static Shipment ToShipmentDto(GrpcShipment.ShipmentReply reply) => new(
    reply.TrackingCode,
    reply.Sender,
    reply.Receiver,
    reply.CurrentLocation,
    ToRestStatus(reply.Status),
    DateTimeOffset.Parse(reply.UpdatedAt));

static ShipmentEvent ToShipmentEventDto(GrpcShipment.ShipmentEventReply reply) => new(
    reply.TrackingCode,
    reply.Location,
    ToRestStatus(reply.Status),
    DateTimeOffset.Parse(reply.Timestamp),
    string.IsNullOrWhiteSpace(reply.Note) ? null : reply.Note);

static ShipmentStatus ToRestStatus(GrpcShipment.ShipmentStatus status) => status switch
{
    GrpcShipment.ShipmentStatus.Created => ShipmentStatus.Created,
    GrpcShipment.ShipmentStatus.InTransit => ShipmentStatus.InTransit,
    GrpcShipment.ShipmentStatus.AtHub => ShipmentStatus.AtHub,
    GrpcShipment.ShipmentStatus.Delivered => ShipmentStatus.Delivered,
    GrpcShipment.ShipmentStatus.Failed => ShipmentStatus.Failed,
    _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
};

static GrpcShipment.ShipmentStatus ToGrpcStatus(ShipmentStatus status) => status switch
{
    ShipmentStatus.Created => GrpcShipment.ShipmentStatus.Created,
    ShipmentStatus.InTransit => GrpcShipment.ShipmentStatus.InTransit,
    ShipmentStatus.AtHub => GrpcShipment.ShipmentStatus.AtHub,
    ShipmentStatus.Delivered => GrpcShipment.ShipmentStatus.Delivered,
    ShipmentStatus.Failed => GrpcShipment.ShipmentStatus.Failed,
    _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
};

// --- DTOs & Models ---
public enum ShipmentStatus
{
    Created,
    InTransit,
    AtHub,
    Delivered,
    Failed
}

public record Shipment(
    string TrackingCode,
    string Sender,
    string Receiver,
    string CurrentLocation,
    ShipmentStatus Status,
    DateTimeOffset UpdatedAt);

public record ShipmentEvent(
    string TrackingCode,
    string Location,
    ShipmentStatus Status,
    DateTimeOffset Timestamp,
    string? Note);

public record CreateShipmentRequest(string Sender, string Receiver, string Location, string? Note = null);
public record AddShipmentEventRequest(string Location, string Status, string? Note = null);
public record ApiError(string Code, string Message);
