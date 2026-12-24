# Đề tài 08 - Hệ thống theo dõi bưu gửi

## 1. Kiến trúc & Các Project
Hệ thống xây dựng trên **.NET 10** theo kiến trúc **Event-Driven Pub/Sub**, gồm 5 project trong `Shipment-Tracking-System.slnx`:

- **`Messaging.Contracts`** (`Class Library`): Chứa hợp đồng sự kiện dùng chung (`EventNames.Exchange = "shipment.events"`, `RoutingKeys`: `shipment.created`, `shipment.status.changed`, `shipment.#`, `QueueNames.NotificationQueue = "shipment.notifications"`, và `ShipmentNotificationEvent` có `EventId` + `Version`).
- **`Tracking.GrpcService`** (`ASP.NET Core gRPC Service`): Lưu trữ dữ liệu bưu gửi và lịch sử hành trình, cung cấp 5 unary RPC qua `ShipmentGrpc` (`Protos/shipment.proto`).
- **`Api`** (`ASP.NET Core Minimal API`): Tiếp nhận HTTP REST, gọi gRPC sang `Tracking.GrpcService` (deadline 5s, `CancellationToken`, xử lý `RpcException`), và publish sự kiện JSON lên **Topic Exchange** (`shipment.events`) kèm routing key (`shipment.created` / `shipment.status.changed`), `MessageId`, `Type`, `Persistent=true`.
- **`Notification.Service`** (`ASP.NET Core Web + SignalR`): Subscriber bind durable queue (`shipment.notifications`) vào topic exchange theo pattern `shipment.#`, khử trùng lặp bằng `EventId` (idempotency), xác nhận thủ công (`autoAck=false`, `BasicAckAsync`/`BasicNackAsync`), và làm cầu nối đẩy thông báo real-time tới `Client` qua SignalR Hub (`/hubs/shipment`).
- **`Client`** (`Console App`): Hỗ trợ 2 vai trò **Operator** (tạo bưu gửi, cập nhật hành trình, xem danh sách/lịch sử) và **Customer** (tra cứu bưu gửi, nhận thông báo real-time theo mã bưu gửi).

**Luồng giao tiếp:**

```text
Operator Client --(REST)--> Api --(gRPC)--> Tracking.GrpcService
                             |
                             +--(Publish + Routing Key)--> RabbitMQ [Topic Exchange: shipment.events]
                                                               | (Binding: shipment.#)
                                                               v
                                                   Queue: shipment.notifications
                                                               |
                                                               v
                                                  Notification.Service (Idempotent + SignalR Bridge)
                                                               | (SignalR /hubs/shipment)
                                                               v
                                                        Customer Client
```

---

## 2. Hướng dẫn Build & Chạy hệ thống

### Build toàn bộ solution
```powershell
dotnet build Shipment-Tracking-System.slnx
```

### Thứ tự chạy các thành phần

1. **Khởi động RabbitMQ (Docker, AMQP port `5672`, Management UI `http://localhost:15672` — `guest`/`guest`):**
```powershell
docker run -d --name demo-rabbitmq --rm -p 5672:5672 -p 15672:15672 rabbitmq:3-management
```

2. **Chạy `Tracking.GrpcService` (port `5102`):**
```powershell
dotnet run --project Tracking.GrpcService --urls http://localhost:5102
```

3. **Chạy `Notification.Service` (port `5200`):**
```powershell
dotnet run --project Notification.Service --urls http://localhost:5200
```

4. **Chạy `Api` (port `5055`):**
```powershell
dotnet run --project Api --urls http://localhost:5055
```
*(Cấu hình kết nối tại `Api/appsettings.json` và `Notification.Service/appsettings.json`, có thể ghi đè qua biến môi trường `RabbitMQ__HostName`, `RabbitMQ__BindingPattern`).*

5. **Chạy `Client`:**
```powershell
dotnet run --project Client -- http://localhost:5055
```
*(Hoặc truyền sẵn vai trò, mã bưu gửi và URL Notification Service: `dotnet run --project Client -- http://localhost:5055 customer BG001 http://localhost:5200`).*

---

## 3. Danh sách API REST, Sự kiện & Trạng thái bưu gửi

### API REST (`Api` — port `5055`) & SignalR (`Notification.Service` — port `5200`)
| Phương thức | Đường dẫn | Mô tả |
| :--- | :--- | :--- |
| `GET` | `/` | Kiểm tra trạng thái hoạt động của `Api` |
| `GET` | `/shipments?keyword=...` | Lấy danh sách bưu gửi (lọc tùy chọn theo `keyword`) |
| `GET` | `/shipments/{trackingCode}` | Tra cứu thông tin & trạng thái hiện tại theo mã bưu gửi |
| `POST` | `/shipments` | Tạo bưu gửi mới (`Created`) và publish routing key `shipment.created` |
| `POST` | `/shipments/{trackingCode}/events` | Cập nhật hành trình và publish routing key `shipment.status.changed` |
| `GET` | `/shipments/{trackingCode}/history` | Tra cứu toàn bộ lịch sử hành trình của bưu gửi |
| `SignalR` | `http://localhost:5200/hubs/shipment` | Hub nhận thông báo real-time (`SystemAlert`, `GroupAlert`) từ `Notification.Service` |

### 5 Trạng thái bưu gửi
- `Created`: Bưu gửi vừa được tiếp nhận/khởi tạo.
- `InTransit`: Đang trên đường vận chuyển.
- `AtHub`: Đã đến kho/bưu cục trung chuyển.
- `Delivered`: Đã giao thành công.
- `Failed`: Giao hàng thất bại / gặp sự cố.
