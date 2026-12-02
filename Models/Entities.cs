using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace TireInventoryManagement.Models
{
    public enum Role { Manager, Counter, Warehouse, Purchasing, Technician, Accountant }

    public enum ProductType { Tire, Wheel, Part, Service, Bundle }

    public enum Season { Summer, Winter, AllSeason, AllTerrain }

    public enum CodeKind { Barcode, ManufacturerPart, SupplierPart }

    public enum MovementType { Receipt, Sale, Return, Transfer, Adjustment, WriteOff }

    public enum SerialStatus { InStock, Sold, Returned, WrittenOff }

    public enum PoStatus { Draft, Ordered, Sent, PartiallyReceived, Closed, Received, Cancelled }

    public enum SaleStatus { Quote, Completed, Voided, QuoteConverted, QuoteExpired, QuoteCancelled }

    public enum AdjustmentStatus { Pending, Posted, Rejected }

    public enum CountStatus { Open, Closed }

    public class User
    {
        public int Id { get; set; }
        [Required, StringLength(50)] public string UserName { get; set; }
        [Required, StringLength(100)] public string FullName { get; set; }
        public string PasswordHash { get; set; }
        public Role Role { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public class AppSetting
    {
        public int Id { get; set; }
        [Required, StringLength(100)] public string ShopName { get; set; } = "Tire Shop";
        [StringLength(250)] public string ShopAddress { get; set; }
        [Display(Name = "TIN"), StringLength(50)] public string TaxNumber { get; set; }
        [Required, StringLength(5)] public string CurrencySymbol { get; set; } = "\u20B1";
        // Windows has no dedicated Manila zone; "Singapore Standard Time" is the UTC+8 equivalent.
        [Required] public string TimeZoneId { get; set; } =
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? "Singapore Standard Time" : "Asia/Manila";
        [Display(Name = "VAT rate (%)"), Range(0, 100)] public decimal TaxRatePct { get; set; } = 12;
        [Required, StringLength(10)] public string ReceiptPrefix { get; set; } = "R";
        public bool ReceiptIncludeYear { get; set; } = true;
        public bool ReceiptResetYearly { get; set; } = true;
        [Range(3, 10)] public int ReceiptDigits { get; set; } = 6;
        [Range(0, 100)] public decimal CounterDiscountLimitPct { get; set; } = 10;
        [Range(0, 1000000)] public decimal AdjustmentApprovalValue { get; set; } = 25000;
        [Range(0, 100)] public decimal MinMarginPct { get; set; } = 5;
        [Range(0, 1000)] public decimal PriceChangeFlagPct { get; set; } = 10;
        [Range(0, 50)] public int DotMaxAgeYears { get; set; } = 6;
        [Range(1, 365)] public int QuoteExpiryDays { get; set; } = 7;
        [Range(0, 1000000)] public decimal ReturnLimitValue { get; set; } = 10000;
        [StringLength(1000)] public string WarrantyText { get; set; } = "Warranty and returns are subject to the manufacturer terms. Keep this receipt as proof of purchase.";
        public bool ShowDotOnReceipt { get; set; } = true;
    }

    public class Brand
    {
        public int Id { get; set; }
        [Required, StringLength(100)] public string Name { get; set; }
        [StringLength(100)] public string ProductTypes { get; set; }
        public int? PreferredSupplierId { get; set; }
        public Supplier PreferredSupplier { get; set; }
        [Range(0, 99)] public decimal? MarginTire { get; set; }
        [Range(0, 99)] public decimal? MarginWheel { get; set; }
        [Range(0, 99)] public decimal? MarginPart { get; set; }
        [Range(0, 600)] public int? DefaultWarrantyMonths { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public class Product
    {
        public int Id { get; set; }
        public ProductType Type { get; set; }
        [Required, StringLength(30)] public string Sku { get; set; }
        public int BrandId { get; set; }
        public Brand Brand { get; set; }
        [Required, StringLength(100)] public string Name { get; set; }

        // Tire
        public int? TireWidth { get; set; }
        public int? TireAspect { get; set; }
        public int? TireRim { get; set; }
        [StringLength(10)] public string LoadIndex { get; set; }
        [StringLength(5)] public string SpeedRating { get; set; }
        public Season? Season { get; set; }

        // Wheel
        public decimal? WheelDiameter { get; set; }
        public decimal? WheelWidth { get; set; }
        [StringLength(20)] public string Pcd { get; set; }
        public int? WheelOffset { get; set; }
        public decimal? CenterBore { get; set; }

        // Auto part
        [StringLength(50)] public string Category { get; set; }
        [StringLength(50)] public string PartNumber { get; set; }

        [Required, StringLength(20)] public string Uom { get; set; } = "Piece";
        /// <summary>Current moving average cost.</summary>
        public decimal Cost { get; set; }
        public decimal LastCost { get; set; }
        public decimal RetailPrice { get; set; }
        public decimal? MarginPct { get; set; }
        public int? PreferredSupplierId { get; set; }
        public int ReorderPoint { get; set; }
        public int ReorderQuantity { get; set; }
        public int? WarrantyMonths { get; set; }
        public bool IsSerialized { get; set; }
        public bool IsActive { get; set; } = true;

        public List<ProductCode> Codes { get; set; } = new List<ProductCode>();
        public List<BundleItem> BundleItems { get; set; } = new List<BundleItem>();

        public bool IsStocked => Type != ProductType.Service && Type != ProductType.Bundle;

        public string SizeText => Type == ProductType.Tire && TireWidth.HasValue
            ? TireWidth + "/" + TireAspect + "R" + TireRim
            : Type == ProductType.Wheel && WheelDiameter.HasValue
                ? WheelDiameter + "x" + WheelWidth + " " + Pcd + " ET" + WheelOffset
                : null;
    }

    public class ProductCode
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public CodeKind Kind { get; set; }
        [Required, StringLength(60)] public string Code { get; set; }
    }

    public class BundleItem
    {
        public int Id { get; set; }
        public int BundleId { get; set; }
        public int ComponentId { get; set; }
        public Product Component { get; set; }
        public int Quantity { get; set; } = 1;
    }

    public class VehicleFitment
    {
        public int Id { get; set; }
        [Required, StringLength(50)] public string Make { get; set; }
        [Required, StringLength(50)] public string Model { get; set; }
        public int YearFrom { get; set; }
        public int YearTo { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
    }

    public class Location
    {
        public int Id { get; set; }
        [Required, StringLength(60)] public string Name { get; set; }
        public bool AllowNegativeStock { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public class StockLevel
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public int OnHand { get; set; }
        public int Reserved { get; set; }
        public int Available => OnHand - Reserved;
    }

    public class StockDot
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public int LocationId { get; set; }
        [Required, StringLength(4)] public string DotCode { get; set; }
        /// <summary>Sortable year*100+week, oldest first.</summary>
        public int SortKey { get; set; }
        public int Quantity { get; set; }
    }

    public class StockMovement
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public int Quantity { get; set; }
        public MovementType Type { get; set; }
        [StringLength(60)] public string Reference { get; set; }
        public int UserId { get; set; }
        public User User { get; set; }
        [StringLength(250)] public string Reason { get; set; }
    }

    public class SerialUnit
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        [Required, StringLength(60)] public string Serial { get; set; }
        public SerialStatus Status { get; set; }
        public int? LocationId { get; set; }
        public int? SaleId { get; set; }
    }

    public class Supplier
    {
        public int Id { get; set; }
        [Required, StringLength(100)] public string Name { get; set; }
        [StringLength(100)] public string ContactName { get; set; }
        [StringLength(30)] public string Phone { get; set; }
        [EmailAddress, StringLength(100)] public string Email { get; set; }
        [StringLength(250)] public string Address { get; set; }
        [Range(0, 365)] public int LeadTimeDays { get; set; } = 7;
        [StringLength(100)] public string PaymentTerms { get; set; }
        [StringLength(500)] public string Notes { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public class SupplierPrice
    {
        public int Id { get; set; }
        public int SupplierId { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        [StringLength(60)] public string SupplierPartNo { get; set; }
        public decimal Cost { get; set; }
        public DateTime ValidFrom { get; set; }
    }

    public class PurchaseOrder
    {
        public int Id { get; set; }
        public string Number { get; set; }
        public int SupplierId { get; set; }
        public Supplier Supplier { get; set; }
        public PoStatus Status { get; set; }
        public DateTime OrderDate { get; set; }
        public DateTime? ExpectedDate { get; set; }
        [StringLength(500)] public string Notes { get; set; }
        public int CreatedById { get; set; }
        public DateTime? SentAt { get; set; }
        public List<PurchaseOrderLine> Lines { get; set; } = new List<PurchaseOrderLine>();
    }

    public class PurchaseOrderLine
    {
        public int Id { get; set; }
        public int PurchaseOrderId { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
        public int ReceivedQuantity { get; set; }
        public int Outstanding => Math.Max(0, Quantity - ReceivedQuantity);
    }

    public class StockReceipt
    {
        public int Id { get; set; }
        public string Number { get; set; }
        public DateTime Date { get; set; }
        public int SupplierId { get; set; }
        public Supplier Supplier { get; set; }
        [Required, StringLength(60)] public string InvoiceNo { get; set; }
        public int? PurchaseOrderId { get; set; }
        public PurchaseOrder PurchaseOrder { get; set; }
        public int UserId { get; set; }
        public User User { get; set; }
        public DateTime CreatedAt { get; set; }
        [StringLength(250)] public string Notes { get; set; }
        public List<StockReceiptLine> Lines { get; set; } = new List<StockReceiptLine>();
    }

    public class StockReceiptLine
    {
        public int Id { get; set; }
        public int StockReceiptId { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
        /// <summary>Format "WWYY:qty;WWYY:qty".</summary>
        public string DotCodes { get; set; }
        public string Serials { get; set; }
        [StringLength(250)] public string Note { get; set; }
        public string Flags { get; set; }
    }

    public class StockAdjustment
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public int QuantityChange { get; set; }
        [Required, StringLength(30)] public string ReasonCode { get; set; }
        [StringLength(250)] public string Note { get; set; }
        public string Serials { get; set; }
        public AdjustmentStatus Status { get; set; }
        public int RequestedById { get; set; }
        public User RequestedBy { get; set; }
        public int? ApprovedById { get; set; }
        public decimal Value { get; set; }
        public int? StockCountId { get; set; }
    }

    public class StockCount
    {
        public int Id { get; set; }
        public string Number { get; set; }
        [Required, StringLength(100)] public string Name { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public CountStatus Status { get; set; }
        public DateTime StartedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public int StartedById { get; set; }
        public List<StockCountLine> Lines { get; set; } = new List<StockCountLine>();
    }

    public class StockCountLine
    {
        public int Id { get; set; }
        public int StockCountId { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        public int SnapshotQuantity { get; set; }
        public int? CountedQuantity { get; set; }
        public bool Recount { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        [Required, StringLength(100)] public string Name { get; set; }
        [StringLength(30)] public string Phone { get; set; }
        [EmailAddress, StringLength(100)] public string Email { get; set; }
        /// <summary>Discount from retail price applied for this customer's price level.</summary>
        [Range(0, 100)] public decimal PriceLevelDiscountPct { get; set; }
        public bool IsWalkIn { get; set; }
    }

    public class Sale
    {
        public int Id { get; set; }
        public string ReceiptNo { get; set; }
        public string QuoteNo { get; set; }
        public SaleStatus Status { get; set; }
        public int? CustomerId { get; set; }
        public Customer Customer { get; set; }
        [Required, StringLength(100)] public string BuyerName { get; set; }
        [StringLength(30)] public string BuyerPhone { get; set; }
        public int LocationId { get; set; }
        public Location Location { get; set; }
        public DateTime Date { get; set; }
        public DateTime? ExpiryDate { get; set; }
        public int UserId { get; set; }
        public User User { get; set; }
        public int? ApprovedById { get; set; }
        public decimal Subtotal { get; set; }
        public decimal Discount { get; set; }
        public decimal Tax { get; set; }
        public decimal TaxRatePct { get; set; }
        public decimal Total { get; set; }
        public decimal AmountPaid { get; set; }
        public decimal Change { get; set; }
        [StringLength(30)] public string PaymentMethod { get; set; }
        public string VoidReason { get; set; }
        public int? VoidedById { get; set; }
        public DateTime? VoidedAt { get; set; }
        public string CreditNoteNo { get; set; }
        public int? ConvertedFromQuoteId { get; set; }
        public List<SaleLine> Lines { get; set; } = new List<SaleLine>();
        public List<SalePayment> Payments { get; set; } = new List<SalePayment>();
    }

    public class SaleLine
    {
        public int Id { get; set; }
        public int SaleId { get; set; }
        public int ProductId { get; set; }
        public Product Product { get; set; }
        [StringLength(250)] public string Description { get; set; }
        public int Quantity { get; set; }
        /// <summary>Units per quantity: 1 single, 2 pair, 4 set. Stock units = Quantity * SetSize.</summary>
        public int SetSize { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        public decimal UnitCost { get; set; }
        public decimal DiscountPct { get; set; }
        public decimal LineTotal { get; set; }
        public bool IsService { get; set; }
        public string DotCodes { get; set; }
        public string Serials { get; set; }
        public int StockUnits => Quantity * SetSize;
    }

    public class SalePayment
    {
        public int Id { get; set; }
        public int SaleId { get; set; }
        [Required, StringLength(20)] public string Method { get; set; }
        public decimal Amount { get; set; }
        [StringLength(60)] public string Reference { get; set; }
    }

    public class NumberSequence
    {
        public int Id { get; set; }
        [Required] public string Key { get; set; }
        public int Year { get; set; }
        public int NextValue { get; set; } = 1;
    }

    public class AuditLog
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public int? UserId { get; set; }
        public string UserName { get; set; }
        public string Entity { get; set; }
        public string EntityId { get; set; }
        public string Action { get; set; }
        public string OldValue { get; set; }
        public string NewValue { get; set; }
        public string Detail { get; set; }
    }
}
