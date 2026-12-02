using System.Linq;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users { get; set; }
        public DbSet<AppSetting> Settings { get; set; }
        public DbSet<Brand> Brands { get; set; }
        public DbSet<Product> Products { get; set; }
        public DbSet<ProductCode> ProductCodes { get; set; }
        public DbSet<BundleItem> BundleItems { get; set; }
        public DbSet<VehicleFitment> Fitments { get; set; }
        public DbSet<Location> Locations { get; set; }
        public DbSet<StockLevel> StockLevels { get; set; }
        public DbSet<StockDot> StockDots { get; set; }
        public DbSet<StockMovement> Movements { get; set; }
        public DbSet<SerialUnit> Serials { get; set; }
        public DbSet<Supplier> Suppliers { get; set; }
        public DbSet<SupplierPrice> SupplierPrices { get; set; }
        public DbSet<PurchaseOrder> PurchaseOrders { get; set; }
        public DbSet<PurchaseOrderLine> PurchaseOrderLines { get; set; }
        public DbSet<StockReceipt> StockReceipts { get; set; }
        public DbSet<StockReceiptLine> StockReceiptLines { get; set; }
        public DbSet<StockAdjustment> Adjustments { get; set; }
        public DbSet<StockCount> Counts { get; set; }
        public DbSet<StockCountLine> CountLines { get; set; }
        public DbSet<Customer> Customers { get; set; }
        public DbSet<Sale> Sales { get; set; }
        public DbSet<SaleLine> SaleLines { get; set; }
        public DbSet<SalePayment> SalePayments { get; set; }
        public DbSet<NumberSequence> Sequences { get; set; }
        public DbSet<AuditLog> AuditLogs { get; set; }

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<User>().HasIndex(x => x.UserName).IsUnique();
            b.Entity<Brand>().HasIndex(x => x.Name).IsUnique();
            b.Entity<Product>().HasIndex(x => x.Sku).IsUnique();
            b.Entity<ProductCode>().HasIndex(x => x.Code).IsUnique();
            b.Entity<Location>().HasIndex(x => x.Name).IsUnique();
            b.Entity<StockLevel>().HasIndex(x => new { x.ProductId, x.LocationId }).IsUnique();
            b.Entity<StockDot>().HasIndex(x => new { x.ProductId, x.LocationId, x.DotCode }).IsUnique();
            b.Entity<SerialUnit>().HasIndex(x => x.Serial).IsUnique();
            b.Entity<NumberSequence>().HasIndex(x => new { x.Key, x.Year }).IsUnique();
            b.Entity<Sale>().HasIndex(x => x.ReceiptNo).IsUnique();
            b.Entity<PurchaseOrder>().HasIndex(x => x.Number).IsUnique();
            b.Entity<StockMovement>().HasIndex(x => x.Date);

            b.Entity<Product>().Ignore(x => x.IsStocked).Ignore(x => x.SizeText);
            b.Entity<StockLevel>().Ignore(x => x.Available);
            b.Entity<PurchaseOrderLine>().Ignore(x => x.Outstanding);
            b.Entity<SaleLine>().Ignore(x => x.StockUnits);

            // SQLite has no native decimal; store as REAL so comparisons and ordering work.
            foreach (var entity in b.Model.GetEntityTypes())
            {
                foreach (var p in entity.ClrType.GetProperties()
                    .Where(p => p.PropertyType == typeof(decimal) || p.PropertyType == typeof(decimal?)))
                {
                    b.Entity(entity.ClrType).Property(p.Name).HasConversion<double>();
                }
            }
        }
    }
}
