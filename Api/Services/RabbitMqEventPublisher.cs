using System.Text;
using System.Text.Json;
using Messaging.Contracts;
using RabbitMQ.Client;

namespace Api.Services;

/// <summary>
/// Singleton RabbitMQ publisher that reuses a single IConnection and publishes durable JSON events.
/// </summary>
public sealed class RabbitMqEventPublisher : IAsyncDisposable
{
    private readonly ConnectionFactory _factory;
    private readonly ILogger<RabbitMqEventPublisher> _logger;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private IConnection? _connection;

    public RabbitMqEventPublisher(IConfiguration configuration, ILogger<RabbitMqEventPublisher> logger)
    {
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

    public async Task PublishAsync(ShipmentNotificationEvent notificationEvent, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await GetOrCreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

            await channel.QueueDeclareAsync(
                queue: QueueNames.ShipmentEvents,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: cancellationToken);

            var json = JsonSerializer.Serialize(notificationEvent);
            var body = Encoding.UTF8.GetBytes(json);

            var properties = new BasicProperties
            {
                ContentType = "application/json",
                MessageId = notificationEvent.EventId,
                Persistent = true
            };

            await channel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: QueueNames.ShipmentEvents,
                mandatory: false,
                basicProperties: properties,
                body: body,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Đã publish sự kiện {EventType} ({EventId}) cho bưu gửi {TrackingCode} vào hàng đợi {Queue}.",
                notificationEvent.EventType,
                notificationEvent.EventId,
                notificationEvent.TrackingCode,
                QueueNames.ShipmentEvents);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Không thể publish sự kiện {EventType} cho bưu gửi {TrackingCode} tới RabbitMQ ({Host}:{Port}).",
                notificationEvent.EventType,
                notificationEvent.TrackingCode,
                _factory.HostName,
                _factory.Port);
        }
    }

    private async Task<IConnection> GetOrCreateConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
            }

            _connection = await _factory.CreateConnectionAsync(cancellationToken);
            return _connection;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _connectionLock.Dispose();
    }
}
