using Notification.Service.Hubs;
using Notification.Service.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSignalR();
builder.Services.AddHealthChecks();
builder.Services.AddHostedService<ShipmentEventConsumer>();

var app = builder.Build();

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new
{
    service = "Shipment Notification Service",
    status = "Running",
    hub = "/hubs/shipment"
}));

app.MapHub<ShipmentHub>("/hubs/shipment");

app.Run();
