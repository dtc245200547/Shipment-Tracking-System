using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Messaging.Contracts;
using Microsoft.AspNetCore.SignalR;
using Notification.Service.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Notification.Service.Services;

/// <summary>
/// Event-driven subscriber that binds a durable queue to the shipment topic exchange,
/// deduplicates events by EventId (idempotency), and bridges notifications to SignalR.
/// </summary>
public sealed class ShipmentEventConsumer : BackgroundService
{
    private readonly ConnectionFactory _factory;
    private readonly string _bindingPattern;
    private readonly IHubContext<ShipmentHub> _hubContext;
    private readonly ILogger<ShipmentEventConsumer> _logger;
    private readonly ConcurrentDictionary<string, byte> _processedEventIds = new(StringComparer.Ordinal);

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

        _bindingPattern = string.IsNullOrWhiteSpace(section["BindingPattern"])
            ? RoutingKeys.AllShipmentsPattern
            : section["BindingPattern"]!.Trim();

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

                // Khai báo topic exchange dùng chung (idempotent)
                await channel.ExchangeDeclareAsync(
                    exchange: EventNames.Exchange,
                    type: ExchangeType.Topic,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                // Khai báo durable queue riêng cho Notification.Service
                await channel.QueueDeclareAsync(
                    queue: QueueNames.NotificationQueue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                // Bind queue vào topic exchange theo routing pattern (mặc định shipment.#)
                await channel.QueueBindAsync(
                    queue: QueueNames.NotificationQueue,
                    exchange: EventNames.Exchange,
                    routingKey: _bindingPattern,
                    arguments: null,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, eventArgs) =>
                {
                    await HandleMessageAsync(channel, eventArgs, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: QueueNames.NotificationQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "Notification.Service đang lắng nghe exchange={Exchange}, pattern={Pattern}, queue={Queue}.",
                    EventNames.Exchange,
                    _bindingPattern,
                    QueueNames.NotificationQueue);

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

        if (notificationEvent is null ||
            string.IsNullOrWhiteSpace(notificationEvent.EventId) ||
            string.IsNullOrWhiteSpace(notificationEvent.TrackingCode))
        {
            _logger.LogWarning(
                "Thông điệp thiếu EventId hoặc TrackingCode (DeliveryTag={DeliveryTag}). Từ chối thông điệp không requeue.",
                eventArgs.DeliveryTag);
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
            return;
        }

        // Idempotency: bỏ qua nếu EventId đã được xử lý trước đó
        if (!_processedEventIds.TryAdd(notificationEvent.EventId, 0))
        {
            _logger.LogInformation(
                "Bỏ qua sự kiện trùng lặp EventId={EventId} (EventType={EventType}).",
                notificationEvent.EventId,
                notificationEvent.EventType);
            await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            return;
        }

        try
        {
            var code = notificationEvent.TrackingCode.Trim().ToUpperInvariant();

            if (notificationEvent.EventType == RoutingKeys.ShipmentCreated)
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
                "Đã xử lý và ACK sự kiện {EventType} v{Version} ({EventId}) cho bưu gửi {TrackingCode}.",
                notificationEvent.EventType,
                notificationEvent.Version,
                notificationEvent.EventId,
                code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _processedEventIds.TryRemove(notificationEvent.EventId, out _);
            _logger.LogError(
                ex,
                "Lỗi khi đẩy thông báo SignalR cho sự kiện {EventId}. Thực hiện NACK với requeue=true.",
                notificationEvent.EventId);
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: true, cancellationToken: stoppingToken);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Notification.Service đang dừng an toàn (PID={Pid}). Tổng số sự kiện đã xử lý: {ProcessedCount}.",
            Environment.ProcessId,
            _processedEventIds.Count);

        await base.StopAsync(cancellationToken);
    }
}
