using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Services
{
    public class SaleLineInput
    {
        public int ProductId { get; set; }
        public int Quantity { get; set; } = 1;
        public int SetSize { get; set; } = 1;
        public decimal DiscountPct { get; set; }
        public string Serials { get; set; }
    }

    public class PaymentInput
    {
        public string Method { get; set; }
        public decimal Amount { get; set; }
        public string Reference { get; set; }
    }

    public class SaleInput
    {
        public int? CustomerId { get; set; }
        public string BuyerName { get; set; }
        public string BuyerPhone { get; set; }
        public bool SaveCustomer { get; set; }
        public int LocationId { get; set; }
        public int? FromQuoteId { get; set; }
        public List<SaleLineInput> Lines { get; set; } = new List<SaleLineInput>();
        public List<PaymentInput> Payments { get; set; } = new List<PaymentInput>();
        public string ManagerUser { get; set; }
        public string ManagerPassword { get; set; }
    }

    public class SaleResult
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> ApprovalReasons { get; } = new List<string>();
        public Sale Sale { get; set; }
    }

    public class SaleService
    {
        public static readonly string[] PaymentMethods = { "Cash", "Card", "Transfer" };

        private readonly AppDbContext _db;
        private readonly StockService _stock;
        private readonly NumberService _numbers;
        private readonly SettingsService _settings;
        private readonly AuditService _audit;
        private readonly AuthService _auth;

        public SaleService(AppDbContext db, StockService stock, NumberService numbers, SettingsService settings, AuditService audit, AuthService auth)
        {
            _db = db; _stock = stock; _numbers = numbers; _settings = settings; _audit = audit; _auth = auth;
        }

        // ---------- Quote reservations (F-26) ----------

        private async Task Release(Sale quote)
        {
            foreach (var g in quote.Lines.Where(l => !l.IsService).GroupBy(l => l.ProductId))
            {
                var lvl = await _stock.Level(g.Key, quote.LocationId);
                lvl.Reserved = Math.Max(0, lvl.Reserved - g.Sum(l => l.StockUnits));
            }
        }

        private async Task ExpireInner()
        {
            var now = AppRuntime.Now;
            var due = await _db.Sales.Include(s => s.Lines)
                .Where(s => s.Status == SaleStatus.Quote && s.ExpiryDate < now).ToListAsync();
            if (due.Count == 0) return;
            foreach (var q in due)
            {
                await Release(q);
                q.Status = SaleStatus.QuoteExpired;
                _audit.Log("Quote", q.QuoteNo, "Expired");
            }
            await _db.SaveChangesAsync();
        }

        public Task ExpireQuotes() => PostingGate.Run(async () => { await ExpireInner(); return true; });

        public Task<bool> CancelQuote(int id) => PostingGate.Run(async () =>
        {
            var q = await _db.Sales.Include(s => s.Lines).FirstOrDefaultAsync(s => s.Id == id && s.Status == SaleStatus.Quote);
            if (q == null) return false;
            await Release(q);
            q.Status = SaleStatus.QuoteCancelled;
            _audit.Log("Quote", q.QuoteNo, "Cancelled");
            await _db.SaveChangesAsync();
            return true;
        });

        // ---------- Create quote or sale (F-26, F-27) ----------

        public Task<SaleResult> Save(SaleInput input, User user, bool isQuote) => PostingGate.Run(async () =>
        {
            var res = new SaleResult();
            var s = await _settings.Get();
            await ExpireInner();

            Sale quote = null;
            if (input.FromQuoteId.HasValue && !isQuote)
            {
                quote = await _db.Sales.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == input.FromQuoteId && x.Status == SaleStatus.Quote);
                if (quote == null) { res.Errors.Add("The quote was not found, has expired or was already converted."); return res; }
            }

            var (sale, newCustomer, products) = await Build(input, user, s, isQuote, quote, res);
            if (res.Errors.Count > 0) return res;

            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                if (newCustomer != null) { _db.Customers.Add(newCustomer); sale.Customer = newCustomer; }
                if (quote != null)
                {
                    await Release(quote);
                    quote.Status = SaleStatus.QuoteConverted;
                    sale.ConvertedFromQuoteId = quote.Id;
                }

                if (isQuote)
                {
                    sale.QuoteNo = await _numbers.Document("Q", "QUOTE");
                    sale.ExpiryDate = AppRuntime.Today.AddDays(s.QuoteExpiryDays);
                    foreach (var g in sale.Lines.Where(l => !l.IsService).GroupBy(l => l.ProductId))
                        (await _stock.Level(g.Key, sale.LocationId)).Reserved += g.Sum(l => l.StockUnits);
                    _db.Sales.Add(sale);
                    _audit.Log("Quote", sale.QuoteNo, "Created", null, AppRuntime.Money(sale.Total));
                    await _db.SaveChangesAsync();
                }
                else
                {
                    sale.ReceiptNo = await _numbers.Receipt(s);
                    var serialLines = new List<(SaleLine Line, List<string> Serials)>();
                    foreach (var line in sale.Lines.Where(l => !l.IsService))
                    {
                        await _stock.Post(line.ProductId, sale.LocationId, -line.StockUnits, MovementType.Sale, sale.ReceiptNo, "Sale to " + sale.BuyerName, user.Id);
                        var p = products[line.ProductId];
                        if (p.Type == ProductType.Tire)
                            line.DotCodes = await _stock.ConsumeDots(line.ProductId, sale.LocationId, line.StockUnits);
                        if (p.IsSerialized) serialLines.Add((line, SerialText.Parse(line.Serials)));
                    }
                    _db.Sales.Add(sale);
                    _audit.Log("Sale", sale.ReceiptNo, "Completed", null, AppRuntime.Money(sale.Total), sale.BuyerName);
                    await _db.SaveChangesAsync();

                    foreach (var (line, serials) in serialLines)
                    {
                        var units = await _db.Serials.Where(x => x.ProductId == line.ProductId && serials.Contains(x.Serial)).ToListAsync();
                        foreach (var u in units) { u.Status = SerialStatus.Sold; u.SaleId = sale.Id; u.LocationId = null; }
                    }
                    await _db.SaveChangesAsync();
                }
                await tx.CommitAsync();
                res.Sale = sale;
            }
            catch
            {
                await tx.RollbackAsync();
                _db.ChangeTracker.Clear();
                throw;
            }
            return res;
        });

        private async Task<(Sale, Customer, Dictionary<int, Product>)> Build(
            SaleInput input, User user, AppSetting s, bool isQuote, Sale fromQuote, SaleResult res)
        {
            var sale = new Sale
            {
                Status = isQuote ? SaleStatus.Quote : SaleStatus.Completed,
                Date = AppRuntime.Now, UserId = user.Id, TaxRatePct = s.TaxRatePct, LocationId = input.LocationId
            };

            var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == input.LocationId && l.IsActive);
            if (location == null) res.Errors.Add("Select a location.");

            // Buyer (F-28)
            Customer customer = null, newCustomer = null;
            var phone = input.BuyerPhone?.Trim();
            if (input.CustomerId.HasValue)
            {
                customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == input.CustomerId);
                if (customer == null) res.Errors.Add("The selected customer was not found.");
                else
                {
                    sale.CustomerId = customer.Id;
                    sale.BuyerName = customer.Name;
                    sale.BuyerPhone = string.IsNullOrWhiteSpace(phone) ? customer.Phone : phone;
                }
            }
            else
            {
                var name = input.BuyerName?.Trim();
                if (input.SaveCustomer)
                {
                    if (string.IsNullOrEmpty(name)) res.Errors.Add("Enter the buyer name to save a new customer.");
                    else
                    {
                        newCustomer = new Customer { Name = name, Phone = phone };
                        sale.BuyerName = name;
                        sale.BuyerPhone = phone;
                    }
                }
                else
                {
                    sale.BuyerName = string.IsNullOrEmpty(name) ? "Walk-in" : "Walk-in - " + name;
                    sale.BuyerPhone = phone;
                }
            }

            // Lines, with bundles expanded into their component lines (F-34)
            var wanted = input.Lines.Where(l => l.ProductId > 0 && l.Quantity > 0).ToList();
            if (wanted.Count == 0) res.Errors.Add("Add at least one item.");
            var ids = wanted.Select(l => l.ProductId).Distinct().ToList();
            var products = await _db.Products.Include(p => p.Brand)
                .Include(p => p.BundleItems).ThenInclude(b => b.Component).ThenInclude(c => c.Brand)
                .Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
            var allProducts = new Dictionary<int, Product>(products);
            var levelPct = customer?.PriceLevelDiscountPct ?? 0;

            void AddLine(Product p, int qty, int setSize, decimal listPrice, decimal disc, string serials)
            {
                var unit = AppRuntime.Round(listPrice * (1 - levelPct / 100));
                var line = new SaleLine
                {
                    ProductId = p.Id,
                    Description = (p.Brand != null ? p.Brand.Name + " " : "") + p.Name + (p.SizeText != null ? " " + p.SizeText : "") +
                                  (setSize > 1 ? " (sold as set of " + setSize + ")" : ""),
                    Quantity = qty, SetSize = setSize, UnitPrice = unit, UnitCost = p.Cost, DiscountPct = disc,
                    IsService = !p.IsStocked, Serials = serials
                };
                line.LineTotal = AppRuntime.Round(unit * line.StockUnits * (1 - disc / 100));
                sale.Lines.Add(line);
                allProducts[p.Id] = p;
            }

            foreach (var w in wanted)
            {
                if (!products.TryGetValue(w.ProductId, out var p) || !p.IsActive) { res.Errors.Add("A selected product is unavailable."); continue; }
                if (w.DiscountPct < 0 || w.DiscountPct > 100) { res.Errors.Add(p.Sku + ": discount must be between 0 and 100%."); continue; }
                if (w.SetSize != 1 && w.SetSize != 2 && w.SetSize != 4) { res.Errors.Add(p.Sku + ": set size must be 1, 2 or 4."); continue; }
                if (w.SetSize != 1 && p.Type != ProductType.Tire && p.Type != ProductType.Wheel) { res.Errors.Add(p.Sku + ": only tires and wheels can be sold in pairs or sets."); continue; }

                if (p.Type == ProductType.Bundle)
                {
                    if (p.BundleItems.Count == 0) { res.Errors.Add(p.Sku + ": the bundle has no components."); continue; }
                    var sum = p.BundleItems.Sum(i => i.Component.RetailPrice * i.Quantity);
                    var ratio = sum > 0 ? p.RetailPrice / sum : 1;
                    foreach (var item in p.BundleItems)
                    {
                        if (!item.Component.IsActive) { res.Errors.Add(item.Component.Sku + ": component is inactive."); continue; }
                        AddLine(item.Component, w.Quantity * item.Quantity, 1, item.Component.RetailPrice * ratio, w.DiscountPct, null);
                    }
                }
                else
                {
                    AddLine(p, w.Quantity, w.SetSize, p.RetailPrice, w.DiscountPct, w.Serials);
                }
            }

            // Stock check (F-27 step 2)
            if (location != null)
            {
                foreach (var g in sale.Lines.Where(l => !l.IsService).GroupBy(l => l.ProductId))
                {
                    var need = g.Sum(l => l.StockUnits);
                    var avail = await _stock.Available(g.Key, sale.LocationId);
                    if (fromQuote != null && fromQuote.LocationId == sale.LocationId)
                        avail += fromQuote.Lines.Where(l => !l.IsService && l.ProductId == g.Key).Sum(l => l.StockUnits);
                    if (need > avail && !location.AllowNegativeStock)
                        res.Errors.Add(allProducts[g.Key].Sku + ": " + need + " requested but only " + Math.Max(avail, 0) + " available at " + location.Name + ".");
                }
            }

            if (!isQuote && location != null)
            {
                var usedSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in sale.Lines.Where(l => !l.IsService && allProducts[l.ProductId].IsSerialized))
                {
                    var list = SerialText.Parse(line.Serials);
                    var sku = allProducts[line.ProductId].Sku;
                    if (list.Count != line.StockUnits) { res.Errors.Add(sku + ": enter exactly " + line.StockUnits + " serial number(s)."); continue; }
                    if (list.Any(x => !usedSerials.Add(x))) { res.Errors.Add(sku + ": a serial number is used twice."); continue; }
                    var found = await _db.Serials.Where(x => x.ProductId == line.ProductId && x.LocationId == sale.LocationId && list.Contains(x.Serial)).ToListAsync();
                    if (found.Count != list.Count || found.Any(x => !StockService.Sellable(x.Status)))
                        res.Errors.Add(sku + ": every serial number must be in stock at " + location.Name + ".");
                }
            }

            // Totals (F-27 step 4)
            var gross = sale.Lines.Sum(l => AppRuntime.Round(l.UnitPrice * l.StockUnits));
            var net = sale.Lines.Sum(l => l.LineTotal);
            sale.Subtotal = gross;
            sale.Discount = gross - net;
            sale.Tax = AppRuntime.Round(net * s.TaxRatePct / 100);
            sale.Total = net + sale.Tax;

            if (isQuote) return (sale, newCustomer, allProducts);

            // Approvals: discount limit (F-27 step 3) and margin check (F-33)
            if (user.Role != Role.Manager && sale.Lines.Any(l => l.DiscountPct > s.CounterDiscountLimitPct))
                res.ApprovalReasons.Add("A discount is above your limit of " + s.CounterDiscountLimitPct + "%.");
            foreach (var l in sale.Lines.Where(x => !x.IsService))
                if (l.UnitPrice * (1 - l.DiscountPct / 100) < l.UnitCost)
                    res.ApprovalReasons.Add(allProducts[l.ProductId].Sku + " is priced below cost.");
            var cost = sale.Lines.Where(l => !l.IsService).Sum(l => l.UnitCost * l.StockUnits);
            if (net > 0 && (net - cost) / net * 100 < s.MinMarginPct)
                res.ApprovalReasons.Add("The sale margin is under the minimum of " + s.MinMarginPct + "%.");

            if (res.ApprovalReasons.Count > 0 && res.Errors.Count == 0)
            {
                if (user.Role == Role.Manager) sale.ApprovedById = user.Id;
                else
                {
                    var mgr = await _auth.ValidateManager(input.ManagerUser, input.ManagerPassword);
                    if (mgr != null) sale.ApprovedById = mgr.Id;
                    else res.Errors.Add("Manager approval is required: " + string.Join(" ", res.ApprovalReasons));
                }
            }

            // Payment (F-27 step 5)
            var payments = input.Payments.Where(p => p.Amount != 0 || !string.IsNullOrWhiteSpace(p.Reference)).ToList();
            foreach (var p in payments)
            {
                if (!PaymentMethods.Contains(p.Method)) res.Errors.Add("Select a payment method.");
                if (p.Amount <= 0) res.Errors.Add("Payment amounts must be greater than 0.");
                sale.Payments.Add(new SalePayment { Method = p.Method, Amount = p.Amount, Reference = p.Reference });
            }
            sale.AmountPaid = sale.Payments.Sum(p => p.Amount);
            if (sale.AmountPaid < sale.Total) res.Errors.Add("Payment (" + AppRuntime.Money(sale.AmountPaid) + ") is less than the total (" + AppRuntime.Money(sale.Total) + ").");
            sale.Change = Math.Max(0, sale.AmountPaid - sale.Total);
            var methods = sale.Payments.Select(p => p.Method).Distinct().ToList();
            sale.PaymentMethod = methods.Count > 1 ? "Mixed" : methods.FirstOrDefault();

            return (sale, newCustomer, allProducts);
        }

        // ---------- Void (F-32) ----------

        public Task<List<string>> Void(int saleId, string reason, User manager) => PostingGate.Run(async () =>
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(reason)) errors.Add("Enter a reason.");
            var sale = await _db.Sales.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == saleId);
            if (sale == null || sale.Status != SaleStatus.Completed) errors.Add("Only completed sales can be voided.");
            if (errors.Count > 0) return errors;

            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                sale.CreditNoteNo = await _numbers.Document("CN", "CREDIT");
                foreach (var line in sale.Lines.Where(l => !l.IsService))
                {
                    await _stock.Post(line.ProductId, sale.LocationId, line.StockUnits, MovementType.Return,
                        sale.CreditNoteNo, "Void of " + sale.ReceiptNo, manager.Id);
                    await _stock.RestoreDots(line.ProductId, sale.LocationId, line.DotCodes);
                }
                var units = await _db.Serials.Where(x => x.SaleId == sale.Id).ToListAsync();
                foreach (var u in units) { u.Status = SerialStatus.Returned; u.LocationId = sale.LocationId; }
                sale.Status = SaleStatus.Voided;
                sale.VoidReason = reason.Trim();
                sale.VoidedById = manager.Id;
                sale.VoidedAt = AppRuntime.Now;
                _audit.Log("Sale", sale.ReceiptNo, "Voided", null, sale.CreditNoteNo, reason);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                _db.ChangeTracker.Clear();
                throw;
            }
            return errors;
        });
    }
}
