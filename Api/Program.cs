using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

// Cấu hình JSON trả enum dạng chuỗi (Created, InTransit, ...)
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

// Đăng ký dịch vụ SignalR
builder.Services.AddSignalR();

var app = builder.Build();

var syncLock = new object();
var sequence = 3;
var now = DateTimeOffset.UtcNow;

var shipments = new List<Shipment>
{
    new("BG001", "Nguyen Van A", "Tran Thi B", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-3)),
    new("BG002", "Le Van C", "Pham Thi D", "Kho trung chuyen Da Nang", ShipmentStatus.InTransit, now.AddHours(-2)),
    new("BG003", "Hoang Van E", "Vo Thi F", "Buu cuc Quan 1, TP.HCM", ShipmentStatus.Delivered, now.AddHours(-1))
};

var shipmentEvents = new List<ShipmentEvent>
{
    new("BG001", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-3), "Tiep nhan buu gui"),
    new("BG002", "Buu cuc Ha Noi", ShipmentStatus.Created, now.AddHours(-5), "Tiep nhan buu gui"),
    new("BG002", "Kho trung chuyen Da Nang", ShipmentStatus.InTransit, now.AddHours(-2), "Dang van chuyen tuyen Bac - Nam"),
    new("BG003", "Buu cuc Quan 3, TP.HCM", ShipmentStatus.Created, now.AddHours(-4), "Tiep nhan buu gui"),
    new("BG003", "Kho trung chuyen TP.HCM", ShipmentStatus.AtHub, now.AddHours(-2), "Da den kho phan loai"),
    new("BG003", "Buu cuc Quan 1, TP.HCM", ShipmentStatus.Delivered, now.AddHours(-1), "Giao hang thanh cong")
};

app.MapGet("/", () => Results.Ok(new { service = "Shipment Tracking API", status = "Running" }));

// Tra cứu danh sách bưu gửi (hỗ trợ lọc theo keyword)
app.MapGet("/shipments", (string? keyword) =>
{
    lock (syncLock)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return Results.Ok(shipments.ToList());
        }

        var term = keyword.Trim();
        var filtered = shipments
            .Where(s =>
                s.TrackingCode.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.Sender.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.Receiver.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return Results.Ok(filtered);
    }
});

// Tra cứu trạng thái hiện tại theo mã bưu gửi
app.MapGet("/shipments/{trackingCode}", (string trackingCode) =>
{
    var code = NormalizeCode(trackingCode);
    lock (syncLock)
    {
        var shipment = shipments.FirstOrDefault(s => s.TrackingCode == code);
        if (shipment is null)
        {
            return Results.NotFound(new ApiError("SHIPMENT_NOT_FOUND", $"Không tìm thấy bưu gửi với mã {code}."));
        }

        return Results.Ok(shipment);
    }
});

// Tạo bưu gửi mới và sinh mã theo dõi
app.MapPost("/shipments", async (CreateShipmentRequest request, IHubContext<ShipmentHub> hubContext) =>
{
    if (string.IsNullOrWhiteSpace(request.Sender) ||
        string.IsNullOrWhiteSpace(request.Receiver) ||
        string.IsNullOrWhiteSpace(request.Location))
    {
        return Results.BadRequest(new ApiError("INVALID_SHIPMENT", "Người gửi, người nhận và vị trí ban đầu không được để trống."));
    }

    Shipment createdShipment;
    lock (syncLock)
    {
        var code = $"BG{++sequence:D3}";
        var timestamp = DateTimeOffset.UtcNow;
        var location = request.Location.Trim();

        createdShipment = new Shipment(
            code,
            request.Sender.Trim(),
            request.Receiver.Trim(),
            location,
            ShipmentStatus.Created,
            timestamp);

        shipments.Add(createdShipment);
        shipmentEvents.Add(new ShipmentEvent(
            code,
            location,
            ShipmentStatus.Created,
            timestamp,
            string.IsNullOrWhiteSpace(request.Note) ? "Tạo bưu gửi mới" : request.Note.Trim()));
    }

    await hubContext.Clients.All.SendAsync(
        "SystemAlert",
        $"[Hệ thống] Bưu gửi mới {createdShipment.TrackingCode} ({createdShipment.Sender} -> {createdShipment.Receiver}) vừa được tạo.");

    return Results.Created($"/shipments/{createdShipment.TrackingCode}", createdShipment);
});

// Cập nhật vị trí hoặc trạng thái tại từng điểm xử lý
app.MapPost("/shipments/{trackingCode}/events", async (
    string trackingCode,
    AddShipmentEventRequest request,
    IHubContext<ShipmentHub> hubContext) =>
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
    lock (syncLock)
    {
        var index = shipments.FindIndex(s => s.TrackingCode == code);
        if (index < 0)
        {
            return Results.NotFound(new ApiError("SHIPMENT_NOT_FOUND", $"Không tìm thấy bưu gửi với mã {code}."));
        }

        var timestamp = DateTimeOffset.UtcNow;
        var location = request.Location.Trim();
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();

        shipments[index] = shipments[index] with
        {
            CurrentLocation = location,
            Status = newStatus,
            UpdatedAt = timestamp
        };

        createdEvent = new ShipmentEvent(code, location, newStatus, timestamp, note);
        shipmentEvents.Add(createdEvent);
    }

    await hubContext.Clients.Group(code).SendAsync(
        "GroupAlert",
        $"[Hành trình {code}] Trạng thái: {createdEvent.Status} | Vị trí: {createdEvent.Location} | Lúc: {createdEvent.Timestamp:HH:mm:ss dd/MM}");

    return Results.Created($"/shipments/{code}/history", createdEvent);
});

// Tra cứu toàn bộ lịch sử hành trình của bưu gửi
app.MapGet("/shipments/{trackingCode}/history", (string trackingCode) =>
{
    var code = NormalizeCode(trackingCode);
    lock (syncLock)
    {
        if (shipments.All(s => s.TrackingCode != code))
        {
            return Results.NotFound(new ApiError("SHIPMENT_NOT_FOUND", $"Không tìm thấy bưu gửi với mã {code}."));
        }

        var history = shipmentEvents
            .Where(e => e.TrackingCode == code)
            .OrderBy(e => e.Timestamp)
            .ToList();

        return Results.Ok(history);
    }
});

// Ánh xạ endpoint cho SignalR Hub
app.MapHub<ShipmentHub>("/hubs/shipment");

app.Run();

static string NormalizeCode(string trackingCode) => trackingCode.Trim().ToUpperInvariant();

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
