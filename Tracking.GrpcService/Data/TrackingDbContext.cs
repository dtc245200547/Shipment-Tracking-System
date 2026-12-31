using Microsoft.EntityFrameworkCore;

namespace Tracking.GrpcService.Data;

public sealed class TrackingDbContext : DbContext
{
    public TrackingDbContext(DbContextOptions<TrackingDbContext> options)
        : base(options)
    {
    }

    public DbSet<ShipmentEntity> Shipments => Set<ShipmentEntity>();
    public DbSet<ShipmentEventEntity> ShipmentEvents => Set<ShipmentEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ShipmentEntity>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.HasIndex(s => s.TrackingCode).IsUnique();
            entity.Property(s => s.TrackingCode).IsRequired().HasMaxLength(32);
            entity.Property(s => s.Sender).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Receiver).IsRequired().HasMaxLength(200);
            entity.Property(s => s.CurrentLocation).IsRequired().HasMaxLength(300);
        });

        modelBuilder.Entity<ShipmentEventEntity>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TrackingCode);
            entity.Property(e => e.TrackingCode).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Location).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Note).HasMaxLength(500);
        });
    }

    public static void InitializeAndSeed(TrackingDbContext db)
    {
        db.Database.EnsureCreated();

        if (db.Shipments.Any())
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        db.Shipments.AddRange(
            new ShipmentEntity
            {
                TrackingCode = "BG001",
                Sender = "Nguyen Van A",
                Receiver = "Tran Thi B",
                CurrentLocation = "Buu cuc Ha Noi",
                Status = ShipmentStatus.Created,
                UpdatedAt = now.AddHours(-3)
            },
            new ShipmentEntity
            {
                TrackingCode = "BG002",
                Sender = "Le Van C",
                Receiver = "Pham Thi D",
                CurrentLocation = "Kho trung chuyen Da Nang",
                Status = ShipmentStatus.InTransit,
                UpdatedAt = now.AddHours(-2)
            },
            new ShipmentEntity
            {
                TrackingCode = "BG003",
                Sender = "Hoang Van E",
                Receiver = "Vo Thi F",
                CurrentLocation = "Buu cuc Quan 1, TP.HCM",
                Status = ShipmentStatus.Delivered,
                UpdatedAt = now.AddHours(-1)
            });

        db.ShipmentEvents.AddRange(
            new ShipmentEventEntity
            {
                TrackingCode = "BG001",
                Location = "Buu cuc Ha Noi",
                Status = ShipmentStatus.Created,
                Timestamp = now.AddHours(-3),
                Note = "Tiep nhan buu gui"
            },
            new ShipmentEventEntity
            {
                TrackingCode = "BG002",
                Location = "Buu cuc Ha Noi",
                Status = ShipmentStatus.Created,
                Timestamp = now.AddHours(-5),
                Note = "Tiep nhan buu gui"
            },
            new ShipmentEventEntity
            {
                TrackingCode = "BG002",
                Location = "Kho trung chuyen Da Nang",
                Status = ShipmentStatus.InTransit,
                Timestamp = now.AddHours(-2),
                Note = "Dang van chuyen tuyen Bac - Nam"
            },
            new ShipmentEventEntity
            {
                TrackingCode = "BG003",
                Location = "Buu cuc Quan 3, TP.HCM",
                Status = ShipmentStatus.Created,
                Timestamp = now.AddHours(-4),
                Note = "Tiep nhan buu gui"
            },
            new ShipmentEventEntity
            {
                TrackingCode = "BG003",
                Location = "Kho trung chuyen TP.HCM",
                Status = ShipmentStatus.AtHub,
                Timestamp = now.AddHours(-2),
                Note = "Da den kho phan loai"
            },
            new ShipmentEventEntity
            {
                TrackingCode = "BG003",
                Location = "Buu cuc Quan 1, TP.HCM",
                Status = ShipmentStatus.Delivered,
                Timestamp = now.AddHours(-1),
                Note = "Giao hang thanh cong"
            });

        db.SaveChanges();
    }
}

public sealed class ShipmentEntity
{
    public int Id { get; set; }
    public string TrackingCode { get; set; } = string.Empty;
    public string Sender { get; set; } = string.Empty;
    public string Receiver { get; set; } = string.Empty;
    public string CurrentLocation { get; set; } = string.Empty;
    public ShipmentStatus Status { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ShipmentEventEntity
{
    public int Id { get; set; }
    public string TrackingCode { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public ShipmentStatus Status { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Note { get; set; } = string.Empty;
}
