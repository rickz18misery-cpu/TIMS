using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Services
{
    public class ReceiveLineInput
    {
        public int? ProductId { get; set; }
        public string Sku { get; set; }
        public int LocationId { get; set; }
        public int Quantity { get; set; }
        public decimal? UnitCost { get; set; }
        public string DotCodes { get; set; }
        public string Serials { get; set; }
        public string Note { get; set; }
        public int? PoLineId { get; set; }
    }

    public class ReceiveInput
    {
        public int SupplierId { get; set; }
        public string InvoiceNo { get; set; }
        public DateTime? Date { get; set; }
        public string Notes { get; set; }
        public int? PurchaseOrderId { get; set; }
        public bool AcceptWarnings { get; set; }
        public List<ReceiveLineInput> Lines { get; set; } = new List<ReceiveLineInput>();
    }

    public class PreparedLine
    {
        public Product Product { get; set; }
        public int LocationId { get; set; }
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
        public List<(string Code, int Qty)> Dots { get; set; } = new List<(string, int)>();
        public List<string> Serials { get; set; } = new List<string>();
        public string Note { get; set; }
        public List<string> Flags { get; set; } = new List<string>();
        public int? PoLineId { get; set; }
    }

    public class ReceiveResult
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public List<PreparedLine> Lines { get; } = new List<PreparedLine>();
        public StockReceipt Receipt { get; set; }
        public bool Posted => Receipt != null;
    }

    public class ReceivingService
    {
        private readonly AppDbContext _db;
        private readonly StockService _stock;
        private readonly NumberService _numbers;
        private readonly SettingsService _settings;
        private readonly AuditService _audit;

        public ReceivingService(AppDbContext db, StockService stock, NumberService numbers, SettingsService settings, AuditService audit)
        {
            _db = db; _stock = stock; _numbers = numbers; _settings = settings; _audit = audit;
        }

        public async Task<Product> FindProduct(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            code = code.Trim();
            var p = await _db.Products.Include(x => x.Brand).FirstOrDefaultAsync(x => x.Sku == code);
            if (p != null) return p;
            var pc = await _db.ProductCodes.Include(c => c.Product).ThenInclude(x => x.Brand).FirstOrDefaultAsync(c => c.Code == code);
            return pc?.Product;
        }

        /// <summary>Validates the whole entry without posting. Used by posting and by the CSV preview.</summary>
        public async Task<ReceiveResult> Prepare(ReceiveInput input, bool canSeeCost, HashSet<string> batchSerials = null)
        {
            var r = new ReceiveResult();
            var s = await _settings.Get();
            batchSerials ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var date = (input.Date ?? AppRuntime.Today).Date;

            if (date > AppRuntime.Today) r.Errors.Add("Receiving date cannot be in the future.");
            if (string.IsNullOrWhiteSpace(input.InvoiceNo)) r.Errors.Add("Invoice or delivery note number is required.");
            var supplier = await _db.Suppliers.FirstOrDefaultAsync(x => x.Id == input.SupplierId && x.IsActive);
            if (supplier == null) r.Errors.Add("Select a supplier.");
            var lines = input.Lines.Where(l => l.Quantity != 0 || !string.IsNullOrWhiteSpace(l.Sku) || l.ProductId.HasValue).ToList();
            if (lines.Count == 0) r.Errors.Add("Add at least one line.");

            PurchaseOrder po = null;
            if (input.PurchaseOrderId.HasValue)
            {
                po = await _db.PurchaseOrders.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == input.PurchaseOrderId);
                if (po == null || (po.Status != PoStatus.Sent && po.Status != PoStatus.PartiallyReceived))
                    r.Errors.Add("The purchase order cannot be received in its current status.");
            }

            if (supplier != null && !string.IsNullOrWhiteSpace(input.InvoiceNo) &&
                await _db.StockReceipts.AnyAsync(x => x.SupplierId == supplier.Id && x.InvoiceNo == input.InvoiceNo.Trim()))
                r.Warnings.Add("Invoice " + input.InvoiceNo.Trim() + " was already used for this supplier.");

            int n = 0;
            foreach (var l in lines)
            {
                n++;
                var tag = "Line " + n + ": ";
                var product = l.ProductId.HasValue
                    ? await _db.Products.Include(x => x.Brand).FirstOrDefaultAsync(x => x.Id == l.ProductId)
                    : await FindProduct(l.Sku);
                if (product == null) { r.Errors.Add(tag + "SKU '" + l.Sku + "' was not found."); continue; }
                tag = "Line " + n + " (" + product.Sku + "): ";
                if (!product.IsActive || !product.IsStocked) { r.Errors.Add(tag + "must be an active stocked product."); continue; }
                if (l.Quantity <= 0) { r.Errors.Add(tag + "quantity must be a whole number greater than 0."); continue; }
                if (!await _db.Locations.AnyAsync(x => x.Id == l.LocationId && x.IsActive)) { r.Errors.Add(tag + "select a storage location."); continue; }

                var pl = new PreparedLine { Product = product, LocationId = l.LocationId, Quantity = l.Quantity, Note = l.Note?.Trim(), PoLineId = l.PoLineId };
                if (pl.Note != null && pl.Note.Length > 250) { r.Errors.Add(tag + "note is longer than 250 characters."); continue; }

                PurchaseOrderLine poLine = null;
                if (po != null)
                {
                    poLine = po.Lines.FirstOrDefault(x => x.Id == l.PoLineId || (!l.PoLineId.HasValue && x.ProductId == product.Id));
                    if (poLine == null) { r.Errors.Add(tag + "is not on the purchase order."); continue; }
                    pl.PoLineId = poLine.Id;
                    if (pl.Quantity > poLine.Outstanding)
                        r.Warnings.Add(tag + "received " + pl.Quantity + " but only " + poLine.Outstanding + " outstanding.");
                }

                // Unit cost: hidden roles fall back to the order, supplier price list, then last cost.
                decimal cost;
                if (l.UnitCost.HasValue && canSeeCost) cost = l.UnitCost.Value;
                else if (poLine != null) cost = poLine.UnitCost;
                else if (supplier != null && await SupplierCost(supplier.Id, product.Id) is decimal sc) cost = sc;
                else cost = product.LastCost > 0 ? product.LastCost : product.Cost;
                if (cost < 0) { r.Errors.Add(tag + "unit cost cannot be negative."); continue; }
                pl.UnitCost = cost;

                if (poLine != null && poLine.UnitCost != cost)
                    r.Warnings.Add(tag + "unit cost " + AppRuntime.Money(cost) + " differs from order cost " + AppRuntime.Money(poLine.UnitCost) + ".");
                if (product.LastCost > 0 && Math.Abs(cost - product.LastCost) / product.LastCost * 100 > s.PriceChangeFlagPct)
                {
                    pl.Flags.Add("price change");
                    r.Warnings.Add(tag + "cost changed by more than " + s.PriceChangeFlagPct + "% versus last cost " + AppRuntime.Money(product.LastCost) + ".");
                }

                if (product.Type == ProductType.Tire)
                {
                    var dotErrors = new List<string>();
                    pl.Dots = Dot.ParseList(l.DotCodes, pl.Quantity, dotErrors);
                    foreach (var e in dotErrors) r.Errors.Add(tag + e);
                    if (dotErrors.Count == 0)
                    {
                        if (pl.Dots.Count == 0) r.Errors.Add(tag + "DOT code is required for tires.");
                        else if (pl.Dots.Sum(d => d.Qty) != pl.Quantity)
                            r.Errors.Add(tag + "DOT quantities (" + pl.Dots.Sum(d => d.Qty) + ") must add up to the line quantity (" + pl.Quantity + ").");
                        var limit = AppRuntime.Today.AddYears(-s.DotMaxAgeYears);
                        if (pl.Dots.Any(d => Dot.ApproxDate(d.Code) < limit))
                        {
                            pl.Flags.Add("old DOT");
                            if (string.IsNullOrWhiteSpace(pl.Note))
                                r.Errors.Add(tag + "a DOT date older than " + s.DotMaxAgeYears + " years needs a note.");
                            else
                                r.Warnings.Add(tag + "contains tires older than " + s.DotMaxAgeYears + " years (flagged).");
                        }
                    }
                }

                if (product.IsSerialized)
                {
                    pl.Serials = SerialText.Parse(l.Serials);
                    if (pl.Serials.Count != pl.Quantity) r.Errors.Add(tag + "enter exactly " + pl.Quantity + " unique serial number(s).");
                    else
                    {
                        var dup = pl.Serials.FirstOrDefault(x => !batchSerials.Add(x));
                        if (dup != null) r.Errors.Add(tag + "serial " + dup + " is repeated.");
                        var existing = await _db.Serials.Where(x => pl.Serials.Contains(x.Serial)).Select(x => x.Serial).ToListAsync();
                        if (existing.Count > 0) r.Errors.Add(tag + "serial " + string.Join(", ", existing) + " already exists.");
                    }
                }
                r.Lines.Add(pl);
            }
            return r;
        }

        private async Task<decimal?> SupplierCost(int supplierId, int productId)
        {
            var list = await _db.SupplierPrices.Where(x => x.SupplierId == supplierId && x.ProductId == productId).ToListAsync();
            return list.Where(x => x.ValidFrom <= AppRuntime.Today).OrderByDescending(x => x.ValidFrom).Select(x => (decimal?)x.Cost).FirstOrDefault();
        }

        public async Task<ReceiveResult> Receive(ReceiveInput input, int userId, bool canSeeCost)
        {
            var r = await Prepare(input, canSeeCost);
            if (r.Errors.Count > 0) return r;
            if (r.Warnings.Count > 0 && !input.AcceptWarnings) return r;
            return await Post(input, r, userId);
        }

        /// <summary>Posts an already validated entry. Posting is final.</summary>
        public async Task<ReceiveResult> Post(ReceiveInput input, ReceiveResult prepared, int userId)
        {
            return await PostingGate.Run(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync();
                try
                {
                    var receipt = new StockReceipt
                    {
                        Number = await _numbers.Document("SI", "STOCKIN"),
                        Date = (input.Date ?? AppRuntime.Today).Date,
                        SupplierId = input.SupplierId,
                        InvoiceNo = input.InvoiceNo.Trim(),
                        PurchaseOrderId = input.PurchaseOrderId,
                        UserId = userId,
                        CreatedAt = AppRuntime.Now,
                        Notes = input.Notes
                    };
                    _db.StockReceipts.Add(receipt);

                    PurchaseOrder po = null;
                    if (input.PurchaseOrderId.HasValue)
                        po = await _db.PurchaseOrders.Include(x => x.Lines).FirstAsync(x => x.Id == input.PurchaseOrderId);

                    foreach (var l in prepared.Lines)
                    {
                        var product = await _db.Products.FirstAsync(x => x.Id == l.Product.Id);
                        var onHand = (await _db.StockLevels.Where(x => x.ProductId == product.Id).ToListAsync()).Sum(x => x.OnHand);

                        await _stock.Post(product.Id, l.LocationId, l.Quantity, MovementType.Receipt, receipt.Number,
                            "Invoice " + receipt.InvoiceNo, userId);
                        if (product.Type == ProductType.Tire)
                            foreach (var (code, qty) in l.Dots) await _stock.AddDot(product.Id, l.LocationId, code, qty);
                        foreach (var sn in l.Serials)
                            _db.Serials.Add(new SerialUnit { ProductId = product.Id, Serial = sn, Status = SerialStatus.InStock, LocationId = l.LocationId });

                        // Moving average cost (section 10): (on hand x average + received x unit cost) / total.
                        var oldCost = product.Cost;
                        product.Cost = onHand > 0
                            ? AppRuntime.Round((onHand * product.Cost + l.Quantity * l.UnitCost) / (onHand + l.Quantity))
                            : l.UnitCost;
                        product.LastCost = l.UnitCost;
                        if (oldCost != product.Cost)
                            _audit.Log("Product", product.Sku, "Cost changed on receipt", oldCost.ToString("0.00"), product.Cost.ToString("0.00"), receipt.Number);

                        receipt.Lines.Add(new StockReceiptLine
                        {
                            ProductId = product.Id, LocationId = l.LocationId, Quantity = l.Quantity, UnitCost = l.UnitCost,
                            DotCodes = Dot.Format(l.Dots), Serials = string.Join(",", l.Serials), Note = l.Note,
                            Flags = string.Join(", ", l.Flags)
                        });
                        if (po != null && l.PoLineId.HasValue)
                            po.Lines.First(x => x.Id == l.PoLineId).ReceivedQuantity += l.Quantity;
                        await _db.SaveChangesAsync();
                    }

                    if (po != null)
                        po.Status = po.Lines.All(x => x.Outstanding == 0) ? PoStatus.Closed : PoStatus.PartiallyReceived;

                    _audit.Log("StockReceipt", receipt.Number, "Posted", null, null, "Invoice " + receipt.InvoiceNo);
                    await _db.SaveChangesAsync();
                    await tx.CommitAsync();
                    prepared.Receipt = receipt;
                }
                catch
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    throw;
                }
                return prepared;
            });
        }
    }
}
