using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public class PoLineForm
    {
        public string Sku { get; set; }
        public int Quantity { get; set; }
        public decimal? UnitCost { get; set; }
    }

    public class PoForm
    {
        public int Id { get; set; }
        public int SupplierId { get; set; }
        public DateTime? ExpectedDate { get; set; }
        public string Notes { get; set; }
        public List<PoLineForm> Lines { get; set; } = new List<PoLineForm>();
    }

    public class ReorderItem
    {
        public int ProductId { get; set; }
        public int SupplierId { get; set; }
        public int Quantity { get; set; }
        public bool Selected { get; set; }
    }

    public class ReorderRow
    {
        public Product Product { get; set; }
        public Supplier Supplier { get; set; }
        public int Available { get; set; }
        public int OnOrder { get; set; }
        public int Suggested { get; set; }
        public decimal UnitCost { get; set; }
    }

    [Perm(Permission.CreatePo, Permission.StockIn, Permission.ViewCost)]
    public class PurchasingController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly NumberService _numbers;
        private readonly AuditService _audit;
        private readonly ReceivingService _receiving;
        private readonly SettingsService _settings;

        public PurchasingController(AppDbContext db, NumberService numbers, AuditService audit, ReceivingService receiving, SettingsService settings)
        {
            _db = db; _numbers = numbers; _audit = audit; _receiving = receiving; _settings = settings;
        }

        // ---------- F-22 / F-24 List and details ----------

        public async Task<IActionResult> Index(PoStatus? status, int? supplierId)
        {
            var q = _db.PurchaseOrders.Include(o => o.Supplier).Include(o => o.Lines).AsQueryable();
            if (status.HasValue) q = q.Where(o => o.Status == status);
            if (supplierId.HasValue) q = q.Where(o => o.SupplierId == supplierId);
            ViewBag.Status = status; ViewBag.SupplierId = supplierId;
            ViewBag.Suppliers = new SelectList(await _db.Suppliers.OrderBy(s => s.Name).ToListAsync(), "Id", "Name", supplierId);
            return View(await q.OrderByDescending(o => o.OrderDate).ThenByDescending(o => o.Id).Take(300).ToListAsync());
        }

        public async Task<IActionResult> Details(int id)
        {
            var po = await Load(id);
            if (po == null) return NotFound();
            ViewBag.Receipts = await _db.StockReceipts.Where(r => r.PurchaseOrderId == id).OrderBy(r => r.Date).ToListAsync();
            return View(po);
        }

        public async Task<IActionResult> Print(int id)
        {
            var po = await Load(id);
            if (po == null) return NotFound();
            ViewBag.Shop = await _settings.Get();
            return View(po);
        }

        private Task<PurchaseOrder> Load(int id) =>
            _db.PurchaseOrders.Include(o => o.Supplier).Include(o => o.Lines).ThenInclude(l => l.Product).ThenInclude(p => p.Brand)
                .FirstOrDefaultAsync(o => o.Id == id);

        // ---------- F-22 Create and edit drafts ----------

        [Perm(Permission.CreatePo)]
        public async Task<IActionResult> Create(int? supplierId)
        {
            await Lists();
            return View("Form", new PoForm { SupplierId = supplierId ?? 0, ExpectedDate = AppRuntime.Today.AddDays(7) });
        }

        [Perm(Permission.CreatePo)]
        public async Task<IActionResult> Edit(int id)
        {
            var po = await Load(id);
            if (po == null) return NotFound();
            if (po.Status != PoStatus.Draft) { Fail("Only draft orders can be edited."); return RedirectToAction(nameof(Details), new { id }); }
            await Lists();
            ViewBag.Number = po.Number;
            return View("Form", new PoForm
            {
                Id = po.Id, SupplierId = po.SupplierId, ExpectedDate = po.ExpectedDate, Notes = po.Notes,
                Lines = po.Lines.Select(l => new PoLineForm { Sku = l.Product.Sku, Quantity = l.Quantity, UnitCost = l.UnitCost }).ToList()
            });
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> Save(PoForm input)
        {
            var errors = new List<string>();
            var supplier = await _db.Suppliers.FirstOrDefaultAsync(s => s.Id == input.SupplierId && s.IsActive);
            if (supplier == null) errors.Add("Select an active supplier.");
            var lines = (input.Lines ?? new List<PoLineForm>()).Where(l => !string.IsNullOrWhiteSpace(l.Sku) || l.Quantity != 0).ToList();
            if (lines.Count == 0) errors.Add("Add at least one line.");
            if (input.ExpectedDate.HasValue && input.ExpectedDate.Value.Date < AppRuntime.Today) errors.Add("Expected delivery date cannot be in the past.");

            PurchaseOrder po = null;
            if (input.Id != 0)
            {
                po = await _db.PurchaseOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.Id == input.Id);
                if (po == null) return NotFound();
                if (po.Status != PoStatus.Draft) errors.Add("Only draft orders can be edited.");
            }

            var built = new List<PurchaseOrderLine>();
            int n = 0;
            foreach (var l in lines)
            {
                n++;
                var p = await _receiving.FindProduct(l.Sku);
                if (p == null) { errors.Add("Line " + n + ": SKU '" + l.Sku + "' was not found."); continue; }
                if (!p.IsActive || !p.IsStocked) { errors.Add("Line " + n + " (" + p.Sku + "): product must be active and stocked."); continue; }
                if (l.Quantity <= 0) { errors.Add("Line " + n + " (" + p.Sku + "): quantity must be a whole number greater than 0."); continue; }
                if (l.UnitCost.HasValue && l.UnitCost < 0) { errors.Add("Line " + n + " (" + p.Sku + "): cost cannot be negative."); continue; }
                var cost = l.UnitCost ?? await DefaultCost(input.SupplierId, p);
                built.Add(new PurchaseOrderLine { ProductId = p.Id, Quantity = l.Quantity, UnitCost = cost });
            }
            if (built.GroupBy(b => b.ProductId).Any(g => g.Count() > 1)) errors.Add("A product appears on more than one line. Combine the quantities.");

            if (errors.Count > 0)
            {
                foreach (var e in errors) ModelState.AddModelError("", e);
                await Lists();
                ViewBag.Number = po?.Number;
                return View("Form", input);
            }

            if (po == null)
            {
                await PostingGate.Run(async () =>
                {
                    po = new PurchaseOrder
                    {
                        Number = await _numbers.Document("PO", "PO"), SupplierId = input.SupplierId, Status = PoStatus.Draft,
                        OrderDate = AppRuntime.Today, ExpectedDate = input.ExpectedDate?.Date, Notes = input.Notes, CreatedById = CurrentUserId, Lines = built
                    };
                    _db.PurchaseOrders.Add(po);
                    _audit.Log("PurchaseOrder", po.Number, "Created");
                    await _db.SaveChangesAsync();
                    return true;
                });
            }
            else
            {
                po.SupplierId = input.SupplierId; po.ExpectedDate = input.ExpectedDate?.Date; po.Notes = input.Notes;
                _db.PurchaseOrderLines.RemoveRange(po.Lines);
                po.Lines = built;
                _audit.Log("PurchaseOrder", po.Number, "Edited");
                await _db.SaveChangesAsync();
            }
            Success("Purchase order " + po.Number + " saved as draft.");
            return RedirectToAction(nameof(Details), new { id = po.Id });
        }

        private async Task<decimal> DefaultCost(int supplierId, Product p)
        {
            var prices = await _db.SupplierPrices.Where(x => x.SupplierId == supplierId && x.ProductId == p.Id).ToListAsync();
            var sp = prices.Where(x => x.ValidFrom <= AppRuntime.Today).OrderByDescending(x => x.ValidFrom).FirstOrDefault();
            if (sp != null) return sp.Cost;
            return p.LastCost > 0 ? p.LastCost : p.Cost;
        }

        private async Task Lists() =>
            ViewBag.Suppliers = new SelectList(await _db.Suppliers.Where(s => s.IsActive).OrderBy(s => s.Name).ToListAsync(), "Id", "Name");

        // ---------- F-24 Status changes ----------

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> Send(int id)
        {
            var po = await _db.PurchaseOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.Id == id);
            if (po == null) return NotFound();
            if (po.Status != PoStatus.Draft) Fail("Only draft orders can be sent.");
            else if (po.Lines.Count == 0) Fail("The order has no lines.");
            else
            {
                po.Status = PoStatus.Sent; po.SentAt = AppRuntime.Now;
                _audit.Log("PurchaseOrder", po.Number, "Sent");
                await _db.SaveChangesAsync();
                Success("Order marked as sent. Use Print or Email to give it to the supplier.");
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> Cancel(int id)
        {
            var po = await _db.PurchaseOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.Id == id);
            if (po == null) return NotFound();
            if (po.Status == PoStatus.Draft || (po.Status == PoStatus.Sent && User.IsManager() && po.Lines.All(l => l.ReceivedQuantity == 0)))
            {
                po.Status = PoStatus.Cancelled;
                _audit.Log("PurchaseOrder", po.Number, "Cancelled");
                await _db.SaveChangesAsync();
                Success("Order cancelled.");
            }
            else Fail("Sent orders can only be cancelled by a manager, and only before anything is received.");
            return RedirectToAction(nameof(Details), new { id });
        }

        // Closes a partly received order that will not be completed.
        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> Close(int id)
        {
            var po = await _db.PurchaseOrders.FirstOrDefaultAsync(o => o.Id == id);
            if (po == null) return NotFound();
            if (po.Status == PoStatus.PartiallyReceived && User.IsManager())
            {
                po.Status = PoStatus.Closed;
                _audit.Log("PurchaseOrder", po.Number, "Closed with outstanding quantities");
                await _db.SaveChangesAsync();
                Success("Order closed.");
            }
            else Fail("Only a manager can close a partly received order.");
            return RedirectToAction(nameof(Details), new { id });
        }

        // ---------- F-23 Reorder suggestions ----------

        [Perm(Permission.CreatePo)]
        public async Task<IActionResult> Reorder()
        {
            var products = await _db.Products.Include(p => p.Brand)
                .Where(p => p.IsActive && p.Type != ProductType.Service && p.Type != ProductType.Bundle && p.ReorderPoint > 0).ToListAsync();
            var ids = products.Select(p => p.Id).ToList();
            var levels = await _db.StockLevels.Where(l => ids.Contains(l.ProductId)).ToListAsync();
            var open = await _db.PurchaseOrderLines
                .Where(l => ids.Contains(l.ProductId) && _db.PurchaseOrders.Any(o => o.Id == l.PurchaseOrderId && (o.Status == PoStatus.Sent || o.Status == PoStatus.PartiallyReceived))).ToListAsync();
            var since = AppRuntime.Now.AddDays(-90);
            var sold = (await _db.Movements.Where(m => m.Type == MovementType.Sale && m.Date >= since && ids.Contains(m.ProductId)).ToListAsync())
                .GroupBy(m => m.ProductId).ToDictionary(g => g.Key, g => -g.Sum(m => m.Quantity));
            var suppliers = await _db.Suppliers.Where(s => s.IsActive).ToDictionaryAsync(s => s.Id);

            var rows = new List<ReorderRow>();
            foreach (var p in products)
            {
                var available = levels.Where(l => l.ProductId == p.Id).Sum(l => l.OnHand - l.Reserved);
                var onOrder = open.Where(l => l.ProductId == p.Id).Sum(l => l.Outstanding);
                if (available + onOrder > p.ReorderPoint) continue;
                var supplier = p.PreferredSupplierId.HasValue && suppliers.ContainsKey(p.PreferredSupplierId.Value) ? suppliers[p.PreferredSupplierId.Value] : null;
                var lead = supplier?.LeadTimeDays ?? 7;
                var avg = (int)Math.Ceiling((sold.ContainsKey(p.Id) ? Math.Max(0, sold[p.Id]) : 0) / 90.0 * lead);
                rows.Add(new ReorderRow
                {
                    Product = p, Supplier = supplier, Available = available, OnOrder = onOrder,
                    Suggested = Math.Max(Math.Max(p.ReorderQuantity, avg), 1),
                    UnitCost = supplier != null ? await DefaultCost(supplier.Id, p) : p.LastCost
                });
            }
            return View(rows.OrderBy(r => r.Supplier?.Name).ThenBy(r => r.Product.Sku).ToList());
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> CreateFromReorder(List<ReorderItem> items)
        {
            var chosen = (items ?? new List<ReorderItem>()).Where(i => i.Selected && i.Quantity > 0 && i.SupplierId > 0).ToList();
            if (chosen.Count == 0) { Fail("Select at least one product that has a supplier."); return RedirectToAction(nameof(Reorder)); }
            var created = new List<string>();
            foreach (var g in chosen.GroupBy(i => i.SupplierId))
            {
                var lines = new List<PurchaseOrderLine>();
                foreach (var i in g)
                {
                    var p = await _db.Products.FindAsync(i.ProductId);
                    if (p == null) continue;
                    lines.Add(new PurchaseOrderLine { ProductId = p.Id, Quantity = i.Quantity, UnitCost = await DefaultCost(g.Key, p) });
                }
                if (lines.Count == 0) continue;
                var supplier = await _db.Suppliers.FindAsync(g.Key);
                await PostingGate.Run(async () =>
                {
                    var po = new PurchaseOrder
                    {
                        Number = await _numbers.Document("PO", "PO"), SupplierId = g.Key, Status = PoStatus.Draft, OrderDate = AppRuntime.Today,
                        ExpectedDate = AppRuntime.Today.AddDays(supplier?.LeadTimeDays ?? 7), CreatedById = CurrentUserId, Lines = lines
                    };
                    _db.PurchaseOrders.Add(po);
                    _audit.Log("PurchaseOrder", po.Number, "Created from reorder suggestions");
                    await _db.SaveChangesAsync();
                    created.Add(po.Number);
                    return true;
                });
            }
            Success("Draft orders created: " + string.Join(", ", created) + ". Review and send them.");
            return RedirectToAction(nameof(Index), new { status = PoStatus.Draft });
        }
    }
}
