using System.Text;
using System.Text.Json;
using Messaging.Contracts;
using Microsoft.AspNetCore.SignalR;
using Notification.Service.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Notification.Service.Services;

/// <summary>
/// Background consumer that reads shipment events from RabbitMQ with manual ack/nack
/// and pushes real-time notifications to connected SignalR clients.
/// </summary>
public sealed class ShipmentEventConsumer : BackgroundService
{
    private readonly ConnectionFactory _factory;
    private readonly IHubContext<ShipmentHub> _hubContext;
    private readonly ILogger<ShipmentEventConsumer> _logger;

    public ShipmentEventConsumer(
        IConfiguration configuration,
        IHubContext<ShipmentHub> hubContext,
        ILogger<ShipmentEventConsumer> logger)
    {
        _hubContext = hubContext;
        _logger = logger;

        var section = configuration.GetSection("RabbitMQ");
        var hostName = section["HostName"];
        if (string.IsNullOrWhiteSpace(hostName))
        {
            throw new InvalidOperationException("Chưa cấu hình RabbitMQ:HostName.");
        }

        _factory = new ConnectionFactory
        {
            HostName = hostName,
            Port = int.TryParse(section["Port"], out var port) ? port : 5672,
            UserName = string.IsNullOrWhiteSpace(section["UserName"]) ? "guest" : section["UserName"]!,
            Password = string.IsNullOrWhiteSpace(section["Password"]) ? "guest" : section["Password"]!,
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await channel.QueueDeclareAsync(
                    queue: QueueNames.ShipmentEvents,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, eventArgs) =>
                {
                    await HandleMessageAsync(channel, eventArgs, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: QueueNames.ShipmentEvents,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "Notification.Service đã kết nối RabbitMQ ({Host}:{Port}) và đang lắng nghe hàng đợi {Queue}.",
                    _factory.HostName,
                    _factory.Port,
                    QueueNames.ShipmentEvents);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Chưa kết nối được RabbitMQ ({Host}:{Port}). Thử lại sau 5 giây...",
                    _factory.HostName,
                    _factory.Port);

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleMessageAsync(
        IChannel channel,
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        ShipmentNotificationEvent? notificationEvent;
        try
        {
            var json = Encoding.UTF8.GetString(eventArgs.Body.Span);
            notificationEvent = JsonSerializer.Deserialize<ShipmentNotificationEvent>(json);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Payload JSON không hợp lệ (DeliveryTag={DeliveryTag}). Từ chối thông điệp không requeue.",
                eventArgs.DeliveryTag);
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
            return;
        }

        if (notificationEvent is null || string.IsNullOrWhiteSpace(notificationEvent.TrackingCode))
        {
            _logger.LogWarning(
                "Thông điệp thiếu TrackingCode (DeliveryTag={DeliveryTag}). Từ chối thông điệp không requeue.",
                eventArgs.DeliveryTag);
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
            return;
        }

        try
        {
            var code = notificationEvent.TrackingCode.Trim().ToUpperInvariant();

            if (notificationEvent.EventType == ShipmentEventTypes.ShipmentCreated)
            {
                await _hubContext.Clients.All.SendAsync(
                    "SystemAlert",
                    $"[Hệ thống] Bưu gửi mới {code} ({notificationEvent.Sender} -> {notificationEvent.Receiver}) vừa được tạo.",
                    stoppingToken);
            }
            else
            {
                await _hubContext.Clients.Group(code).SendAsync(
                    "GroupAlert",
                    $"[Hành trình {code}] Trạng thái: {notificationEvent.Status} | Vị trí: {notificationEvent.Location} | Lúc: {notificationEvent.OccurredAt:HH:mm:ss dd/MM}",
                    stoppingToken);
            }

            await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);

            _logger.LogInformation(
                "Đã xử lý và ACK sự kiện {EventType} ({EventId}) cho bưu gửi {TrackingCode}.",
                notificationEvent.EventType,
                notificationEvent.EventId,
                code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "Lỗi khi đẩy thông báo SignalR cho sự kiện {EventId}. Thực hiện NACK với requeue=true.",
                notificationEvent.EventId);
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: true, cancellationToken: stoppingToken);
        }
    }
}
