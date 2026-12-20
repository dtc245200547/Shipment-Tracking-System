using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR.Client;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = Encoding.UTF8;

var baseUrl = args.Length > 0 ? args[0].TrimEnd('/') : "http://localhost:5055";
var roleArg = args.Length > 1 ? args[1].Trim().ToLowerInvariant() : null;
var codeArg = args.Length > 2 ? args[2].Trim().ToUpperInvariant() : null;
var notificationUrl = args.Length > 3
    ? args[3].TrimEnd('/')
    : (Environment.GetEnvironmentVariable("NOTIFICATION_URL")?.TrimEnd('/') ?? "http://localhost:5200");

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
jsonOptions.Converters.Add(new JsonStringEnumConverter());

var role = roleArg switch
{
    "1" or "operator" => "operator",
    "2" or "customer" => "customer",
    _ => PromptRole()
};

string? trackedCode = null;

Console.WriteLine($"--- KET NOI API: {baseUrl} | SIGNALR: {notificationUrl} ({role.ToUpperInvariant()}) ---");
await using var hubConnection = new HubConnectionBuilder()
    .WithUrl($"{notificationUrl}/hubs/shipment")
    .WithAutomaticReconnect()
    .Build();

hubConnection.On<string>("SystemAlert", message =>
{
    WriteColored(ConsoleColor.Green, $"\n[REAL-TIME ALERT] {message}");
});

hubConnection.On<string>("GroupAlert", message =>
{
    WriteColored(ConsoleColor.Cyan, $"\n[GROUP ALERT] {message}");
});

hubConnection.Reconnecting += error =>
{
    Console.WriteLine($"\n[SignalR] Đang thử kết nối lại... ({error?.Message})");
    return Task.CompletedTask;
};

hubConnection.Reconnected += async connectionId =>
{
    Console.WriteLine($"\n[SignalR] Đã kết nối lại (Id: {connectionId}).");
    if (!string.IsNullOrWhiteSpace(trackedCode))
    {
        await hubConnection.InvokeAsync("JoinTrackingGroup", trackedCode);
    }
};

hubConnection.Closed += error =>
{
    Console.WriteLine($"\n[SignalR] Kết nối đã đóng. {(error != null ? $"Lỗi: {error.Message}" : "")}");
    return Task.CompletedTask;
};

await hubConnection.StartAsync();
Console.WriteLine("Đã kết nối SignalR thành công!\n");

using var httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };

if (role == "operator")
{
    await RunOperatorLoopAsync(httpClient, jsonOptions);
}
else
{
    trackedCode = string.IsNullOrWhiteSpace(codeArg)
        ? PromptInput("Nhập mã bưu gửi cần theo dõi (mặc định BG002): ", "BG002").ToUpperInvariant()
        : codeArg;

    await hubConnection.InvokeAsync("JoinTrackingGroup", trackedCode);
    await RunCustomerLoopAsync(httpClient, hubConnection, jsonOptions, trackedCode, code => trackedCode = code);
}

static string PromptRole()
{
    Console.WriteLine("Chọn vai trò chạy Client:");
    Console.WriteLine("  1. Operator (Nhân viên tạo đơn & cập nhật hành trình)");
    Console.WriteLine("  2. Customer (Khách hàng tra cứu & nhận thông báo real-time)");
    Console.Write("Lựa chọn (1/2): ");
    var choice = Console.ReadLine()?.Trim();
    return choice == "1" ? "operator" : "customer";
}

static string PromptInput(string label, string? defaultValue = null)
{
    Console.Write(label);
    var value = Console.ReadLine()?.Trim();
    return string.IsNullOrWhiteSpace(value) ? (defaultValue ?? string.Empty) : value;
}

static void WriteColored(ConsoleColor color, string text)
{
    Console.ForegroundColor = color;
    Console.WriteLine(text);
    Console.ResetColor();
}

static async Task RunOperatorLoopAsync(HttpClient http, JsonSerializerOptions jsonOptions)
{
    while (true)
    {
        Console.WriteLine("\n=== MENU OPERATOR ===");
        Console.WriteLine("1. Xem danh sách bưu gửi");
        Console.WriteLine("2. Tạo bưu gửi mới");
        Console.WriteLine("3. Cập nhật vị trí / trạng thái hành trình");
        Console.WriteLine("4. Xem lịch sử hành trình theo mã");
        Console.WriteLine("0. Thoát");
        var choice = PromptInput("Chọn chức năng: ");

        switch (choice)
        {
            case "1":
                await PrintAllShipmentsAsync(http, jsonOptions);
                break;
            case "2":
                await CreateShipmentAsync(http, jsonOptions);
                break;
            case "3":
                await AddShipmentEventAsync(http, jsonOptions);
                break;
            case "4":
                var code = PromptInput("Nhập mã bưu gửi: ").ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(code))
                {
                    await PrintHistoryAsync(http, jsonOptions, code);
                }
                break;
            case "0":
                return;
            default:
                Console.WriteLine("Lựa chọn không hợp lệ.");
                break;
        }
    }
}

static async Task RunCustomerLoopAsync(
    HttpClient http,
    HubConnection hub,
    JsonSerializerOptions jsonOptions,
    string initialCode,
    Action<string> updateTrackedCode)
{
    var currentCode = initialCode;
    await PrintShipmentDetailAsync(http, jsonOptions, currentCode);
    await PrintHistoryAsync(http, jsonOptions, currentCode);

    while (true)
    {
        Console.WriteLine($"\n=== MENU CUSTOMER (Đang theo dõi: {currentCode}) ===");
        Console.WriteLine("1. Xem trạng thái hiện tại");
        Console.WriteLine("2. Xem toàn bộ lịch sử hành trình");
        Console.WriteLine("3. Đổi mã bưu gửi theo dõi");
        Console.WriteLine("0. Thoát");
        var choice = PromptInput("Chọn chức năng (hoặc giữ mở để nhận thông báo real-time): ");

        switch (choice)
        {
            case "1":
                await PrintShipmentDetailAsync(http, jsonOptions, currentCode);
                break;
            case "2":
                await PrintHistoryAsync(http, jsonOptions, currentCode);
                break;
            case "3":
                var nextCode = PromptInput("Nhập mã bưu gửi mới: ").ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(nextCode))
                {
                    currentCode = nextCode;
                    updateTrackedCode(currentCode);
                    await hub.InvokeAsync("JoinTrackingGroup", currentCode);
                    await PrintShipmentDetailAsync(http, jsonOptions, currentCode);
                }
                break;
            case "0":
                return;
            default:
                Console.WriteLine("Lựa chọn không hợp lệ.");
                break;
        }
    }
}

static async Task PrintAllShipmentsAsync(HttpClient http, JsonSerializerOptions jsonOptions)
{
    var shipments = await http.GetFromJsonAsync<List<Shipment>>("/shipments", jsonOptions);
    if (shipments is null || shipments.Count == 0)
    {
        Console.WriteLine("Chưa có bưu gửi nào.");
        return;
    }

    foreach (var s in shipments)
    {
        Console.WriteLine($"- {s.TrackingCode} | {s.Sender} -> {s.Receiver} | {s.Status} | Vị trí: {s.CurrentLocation} | {s.UpdatedAt.ToLocalTime():HH:mm:ss dd/MM}");
    }
}

static async Task CreateShipmentAsync(HttpClient http, JsonSerializerOptions jsonOptions)
{
    var sender = PromptInput("Người gửi: ");
    var receiver = PromptInput("Người nhận: ");
    var location = PromptInput("Vị trí tiếp nhận ban đầu: ");
    var note = PromptInput("Ghi chú (Enter để bỏ qua): ");

    var response = await http.PostAsJsonAsync(
        "/shipments",
        new CreateShipmentRequest(sender, receiver, location, string.IsNullOrWhiteSpace(note) ? null : note));

    if (response.IsSuccessStatusCode)
    {
        var created = await response.Content.ReadFromJsonAsync<Shipment>(jsonOptions);
        Console.WriteLine($"[Thành công] Đã tạo bưu gửi {created?.TrackingCode} ({created?.Status}).");
        return;
    }

    await PrintApiErrorAsync(response, jsonOptions);
}

static async Task AddShipmentEventAsync(HttpClient http, JsonSerializerOptions jsonOptions)
{
    var code = PromptInput("Mã bưu gửi: ").ToUpperInvariant();
    var location = PromptInput("Vị trí hiện tại: ");
    Console.WriteLine("Trạng thái hợp lệ: Created, InTransit, AtHub, Delivered, Failed");
    var status = PromptInput("Trạng thái mới: ");
    var note = PromptInput("Ghi chú (Enter để bỏ qua): ");

    var response = await http.PostAsJsonAsync(
        $"/shipments/{code}/events",
        new AddShipmentEventRequest(location, status, string.IsNullOrWhiteSpace(note) ? null : note));

    if (response.IsSuccessStatusCode)
    {
        var ev = await response.Content.ReadFromJsonAsync<ShipmentEvent>(jsonOptions);
        Console.WriteLine($"[Thành công] Đã cập nhật {ev?.TrackingCode} -> {ev?.Status} tại {ev?.Location}.");
        return;
    }

    await PrintApiErrorAsync(response, jsonOptions);
}

static async Task PrintShipmentDetailAsync(HttpClient http, JsonSerializerOptions jsonOptions, string trackingCode)
{
    var response = await http.GetAsync($"/shipments/{trackingCode}");
    if (!response.IsSuccessStatusCode)
    {
        await PrintApiErrorAsync(response, jsonOptions);
        return;
    }

    var s = await response.Content.ReadFromJsonAsync<Shipment>(jsonOptions);
    if (s is not null)
    {
        Console.WriteLine($"\n[Thông tin {s.TrackingCode}] {s.Sender} -> {s.Receiver} | Trạng thái: {s.Status} | Vị trí: {s.CurrentLocation} | Cập nhật: {s.UpdatedAt.ToLocalTime():HH:mm:ss dd/MM}");
    }
}

static async Task PrintHistoryAsync(HttpClient http, JsonSerializerOptions jsonOptions, string trackingCode)
{
    var response = await http.GetAsync($"/shipments/{trackingCode}/history");
    if (!response.IsSuccessStatusCode)
    {
        await PrintApiErrorAsync(response, jsonOptions);
        return;
    }

    var history = await response.Content.ReadFromJsonAsync<List<ShipmentEvent>>(jsonOptions);
    if (history is null || history.Count == 0)
    {
        Console.WriteLine($"Chưa có lịch sử cho {trackingCode}.");
        return;
    }

    Console.WriteLine($"\n--- Lịch sử hành trình {trackingCode} ---");
    foreach (var ev in history)
    {
        var noteText = string.IsNullOrWhiteSpace(ev.Note) ? "" : $" ({ev.Note})";
        Console.WriteLine($"  * {ev.Timestamp.ToLocalTime():HH:mm:ss dd/MM} | {ev.Status} | {ev.Location}{noteText}");
    }
}

static async Task PrintApiErrorAsync(HttpResponseMessage response, JsonSerializerOptions jsonOptions)
{
    try
    {
        var error = await response.Content.ReadFromJsonAsync<ApiError>(jsonOptions);
        Console.WriteLine($"[Lỗi {(int)response.StatusCode}] {error?.Code}: {error?.Message}");
    }
    catch
    {
        Console.WriteLine($"[Lỗi HTTP {(int)response.StatusCode}]");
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
