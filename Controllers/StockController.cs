using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public class StockRow
    {
        public Product Product { get; set; }
        public List<StockLevel> Levels { get; set; } = new List<StockLevel>();
        public List<StockDot> Dots { get; set; } = new List<StockDot>();
        public int OnHand => Levels.Sum(l => l.OnHand);
        public int Reserved => Levels.Sum(l => l.Reserved);
    }

    public class CountLineForm
    {
        public int Id { get; set; }
        public int? CountedQuantity { get; set; }
        public bool Recount { get; set; }
    }

    public class CountLineView
    {
        public StockCountLine Line { get; set; }
        public int Expected { get; set; }
        public int? Variance { get; set; }
        public decimal VarianceValue { get; set; }
    }

    public class StockController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly StockService _stock;
        private readonly ReceivingService _receiving;
        private readonly SaleService _sales;

        public StockController(AppDbContext db, StockService stock, ReceivingService receiving, SaleService sales)
        {
            _db = db; _stock = stock; _receiving = receiving; _sales = sales;
        }

        private async Task<SelectList> LocationList(int? selected = null) =>
            new SelectList(await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).ToListAsync(), "Id", "Name", selected);

        // ---------- F-14 Stock view ----------

        public async Task<IActionResult> Index(string q, int? locationId, ProductType? type, bool lowOnly = false, bool hideZero = true)
        {
            await _sales.ExpireQuotes();
            var query = _db.Products.Include(p => p.Brand).Where(p => p.IsActive && p.Type != ProductType.Service && p.Type != ProductType.Bundle);
            if (type.HasValue) query = query.Where(p => p.Type == type);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = "%" + q.Trim() + "%";
                query = query.Where(p => EF.Functions.Like(p.Sku, like) || EF.Functions.Like(p.Name, like) || EF.Functions.Like(p.Brand.Name, like) || p.Codes.Any(c => c.Code == q.Trim()));
            }
            var products = await query.OrderBy(p => p.Sku).Take(500).ToListAsync();
            var ids = products.Select(p => p.Id).ToList();
            var levels = await _db.StockLevels.Include(l => l.Location)
                .Where(l => ids.Contains(l.ProductId) && (!locationId.HasValue || l.LocationId == locationId)).ToListAsync();
            var dots = await _db.StockDots.Where(d => ids.Contains(d.ProductId) && d.Quantity > 0 && (!locationId.HasValue || d.LocationId == locationId))
                .OrderBy(d => d.SortKey).ToListAsync();
            var rows = products.Select(p => new StockRow
            {
                Product = p, Levels = levels.Where(l => l.ProductId == p.Id).ToList(), Dots = dots.Where(d => d.ProductId == p.Id).ToList()
            }).ToList();
            if (hideZero) rows = rows.Where(r => r.OnHand != 0 || r.Reserved != 0 || !string.IsNullOrWhiteSpace(q)).ToList();
            if (lowOnly) rows = rows.Where(r => r.Product.ReorderPoint > 0 && r.OnHand - r.Reserved <= r.Product.ReorderPoint).ToList();

            ViewBag.Q = q; ViewBag.Type = type; ViewBag.LowOnly = lowOnly; ViewBag.HideZero = hideZero;
            ViewBag.Locations = await LocationList(locationId);
            ViewBag.Locs = await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).ToListAsync();
            return View(rows);
        }

        // ---------- F-15 Movement history ----------

        public async Task<IActionResult> Movements(string sku, int? locationId, MovementType? type, DateTime? from, DateTime? to, bool csv = false)
        {
            var q = _db.Movements.Include(m => m.Product).Include(m => m.Location).Include(m => m.User).AsQueryable();
            if (!string.IsNullOrWhiteSpace(sku)) { var like = "%" + sku.Trim() + "%"; q = q.Where(m => EF.Functions.Like(m.Product.Sku, like)); }
            if (locationId.HasValue) q = q.Where(m => m.LocationId == locationId);
            if (type.HasValue) q = q.Where(m => m.Type == type);
            if (from.HasValue) { var f = from.Value.Date; q = q.Where(m => m.Date >= f); }
            if (to.HasValue) { var t = to.Value.Date.AddDays(1); q = q.Where(m => m.Date < t); }
            var rows = await q.OrderByDescending(m => m.Id).Take(csv ? 20000 : 300).ToListAsync();

            if (csv)
            {
                var sb = new StringBuilder("Date,SKU,Product,Location,Quantity,Type,Reference,User,Reason\r\n");
                foreach (var m in rows)
                    sb.AppendLine(string.Join(",", new[] { m.Date.ToString("yyyy-MM-dd HH:mm"), m.Product.Sku, m.Product.Name, m.Location.Name, m.Quantity.ToString(), m.Type.ToString(), m.Reference, m.User.UserName, m.Reason }
                        .Select(v => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"")));
                return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "movements.csv");
            }
            ViewBag.Sku = sku; ViewBag.Type = type; ViewBag.From = from; ViewBag.To = to;
            ViewBag.Locations = await LocationList(locationId);
            return View(rows);
        }

        // ---------- F-16 Transfer ----------

        [Perm(Permission.Transfer)]
        public async Task<IActionResult> Transfer()
        {
            ViewBag.Locations = await LocationList();
            return View();
        }

        [Perm(Permission.Transfer), HttpPost]
        public async Task<IActionResult> Transfer(string sku, int fromId, int toId, int quantity, string serials)
        {
            var p = await _receiving.FindProduct(sku);
            List<string> errors;
            if (p == null) errors = new List<string> { "SKU '" + sku + "' was not found." };
            else errors = await _stock.Transfer(p.Id, fromId, toId, quantity, serials, CurrentUserId);
            if (errors.Count == 0)
            {
                Success("Transferred " + quantity + " x " + p.Sku + ".");
                return RedirectToAction(nameof(Transfer));
            }
            foreach (var e in errors) ModelState.AddModelError("", e);
            ViewBag.Locations = await LocationList(fromId);
            ViewBag.Sku = sku; ViewBag.Qty = quantity; ViewBag.Serials = serials; ViewBag.ToId = toId;
            return View();
        }

        // ---------- F-17 Adjustments ----------

        public async Task<IActionResult> Adjustments(AdjustmentStatus? status)
        {
            var q = _db.Adjustments.Include(a => a.Product).Include(a => a.Location).Include(a => a.RequestedBy).AsQueryable();
            if (status.HasValue) q = q.Where(a => a.Status == status);
            ViewBag.Status = status;
            return View(await q.OrderByDescending(a => a.Id).Take(300).ToListAsync());
        }

        [Perm(Permission.PostAdjustment)]
        public async Task<IActionResult> NewAdjustment()
        {
            ViewBag.Locations = await LocationList();
            return View();
        }

        [Perm(Permission.PostAdjustment), HttpPost]
        public async Task<IActionResult> NewAdjustment(string sku, int locationId, int change, string reason, string note, string serials)
        {
            var p = await _receiving.FindProduct(sku);
            var errors = new List<string>();
            StockAdjustment adj = null;
            if (p == null) errors.Add("SKU '" + sku + "' was not found.");
            else (adj, errors) = await _stock.SubmitAdjustment(p.Id, locationId, change, reason, note, serials, CurrentUserId, User.IsManager());
            if (errors.Count == 0)
            {
                Success(adj.Status == AdjustmentStatus.Pending ? "Adjustment submitted for manager approval." : "Adjustment posted.");
                return RedirectToAction(nameof(Adjustments));
            }
            foreach (var e in errors) ModelState.AddModelError("", e);
            ViewBag.Locations = await LocationList(locationId);
            ViewBag.Sku = sku; ViewBag.Change = change; ViewBag.Reason = reason; ViewBag.Note = note; ViewBag.Serials = serials;
            return View();
        }

        [Perm(Permission.ManageAdmin), HttpPost]
        public async Task<IActionResult> Decide(int id, bool approve)
        {
            var errors = await _stock.Approve(id, CurrentUserId, approve);
            if (errors.Count == 0) Success(approve ? "Adjustment approved and posted." : "Adjustment rejected.");
            else Fail(string.Join(" ", errors));
            return RedirectToAction(nameof(Adjustments));
        }

        // ---------- F-18 Counts ----------

        public async Task<IActionResult> Counts()
        {
            ViewBag.Locations = await LocationList();
            return View(await _db.Counts.Include(c => c.Location).Include(c => c.Lines).OrderByDescending(c => c.Id).Take(100).ToListAsync());
        }

        [Perm(Permission.ManageAdmin), HttpPost]
        public async Task<IActionResult> StartCount(string name, int locationId, string scope, string scopeValue)
        {
            if (string.IsNullOrWhiteSpace(name)) { Fail("Enter a name for the count."); return RedirectToAction(nameof(Counts)); }
            var c = await _stock.StartCount(name.Trim(), locationId, scope, scopeValue, CurrentUserId);
            if (c.Lines.Count == 0) Success("Count started, but no products matched the scope.");
            return RedirectToAction(nameof(Count), new { id = c.Id });
        }

        [Perm(Permission.CountStock)]
        public async Task<IActionResult> Count(int id)
        {
            var c = await _db.Counts.Include(x => x.Location).Include(x => x.Lines).ThenInclude(l => l.Product).FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound();
            var since = await _stock.MovementsSince(c);
            var lines = c.Lines.OrderBy(l => l.Product.Sku).Select(l =>
            {
                var expected = l.SnapshotQuantity + (since.TryGetValue(l.ProductId, out var m) ? m : 0);
                return new CountLineView
                {
                    Line = l, Expected = expected,
                    Variance = l.CountedQuantity.HasValue ? l.CountedQuantity.Value - expected : (int?)null,
                    VarianceValue = l.CountedQuantity.HasValue ? AppRuntime.Round((l.CountedQuantity.Value - expected) * l.Product.Cost) : 0
                };
            }).ToList();
            ViewBag.Count = c;
            return View(lines);
        }

        [Perm(Permission.CountStock), HttpPost]
        public async Task<IActionResult> SaveCount(int id, List<CountLineForm> lines)
        {
            var c = await _db.Counts.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound();
            if (c.Status != CountStatus.Open) { Fail("This count is closed."); return RedirectToAction(nameof(Count), new { id }); }
            foreach (var f in lines ?? new List<CountLineForm>())
            {
                var line = c.Lines.FirstOrDefault(l => l.Id == f.Id);
                if (line == null) continue;
                if (f.CountedQuantity < 0) { Fail("Counted quantities cannot be negative."); return RedirectToAction(nameof(Count), new { id }); }
                line.CountedQuantity = f.CountedQuantity;
                line.Recount = f.Recount;
            }
            await _db.SaveChangesAsync();
            Success("Count saved.");
            return RedirectToAction(nameof(Count), new { id });
        }

        [Perm(Permission.ManageAdmin), HttpPost]
        public async Task<IActionResult> ApproveCount(int id)
        {
            var errors = await _stock.ApproveCount(id, CurrentUserId);
            if (errors.Count == 0) Success("Count approved. Variances were posted as adjustments.");
            else Fail(string.Join(" ", errors));
            return RedirectToAction(nameof(Count), new { id });
        }
    }
}
