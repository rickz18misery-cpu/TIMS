using System;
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
    // ---------- F-08 to F-10 Brands ----------

    public class BrandsController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly AuditService _audit;
        public BrandsController(AppDbContext db, AuditService audit) { _db = db; _audit = audit; }

        public async Task<IActionResult> Index(bool showInactive = false)
        {
            ViewBag.ShowInactive = showInactive;
            ViewBag.Counts = await _db.Products.GroupBy(p => p.BrandId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
            var q = _db.Brands.Include(b => b.PreferredSupplier).AsQueryable();
            if (!showInactive) q = q.Where(b => b.IsActive);
            return View(await q.OrderBy(b => b.Name).ToListAsync());
        }

        [Perm(Permission.EditCatalog)]
        public async Task<IActionResult> Create() { await Lists(); return View("Form", new Brand()); }

        [Perm(Permission.EditCatalog)]
        public async Task<IActionResult> Edit(int id)
        {
            var b = await _db.Brands.FindAsync(id);
            if (b == null) return NotFound();
            await Lists();
            return View("Form", b);
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> Save(Brand input, string[] types)
        {
            input.Name = input.Name?.Trim();
            input.ProductTypes = string.Join(",", types ?? new string[0]);
            if (string.IsNullOrWhiteSpace(input.Name)) ModelState.AddModelError("", "Name is required.");
            else if (await _db.Brands.AnyAsync(b => b.Name == input.Name && b.Id != input.Id)) ModelState.AddModelError("", "A brand with this name already exists.");
            if (!ModelState.IsValid) { await Lists(); return View("Form", input); }

            if (input.Id == 0)
            {
                _db.Brands.Add(input);
                _audit.Log("Brand", input.Name, "Created");
            }
            else
            {
                var b = await _db.Brands.FindAsync(input.Id);
                if (b == null) return NotFound();
                if (b.Name != input.Name) _audit.Log("Brand", b.Id, "Renamed", b.Name, input.Name);
                b.Name = input.Name; b.ProductTypes = input.ProductTypes; b.PreferredSupplierId = input.PreferredSupplierId;
                b.MarginTire = input.MarginTire; b.MarginWheel = input.MarginWheel; b.MarginPart = input.MarginPart;
                b.DefaultWarrantyMonths = input.DefaultWarrantyMonths; b.IsActive = input.IsActive;
            }
            await _db.SaveChangesAsync();
            Success("Brand saved.");
            return RedirectToAction(nameof(Index));
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> SetActive(int id, bool active)
        {
            var b = await _db.Brands.FindAsync(id);
            if (b == null) return NotFound();
            b.IsActive = active;
            await _db.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> Merge(int fromId, int intoId)
        {
            if (fromId == intoId) { Fail("Choose two different brands."); return RedirectToAction(nameof(Index)); }
            var from = await _db.Brands.FindAsync(fromId);
            var into = await _db.Brands.FindAsync(intoId);
            if (from == null || into == null) return NotFound();
            var products = await _db.Products.Where(p => p.BrandId == fromId).ToListAsync();
            foreach (var p in products) p.BrandId = intoId;
            from.IsActive = false;
            _audit.Log("Brand", from.Name, "Merged", from.Name, into.Name, products.Count + " products moved");
            await _db.SaveChangesAsync();
            Success(products.Count + " products moved from " + from.Name + " to " + into.Name + ". " + from.Name + " is now inactive.");
            return RedirectToAction(nameof(Index));
        }

        private async Task Lists() =>
            ViewBag.Suppliers = new SelectList(await _db.Suppliers.Where(s => s.IsActive).OrderBy(s => s.Name).ToListAsync(), "Id", "Name");
    }

    // ---------- F-21 Suppliers ----------

    public class SuppliersController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly ReceivingService _receiving;
        public SuppliersController(AppDbContext db, ReceivingService receiving) { _db = db; _receiving = receiving; }

        public async Task<IActionResult> Index(bool showInactive = false)
        {
            ViewBag.ShowInactive = showInactive;
            var q = _db.Suppliers.AsQueryable();
            if (!showInactive) q = q.Where(s => s.IsActive);
            return View(await q.OrderBy(s => s.Name).ToListAsync());
        }

        [Perm(Permission.CreatePo)]
        public IActionResult Create() => View("Form", new Supplier());

        [Perm(Permission.CreatePo)]
        public async Task<IActionResult> Edit(int id)
        {
            var s = await _db.Suppliers.FindAsync(id);
            return s == null ? NotFound() : View("Form", s);
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> Save(Supplier input)
        {
            if (!ModelState.IsValid) return View("Form", input);
            if (input.Id == 0) _db.Suppliers.Add(input);
            else
            {
                var s = await _db.Suppliers.FindAsync(input.Id);
                if (s == null) return NotFound();
                s.Name = input.Name; s.ContactName = input.ContactName; s.Phone = input.Phone; s.Email = input.Email; s.Address = input.Address;
                s.LeadTimeDays = input.LeadTimeDays; s.PaymentTerms = input.PaymentTerms; s.Notes = input.Notes; s.IsActive = input.IsActive;
            }
            await _db.SaveChangesAsync();
            Success("Supplier saved.");
            return RedirectToAction(nameof(Index));
        }

        public async Task<IActionResult> Details(int id)
        {
            var s = await _db.Suppliers.FindAsync(id);
            if (s == null) return NotFound();
            ViewBag.Prices = await _db.SupplierPrices.Include(p => p.Product).Where(p => p.SupplierId == id).OrderBy(p => p.Product.Sku).ThenByDescending(p => p.ValidFrom).ToListAsync();
            ViewBag.Orders = await _db.PurchaseOrders.Where(o => o.SupplierId == id).OrderByDescending(o => o.OrderDate).Take(10).ToListAsync();
            return View(s);
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> AddPrice(int id, string sku, string supplierPartNo, decimal cost, DateTime? validFrom)
        {
            var p = await _receiving.FindProduct(sku);
            if (p == null || cost < 0) Fail("Enter a valid SKU and a cost of zero or more.");
            else
            {
                _db.SupplierPrices.Add(new SupplierPrice { SupplierId = id, ProductId = p.Id, SupplierPartNo = supplierPartNo, Cost = cost, ValidFrom = (validFrom ?? AppRuntime.Today).Date });
                await _db.SaveChangesAsync();
                Success("Price added.");
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.CreatePo), HttpPost]
        public async Task<IActionResult> RemovePrice(int id, int priceId)
        {
            var pr = await _db.SupplierPrices.FirstOrDefaultAsync(x => x.Id == priceId && x.SupplierId == id);
            if (pr != null) { _db.SupplierPrices.Remove(pr); await _db.SaveChangesAsync(); }
            return RedirectToAction(nameof(Details), new { id });
        }
    }

    // ---------- Locations ----------

    public class LocationsController : BaseController
    {
        private readonly AppDbContext _db;
        public LocationsController(AppDbContext db) { _db = db; }

        public async Task<IActionResult> Index() => View(await _db.Locations.OrderBy(l => l.Name).ToListAsync());

        [Perm(Permission.ManageAdmin), HttpPost]
        public async Task<IActionResult> Save(int id, string name, bool allowNegativeStock, bool isActive = true)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 60) { Fail("Enter a location name up to 60 characters."); return RedirectToAction(nameof(Index)); }
            if (await _db.Locations.AnyAsync(l => l.Name == name && l.Id != id)) { Fail("A location with this name already exists."); return RedirectToAction(nameof(Index)); }
            if (id == 0) _db.Locations.Add(new Location { Name = name, AllowNegativeStock = allowNegativeStock, IsActive = true });
            else
            {
                var l = await _db.Locations.FindAsync(id);
                if (l == null) return NotFound();
                l.Name = name; l.AllowNegativeStock = allowNegativeStock; l.IsActive = isActive;
            }
            await _db.SaveChangesAsync();
            Success("Location saved.");
            return RedirectToAction(nameof(Index));
        }
    }

    // ---------- F-28 Customers ----------

    public class CustomersController : BaseController
    {
        private readonly AppDbContext _db;
        public CustomersController(AppDbContext db) { _db = db; }

        public async Task<IActionResult> Index(string q)
        {
            var query = _db.Customers.AsQueryable();
            if (!string.IsNullOrWhiteSpace(q)) { var like = "%" + q.Trim() + "%"; query = query.Where(c => EF.Functions.Like(c.Name, like) || EF.Functions.Like(c.Phone, like)); }
            ViewBag.Q = q;
            return View(await query.OrderBy(c => c.Name).Take(200).ToListAsync());
        }

        [HttpGet]
        public async Task<IActionResult> Search(string q)
        {
            if (string.IsNullOrWhiteSpace(q)) return Json(new object[0]);
            var like = "%" + q.Trim() + "%";
            var list = await _db.Customers.Where(c => EF.Functions.Like(c.Name, like) || EF.Functions.Like(c.Phone, like)).OrderBy(c => c.Name).Take(10).ToListAsync();
            return Json(list.Select(c => new { id = c.Id, name = c.Name, phone = c.Phone, discount = c.PriceLevelDiscountPct }));
        }

        [Perm(Permission.CreateSale)]
        public IActionResult Create() => View("Form", new Customer());

        [Perm(Permission.CreateSale)]
        public async Task<IActionResult> Edit(int id)
        {
            var c = await _db.Customers.FindAsync(id);
            return c == null ? NotFound() : View("Form", c);
        }

        [Perm(Permission.CreateSale), HttpPost]
        public async Task<IActionResult> Save(Customer input)
        {
            if (!ModelState.IsValid) return View("Form", input);
            if (input.Id == 0)
            {
                if (!User.IsManager()) input.PriceLevelDiscountPct = 0;
                _db.Customers.Add(input);
            }
            else
            {
                var c = await _db.Customers.FindAsync(input.Id);
                if (c == null) return NotFound();
                c.Name = input.Name; c.Phone = input.Phone; c.Email = input.Email;
                if (User.IsManager()) c.PriceLevelDiscountPct = input.PriceLevelDiscountPct;
            }
            await _db.SaveChangesAsync();
            Success("Customer saved.");
            return RedirectToAction(nameof(Index));
        }
    }
}
