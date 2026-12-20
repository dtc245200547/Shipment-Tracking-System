using Microsoft.AspNetCore.SignalR;

namespace Notification.Service.Hubs;

public sealed class ShipmentHub : Hub
{
    private string ShortId => Context.ConnectionId.Length > 8 ? Context.ConnectionId[..8] : Context.ConnectionId;

    public override async Task OnConnectedAsync()
    {
        await Clients.All.SendAsync("SystemAlert", $"[Hệ thống] Một client vừa kết nối: {ShortId}");
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await Clients.All.SendAsync("SystemAlert", $"[Hệ thống] Client {ShortId} đã ngắt kết nối.");
        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinTrackingGroup(string trackingCode)
    {
        var code = trackingCode.Trim().ToUpperInvariant();
        await Groups.AddToGroupAsync(Context.ConnectionId, code);
        await Clients.Caller.SendAsync("SystemAlert", $"[Thông báo] Bạn đã đăng ký theo dõi bưu gửi: {code}");
        await Clients.Group(code).SendAsync("GroupAlert", $"[Nhóm {code}] Client {ShortId} vừa tham gia theo dõi.");
    }

    public async Task SendToTrackingGroup(string trackingCode, string message)
    {
        var code = trackingCode.Trim().ToUpperInvariant();
        await Clients.Group(code).SendAsync("GroupAlert", $"[Nhóm {code}] {message}");
    }
}
