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
    public class CartItem
    {
        public int Id { get; set; }
        public string Sku { get; set; }
        public string Text { get; set; }
        public decimal Price { get; set; }
        public bool Serialized { get; set; }
        public bool SetAllowed { get; set; }
        public bool Stocked { get; set; }
        public int Qty { get; set; }
        public int SetSize { get; set; }
        public decimal Disc { get; set; }
        public string Serials { get; set; }
    }

    public class SalesController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly SaleService _sales;
        private readonly SettingsService _settings;
        private readonly AuditService _audit;

        public SalesController(AppDbContext db, SaleService sales, SettingsService settings, AuditService audit)
        {
            _db = db; _sales = sales; _settings = settings; _audit = audit;
        }

        // ---------- F-26 / F-27 New sale or quote ----------

        [Perm(Permission.CreateSale)]
        public async Task<IActionResult> New(bool quote = false, int? quoteId = null)
        {
            var input = new SaleInput();
            if (quoteId.HasValue)
            {
                await _sales.ExpireQuotes();
                var q = await _db.Sales.Include(s => s.Lines).FirstOrDefaultAsync(s => s.Id == quoteId && s.Status == SaleStatus.Quote);
                if (q == null) { Fail("The quote was not found or has expired."); return RedirectToAction(nameof(Quotes)); }
                input.FromQuoteId = q.Id; input.CustomerId = q.CustomerId; input.LocationId = q.LocationId;
                input.BuyerName = q.CustomerId.HasValue ? null : q.BuyerName.Replace("Walk-in - ", "").Replace("Walk-in", ""); input.BuyerPhone = q.BuyerPhone;
                foreach (var l in q.Lines)
                    input.Lines.Add(new SaleLineInput { ProductId = l.ProductId, Quantity = l.Quantity, SetSize = l.SetSize, DiscountPct = l.DiscountPct, Serials = l.Serials });
            }
            return await Form(input, quote, null);
        }

        [Perm(Permission.CreateSale), HttpPost]
        public async Task<IActionResult> New(SaleInput input, bool isQuote)
        {
            var user = await _db.Users.FirstAsync(u => u.Id == CurrentUserId);
            input.Lines ??= new List<SaleLineInput>();
            input.Payments ??= new List<PaymentInput>();
            var res = await _sales.Save(input, user, isQuote);
            if (res.Sale != null)
            {
                Success(isQuote ? "Quote " + res.Sale.QuoteNo + " created. Stock is reserved until " + res.Sale.ExpiryDate?.ToString("yyyy-MM-dd") + "."
                                : "Sale completed. Receipt " + res.Sale.ReceiptNo + ".");
                return RedirectToAction(nameof(Details), new { id = res.Sale.Id });
            }
            return await Form(input, isQuote, res);
        }

        private async Task<IActionResult> Form(SaleInput input, bool isQuote, SaleResult result)
        {
            var s = await _settings.Get();
            var locations = await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).ToListAsync();
            if (input.LocationId == 0) input.LocationId = (locations.FirstOrDefault(l => l.Name == "Main Shop") ?? locations.First()).Id;
            ViewBag.Locations = new SelectList(locations, "Id", "Name", input.LocationId);
            ViewBag.IsQuote = isQuote;
            ViewBag.Result = result;
            ViewBag.Settings = s;
            ViewBag.IsManager = User.IsManager();
            Customer customer = input.CustomerId.HasValue ? await _db.Customers.FindAsync(input.CustomerId.Value) : null;
            ViewBag.Customer = customer;

            var ids = input.Lines.Select(l => l.ProductId).ToList();
            var products = await _db.Products.Include(p => p.Brand).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
            ViewBag.Cart = input.Lines.Where(l => products.ContainsKey(l.ProductId)).Select(l =>
            {
                var p = products[l.ProductId];
                return new CartItem
                {
                    Id = p.Id, Sku = p.Sku, Text = (p.Brand.Name + " " + p.Name + " " + p.SizeText).Trim(), Price = p.RetailPrice, Serialized = p.IsSerialized,
                    SetAllowed = p.Type == ProductType.Tire || p.Type == ProductType.Wheel, Stocked = p.IsStocked,
                    Qty = l.Quantity, SetSize = l.SetSize, Disc = l.DiscountPct, Serials = l.Serials
                };
            }).ToList();
            return View("New", input);
        }

        // ---------- F-31 Search, receipt, reprint ----------

        public async Task<IActionResult> Index(string receipt, string buyer, string phone, string sku, DateTime? from, DateTime? to, SaleStatus? status)
        {
            var q = _db.Sales.Include(s => s.User).Where(s => s.ReceiptNo != null);
            if (!string.IsNullOrWhiteSpace(receipt)) { var like = "%" + receipt.Trim() + "%"; q = q.Where(s => EF.Functions.Like(s.ReceiptNo, like)); }
            if (!string.IsNullOrWhiteSpace(buyer)) { var like = "%" + buyer.Trim() + "%"; q = q.Where(s => EF.Functions.Like(s.BuyerName, like)); }
            if (!string.IsNullOrWhiteSpace(phone)) { var like = "%" + phone.Trim() + "%"; q = q.Where(s => EF.Functions.Like(s.BuyerPhone, like)); }
            if (!string.IsNullOrWhiteSpace(sku)) { var like = "%" + sku.Trim() + "%"; q = q.Where(s => s.Lines.Any(l => EF.Functions.Like(l.Product.Sku, like))); }
            if (from.HasValue) { var f = from.Value.Date; q = q.Where(s => s.Date >= f); }
            if (to.HasValue) { var t = to.Value.Date.AddDays(1); q = q.Where(s => s.Date < t); }
            if (status.HasValue) q = q.Where(s => s.Status == status);
            ViewBag.F = new { receipt, buyer, phone, sku, from, to, status };
            return View(await q.OrderByDescending(s => s.Id).Take(200).ToListAsync());
        }

        public async Task<IActionResult> Details(int id, bool copy = false)
        {
            var s = await _db.Sales.Include(x => x.Lines).ThenInclude(l => l.Product).Include(x => x.Payments)
                .Include(x => x.User).Include(x => x.Location).FirstOrDefaultAsync(x => x.Id == id);
            if (s == null) return NotFound();
            ViewBag.Shop = await _settings.Get();
            ViewBag.Copy = copy;
            return View(s);
        }

        [HttpPost]
        public async Task<IActionResult> Reprint(int id)
        {
            var s = await _db.Sales.FirstOrDefaultAsync(x => x.Id == id);
            if (s == null) return NotFound();
            _audit.Log("Sale", s.ReceiptNo ?? s.QuoteNo, "Reprinted");
            await _db.SaveChangesAsync();
            return RedirectToAction(nameof(Details), new { id, copy = true });
        }

        [Perm(Permission.VoidReceipt), HttpPost]
        public async Task<IActionResult> Void(int id, string reason)
        {
            var manager = await _db.Users.FirstAsync(u => u.Id == CurrentUserId);
            var errors = await _sales.Void(id, reason, manager);
            if (errors.Count == 0) Success("Sale voided. A credit note was issued and stock was restored.");
            else Fail(string.Join(" ", errors));
            return RedirectToAction(nameof(Details), new { id });
        }

        // ---------- F-26 Quotes ----------

        public async Task<IActionResult> Quotes(bool all = false)
        {
            await _sales.ExpireQuotes();
            var q = _db.Sales.Include(s => s.User).Where(s => s.QuoteNo != null);
            if (!all) q = q.Where(s => s.Status == SaleStatus.Quote);
            ViewBag.All = all;
            return View(await q.OrderByDescending(s => s.Id).Take(200).ToListAsync());
        }

        [Perm(Permission.CreateSale), HttpPost]
        public async Task<IActionResult> CancelQuote(int id)
        {
            if (await _sales.CancelQuote(id)) Success("Quote cancelled and stock released.");
            else Fail("The quote could not be cancelled.");
            return RedirectToAction(nameof(Quotes));
        }
    }
}
