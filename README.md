# Đề tài 08 - Hệ thống theo dõi bưu gửi

## 1. Kiến trúc & Các Project
Hệ thống xây dựng trên **.NET 10** theo kiến trúc phân tán **Event-Driven Pub/Sub**, đóng gói bằng **Docker & Docker Compose**, gồm 5 project trong `Shipment-Tracking-System.slnx`:

- **`Messaging.Contracts`** (`Class Library`): Hợp đồng sự kiện dùng chung (`EventNames.Exchange = "shipment.events"`, `RoutingKeys`: `shipment.created`, `shipment.status.changed`, `shipment.#`, `QueueNames.NotificationQueue = "shipment.notifications"`, `ShipmentNotificationEvent` kèm `EventId` và `Version`).
- **`Tracking.GrpcService`** (`ASP.NET Core gRPC Service` + `EF Core SQLite`): Lưu trữ dữ liệu bưu gửi và lịch sử hành trình vào SQLite (`ConnectionStrings:DefaultConnection`), cung cấp 5 unary RPC qua `ShipmentGrpc` (`Protos/shipment.proto`) và `/health`.
- **`Api`** (`ASP.NET Core Minimal API`): Tiếp nhận HTTP REST, gọi gRPC sang `Tracking.GrpcService` (deadline 5s, `CancellationToken`, xử lý `RpcException`), publish sự kiện JSON lên Topic Exchange (`shipment.events`), cung cấp `/health`.
- **`Notification.Service`** (`ASP.NET Core Web + SignalR`): Subscriber bind durable queue (`shipment.notifications`) vào `shipment.events` theo pattern `shipment.#`, khử trùng lặp bằng `EventId` (idempotency), xác nhận thủ công (`autoAck=false`, `BasicAckAsync`/`BasicNackAsync`), dừng an toàn (`StopAsync`), cung cấp `/health` và cầu nối SignalR (`/hubs/shipment`).
- **`Client`** (`Console App`): Hỗ trợ 2 vai trò **Operator** (tạo bưu gửi, cập nhật hành trình, xem danh sách/lịch sử) và **Customer** (tra cứu bưu gửi, nhận thông báo real-time theo mã bưu gửi).

**Luồng giao tiếp:**

```text
Operator Client --(REST)--> Api --(gRPC)--> Tracking.GrpcService --> SQLite DB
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

## 2. Cách 1 (Khuyên dùng): Chạy toàn hệ thống bằng Docker Compose

### Khởi chạy toàn bộ 4 container (`rabbitmq`, `tracking-grpc`, `notification-service`, `api`)
```powershell
docker compose up --build -d
```

### Kiểm tra trạng thái & health check
```powershell
docker compose ps
docker compose logs -f
```
* **RabbitMQ Management UI:** `http://localhost:15672` (`guest` / `guest`)
* **Api Health Check:** `http://localhost:5055/health`
* **Notification Service Health Check:** `http://localhost:5200/health`

### Chạy `Client` trên máy host kết nối vào hệ thống Docker
```powershell
# Customer theo dõi mã BG001
dotnet run --project Client -- http://localhost:5055 customer BG001

# Operator tạo đơn và cập nhật hành trình
dotnet run --project Client -- http://localhost:5055 operator
```

### Mô phỏng lỗi một phần & dừng hệ thống
```powershell
# Thử dừng riêng Tracking.GrpcService (Api trả 503 ổn định)
docker compose stop tracking-grpc
docker compose start tracking-grpc

# Thử dừng riêng Notification.Service (sự kiện vẫn giữ trong durable queue)
docker compose stop notification-service
docker compose start notification-service

# Dừng và dọn toàn bộ container (giữ nguyên dữ liệu SQLite trong volume)
docker compose down
```

---

## 3. Cách 2: Chạy trực tiếp bằng .NET CLI (Local)

```powershell
dotnet build Shipment-Tracking-System.slnx
```
1. RabbitMQ: `docker run -d --name demo-rabbitmq --rm -p 5672:5672 -p 15672:15672 rabbitmq:3-management`
2. `dotnet run --project Tracking.GrpcService --urls http://localhost:5102`
3. `dotnet run --project Notification.Service --urls http://localhost:5200`
4. `dotnet run --project Api --urls http://localhost:5055`
5. `dotnet run --project Client -- http://localhost:5055`

---

## 4. Danh sách API REST & 5 Trạng thái bưu gửi

### API REST (`Api` — port `5055`) & SignalR (`Notification.Service` — port `5200`)
| Phương thức | Đường dẫn | Mô tả |
| :--- | :--- | :--- |
| `GET` | `/` và `/health` | Kiểm tra trạng thái hoạt động và health check |
| `GET` | `/shipments?keyword=...` | Lấy danh sách bưu gửi (lọc tùy chọn theo `keyword`) |
| `GET` | `/shipments/{trackingCode}` | Tra cứu thông tin & trạng thái hiện tại theo mã bưu gửi |
| `POST` | `/shipments` | Tạo bưu gửi mới (`Created`) và publish `shipment.created` |
| `POST` | `/shipments/{trackingCode}/events` | Cập nhật hành trình và publish `shipment.status.changed` |
| `GET` | `/shipments/{trackingCode}/history` | Tra cứu toàn bộ lịch sử hành trình của bưu gửi |
| `SignalR` | `http://localhost:5200/hubs/shipment` | Hub nhận thông báo real-time (`SystemAlert`, `GroupAlert`) |

### 5 Trạng thái bưu gửi
- `Created`: Bưu gửi vừa được tiếp nhận/khởi tạo.
- `InTransit`: Đang trên đường vận chuyển.
- `AtHub`: Đã đến kho/bưu cục trung chuyển.
- `Delivered`: Đã giao thành công.
- `Failed`: Giao hàng thất bại / gặp sự cố.
