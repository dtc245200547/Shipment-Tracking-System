using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Tracking.GrpcService.Data;
using Tracking.GrpcService.Services;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Chưa cấu hình ConnectionStrings:DefaultConnection.");
}

// Đảm bảo thư mục chứa file SQLite tồn tại (ví dụ /data trong Docker)
var sqliteBuilder = new SqliteConnectionStringBuilder(connectionString);
if (!string.IsNullOrWhiteSpace(sqliteBuilder.DataSource))
{
    var directory = Path.GetDirectoryName(sqliteBuilder.DataSource);
    if (!string.IsNullOrWhiteSpace(directory))
    {
        Directory.CreateDirectory(directory);
    }
}

builder.Services.AddDbContext<TrackingDbContext>(options => options.UseSqlite(connectionString));
builder.Services.AddGrpc();
builder.Services.AddHealthChecks();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<TrackingDbContext>();
    TrackingDbContext.InitializeAndSeed(db);
}

app.MapGrpcService<ShipmentGrpcService>();
app.MapHealthChecks("/health");
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client. To learn how to create a client, visit: https://go.microsoft.com/fwlink/?linkid=2086909");

app.Run();
