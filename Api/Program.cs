using System.Text.Json.Serialization;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.SignalR;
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

// Đăng ký dịch vụ SignalR
builder.Services.AddSignalR();

var app = builder.Build();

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

// Tạo bưu gửi mới qua gRPC và phát thông báo real-time
app.MapPost("/shipments", async (
    CreateShipmentRequest request,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    IHubContext<ShipmentHub> hubContext,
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

    await hubContext.Clients.All.SendAsync(
        "SystemAlert",
        $"[Hệ thống] Bưu gửi mới {createdShipment.TrackingCode} ({createdShipment.Sender} -> {createdShipment.Receiver}) vừa được tạo.",
        httpContext.RequestAborted);

    return Results.Created($"/shipments/{createdShipment.TrackingCode}", createdShipment);
});

// Cập nhật vị trí/trạng thái qua gRPC và phát thông báo nhóm SignalR
app.MapPost("/shipments/{trackingCode}/events", async (
    string trackingCode,
    AddShipmentEventRequest request,
    GrpcShipment.ShipmentGrpc.ShipmentGrpcClient grpcClient,
    IHubContext<ShipmentHub> hubContext,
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

    await hubContext.Clients.Group(code).SendAsync(
        "GroupAlert",
        $"[Hành trình {code}] Trạng thái: {createdEvent.Status} | Vị trí: {createdEvent.Location} | Lúc: {createdEvent.Timestamp:HH:mm:ss dd/MM}",
        httpContext.RequestAborted);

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

// Ánh xạ endpoint cho SignalR Hub
app.MapHub<ShipmentHub>("/hubs/shipment");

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

// --- Lớp Hub quản lý kết nối SignalR ---
public class ShipmentHub : Hub
{
    private string ShortId => Context.ConnectionId.Length > 8 ? Context.ConnectionId[..8] : Context.ConnectionId;

    // Chạy khi có một máy khách kết nối vào
    public override async Task OnConnectedAsync()
    {
        await Clients.All.SendAsync("SystemAlert", $"[Hệ thống] Một client vừa kết nối: {ShortId}");
        await base.OnConnectedAsync();
    }

    // Chạy khi một máy khách ngắt kết nối
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await Clients.All.SendAsync("SystemAlert", $"[Hệ thống] Client {ShortId} đã ngắt kết nối.");
        await base.OnDisconnectedAsync(exception);
    }

    // Cho phép máy khách đăng ký theo dõi 1 mã bưu gửi cụ thể (Group)
    public async Task JoinTrackingGroup(string trackingCode)
    {
        var code = trackingCode.Trim().ToUpperInvariant();
        await Groups.AddToGroupAsync(Context.ConnectionId, code);
        await Clients.Caller.SendAsync("SystemAlert", $"[Thông báo] Bạn đã đăng ký theo dõi bưu gửi: {code}");
        await Clients.Group(code).SendAsync("GroupAlert", $"[Nhóm {code}] Client {ShortId} vừa tham gia theo dõi.");
    }

    // Gửi thông báo tới riêng các client đang theo dõi mã bưu gửi
    public async Task SendToTrackingGroup(string trackingCode, string message)
    {
        var code = trackingCode.Trim().ToUpperInvariant();
        await Clients.Group(code).SendAsync("GroupAlert", $"[Nhóm {code}] {message}");
    }
}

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
