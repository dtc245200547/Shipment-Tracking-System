# Đề tài 08 - Hệ thống theo dõi bưu gửi

## 1. Kiến trúc & Các Project
Hệ thống xây dựng trên **.NET 10** gồm 3 project trong `Shipment-Tracking-System.slnx`:

- **`Client`** (`Console App`): Giao diện dòng lệnh hỗ trợ 2 vai trò **Operator** (tạo bưu gửi, cập nhật hành trình, xem danh sách/lịch sử) và **Customer** (tra cứu bưu gửi, nhận thông báo trạng thái real-time qua SignalR).
- **`Api`** (`ASP.NET Core Minimal API`): Gateway tiếp nhận HTTP REST và SignalR Hub (`/hubs/shipment`), đóng vai trò gRPC Client gọi sang `Tracking.GrpcService` (deadline 5s, `CancellationToken`, xử lý `RpcException`).
- **`Tracking.GrpcService`** (`ASP.NET Core gRPC Service`): Lưu trữ dữ liệu bưu gửi và lịch sử hành trình, cung cấp 5 unary RPC qua `ShipmentGrpc` (`Protos/shipment.proto`).

**Luồng giao tiếp:**

```text
Client  --(HTTP REST / SignalR)-->  Api  --(gRPC / HTTP2)-->  Tracking.GrpcService
```

---

## 2. Hướng dẫn Build & Chạy hệ thống

### Build toàn bộ solution
```powershell
dotnet build Shipment-Tracking-System.slnx
```

### Thứ tự chạy các service (mở 3 cửa sổ terminal riêng)

1. **Chạy `Tracking.GrpcService` (port `5102`):**
```powershell
dotnet run --project Tracking.GrpcService --urls http://localhost:5102
```

2. **Chạy `Api` (port `5055`):**
```powershell
dotnet run --project Api --urls http://localhost:5055
```
*(Địa chỉ `Tracking.GrpcService` được cấu hình tại `Api/appsettings.json` qua `GrpcSettings:TrackingServiceUrl = http://localhost:5102`).*

3. **Chạy `Client`:**
```powershell
dotnet run --project Client -- http://localhost:5055
```
*(Hoặc truyền sẵn vai trò và mã bưu gửi: `dotnet run --project Client -- http://localhost:5055 customer BG001`).*

---

## 3. Danh sách API REST & Trạng thái bưu gửi

### API REST (`Api`)
| Phương thức | Đường dẫn | Mô tả |
| :--- | :--- | :--- |
| `GET` | `/` | Kiểm tra trạng thái hoạt động của `Api` |
| `GET` | `/shipments?keyword=...` | Lấy danh sách bưu gửi (lọc tùy chọn theo `keyword`) |
| `GET` | `/shipments/{trackingCode}` | Tra cứu thông tin & trạng thái hiện tại theo mã bưu gửi |
| `POST` | `/shipments` | Tạo bưu gửi mới và sinh mã theo dõi (`Created`) |
| `POST` | `/shipments/{trackingCode}/events` | Cập nhật vị trí/trạng thái hành trình & phát thông báo nhóm SignalR |
| `GET` | `/shipments/{trackingCode}/history` | Tra cứu toàn bộ lịch sử hành trình của bưu gửi |
| `SignalR` | `/hubs/shipment` | Hub nhận thông báo real-time (`SystemAlert`, `GroupAlert`) |

### 5 Trạng thái bưu gửi
- `Created`: Bưu gửi vừa được tiếp nhận/khởi tạo.
- `InTransit`: Đang trên đường vận chuyển.
- `AtHub`: Đã đến kho/bưu cục trung chuyển.
- `Delivered`: Đã giao thành công.
- `Failed`: Giao hàng thất bại / gặp sự cố.
