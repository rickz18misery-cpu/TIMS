using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public class ProductRow
    {
        public Product Product { get; set; }
        public List<StockLevel> Levels { get; set; } = new List<StockLevel>();
        public int Available => Levels.Sum(l => l.OnHand - l.Reserved);
    }

    public class ProductSearch
    {
        public string Q { get; set; }
        public ProductType? Type { get; set; }
        public int? BrandId { get; set; }
        public string Size { get; set; }
        public Season? Season { get; set; }
        public decimal? Diameter { get; set; }
        public string Pcd { get; set; }
        public decimal? MinPrice { get; set; }
        public decimal? MaxPrice { get; set; }
        public bool InStockOnly { get; set; }
        public bool ShowInactive { get; set; }
    }

    public class ProductsController : BaseController
    {
        public static readonly string[] Categories = { "Valves", "Brakes", "Filters", "Wipers", "Batteries", "Oil and fluids", "Lighting", "Accessories", "Other" };
        public static readonly string[] SpeedRatings = { "L", "M", "N", "P", "Q", "R", "S", "T", "U", "H", "V", "W", "Y", "Z" };
        public static readonly string[] Uoms = { "Piece", "Set", "Liter", "Kit", "Box" };

        private readonly AppDbContext _db;
        private readonly NumberService _numbers;
        private readonly AuditService _audit;
        private readonly SettingsService _settings;

        public ProductsController(AppDbContext db, NumberService numbers, AuditService audit, SettingsService settings)
        {
            _db = db; _numbers = numbers; _audit = audit; _settings = settings;
        }

        // ---------- F-04 Catalog search ----------

        public async Task<IActionResult> Index(ProductSearch f)
        {
            var query = _db.Products.Include(p => p.Brand).Include(p => p.Codes).AsQueryable();
            if (!f.ShowInactive) query = query.Where(p => p.IsActive);
            if (f.Type.HasValue) query = query.Where(p => p.Type == f.Type);
            if (f.BrandId.HasValue) query = query.Where(p => p.BrandId == f.BrandId);
            if (f.Season.HasValue) query = query.Where(p => p.Season == f.Season);
            if (f.Diameter.HasValue) query = query.Where(p => p.WheelDiameter == f.Diameter);
            if (!string.IsNullOrWhiteSpace(f.Pcd)) { var pcdLike = "%" + f.Pcd.Trim() + "%"; query = query.Where(p => EF.Functions.Like(p.Pcd, pcdLike)); }
            if (f.MinPrice.HasValue) query = query.Where(p => p.RetailPrice >= f.MinPrice);
            if (f.MaxPrice.HasValue) query = query.Where(p => p.RetailPrice <= f.MaxPrice);
            if (!string.IsNullOrWhiteSpace(f.Size))
            {
                var m = Regex.Match(f.Size, @"(\d{3})\D*(\d{2})\D*(\d{2})");
                if (m.Success)
                {
                    int w = int.Parse(m.Groups[1].Value), a = int.Parse(m.Groups[2].Value), r = int.Parse(m.Groups[3].Value);
                    query = query.Where(p => p.TireWidth == w && p.TireAspect == a && p.TireRim == r);
                }
            }
            if (!string.IsNullOrWhiteSpace(f.Q))
            {
                var like = "%" + f.Q.Trim() + "%";
                query = query.Where(p => EF.Functions.Like(p.Sku, like) || EF.Functions.Like(p.Name, like) || EF.Functions.Like(p.PartNumber, like) ||
                                         EF.Functions.Like(p.Brand.Name, like) || p.Codes.Any(c => EF.Functions.Like(c.Code, like)));
            }
            var products = await query.OrderBy(p => p.Sku).Take(300).ToListAsync();
            var ids = products.Select(p => p.Id).ToList();
            var levels = await _db.StockLevels.Include(l => l.Location).Where(l => ids.Contains(l.ProductId)).ToListAsync();
            var rows = products.Select(p => new ProductRow { Product = p, Levels = levels.Where(l => l.ProductId == p.Id).ToList() }).ToList();
            if (f.InStockOnly) rows = rows.Where(r => r.Available > 0).ToList();

            // An exact SKU or barcode match opens the product straight away.
            if (!string.IsNullOrWhiteSpace(f.Q) && rows.Count == 1 &&
                (rows[0].Product.Sku.Equals(f.Q.Trim(), StringComparison.OrdinalIgnoreCase) || rows[0].Product.Codes.Any(c => c.Code == f.Q.Trim())))
                return RedirectToAction(nameof(Details), new { id = rows[0].Product.Id });

            ViewBag.Brands = new SelectList(await _db.Brands.Where(b => b.IsActive).OrderBy(b => b.Name).ToListAsync(), "Id", "Name", f.BrandId);
            ViewBag.Filter = f;
            return View(rows);
        }

        // ---------- F-05 Vehicle fitment search ----------

        public async Task<IActionResult> Fitment(string make, string model, int? year)
        {
            ViewBag.Make = make; ViewBag.Model = model; ViewBag.Year = year;
            var rows = new List<VehicleFitment>();
            if (!string.IsNullOrWhiteSpace(make) || !string.IsNullOrWhiteSpace(model))
            {
                var q = _db.Fitments.Include(f => f.Product).ThenInclude(p => p.Brand).Where(f => f.Product.IsActive);
                if (!string.IsNullOrWhiteSpace(make)) { var mk = "%" + make.Trim() + "%"; q = q.Where(f => EF.Functions.Like(f.Make, mk)); }
                if (!string.IsNullOrWhiteSpace(model)) { var md = "%" + model.Trim() + "%"; q = q.Where(f => EF.Functions.Like(f.Model, md)); }
                if (year.HasValue) q = q.Where(f => f.YearFrom <= year && f.YearTo >= year);
                rows = await q.OrderBy(f => f.Make).ThenBy(f => f.Model).ToListAsync();
            }
            ViewBag.Makes = await _db.Fitments.Select(f => f.Make).Distinct().OrderBy(x => x).ToListAsync();
            return View(rows);
        }

        // ---------- JSON lookup used by pickers ----------

        [HttpGet]
        public async Task<IActionResult> Lookup(string q, int? locationId)
        {
            if (string.IsNullOrWhiteSpace(q)) return Json(new object[0]);
            q = q.Trim();
            var like = "%" + q + "%";
            var products = await _db.Products.Include(p => p.Brand)
                .Where(p => p.IsActive && (EF.Functions.Like(p.Sku, like) || EF.Functions.Like(p.Name, like) || EF.Functions.Like(p.PartNumber, like) ||
                                           EF.Functions.Like(p.Brand.Name, like) || p.Codes.Any(c => c.Code == q)))
                .OrderBy(p => p.Sku).Take(15).ToListAsync();
            var ids = products.Select(p => p.Id).ToList();
            var levels = await _db.StockLevels.Where(l => ids.Contains(l.ProductId) && (!locationId.HasValue || l.LocationId == locationId)).ToListAsync();
            return Json(products.Select(p => new
            {
                id = p.Id, sku = p.Sku, type = p.Type.ToString(), serialized = p.IsSerialized,
                text = (p.Brand.Name + " " + p.Name + " " + p.SizeText).Trim(),
                price = p.RetailPrice, stocked = p.IsStocked,
                available = levels.Where(l => l.ProductId == p.Id).Sum(l => l.OnHand - l.Reserved),
                setAllowed = p.Type == ProductType.Tire || p.Type == ProductType.Wheel
            }));
        }

        // ---------- Details, alternatives (F-06) ----------

        public async Task<IActionResult> Details(int id)
        {
            var p = await _db.Products.Include(x => x.Brand).Include(x => x.Codes)
                .Include(x => x.BundleItems).ThenInclude(b => b.Component)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (p == null) return NotFound();
            var row = new ProductRow
            {
                Product = p,
                Levels = await _db.StockLevels.Include(l => l.Location).Where(l => l.ProductId == id).ToListAsync()
            };
            ViewBag.Dots = await _db.StockDots.Where(d => d.ProductId == id && d.Quantity > 0).OrderBy(d => d.SortKey).ToListAsync();
            ViewBag.Locations = await _db.Locations.ToDictionaryAsync(l => l.Id, l => l.Name);
            ViewBag.Fitments = await _db.Fitments.Where(f => f.ProductId == id).OrderBy(f => f.Make).ToListAsync();
            ViewBag.History = await _db.AuditLogs.Where(a => a.Entity == "Product" && a.EntityId == p.Sku).OrderByDescending(a => a.Date).Take(20).ToListAsync();
            ViewBag.Warranty = p.WarrantyMonths ?? p.Brand.DefaultWarrantyMonths;
            ViewBag.Serials = p.IsSerialized
                ? await _db.Serials.Where(s => s.ProductId == id).OrderBy(s => s.Serial).Take(200).ToListAsync()
                : new List<SerialUnit>();
            if (p.IsStocked && row.Available <= 0)
                ViewBag.Alternatives = await Alternatives(p);
            if (p.Type == ProductType.Bundle)
                ViewBag.Components = await _db.Products.Where(x => x.IsActive && x.Type != ProductType.Bundle).OrderBy(x => x.Sku).ToListAsync();
            return View(row);
        }

        private async Task<List<ProductRow>> Alternatives(Product p)
        {
            var q = _db.Products.Include(x => x.Brand).Where(x => x.IsActive && x.Id != p.Id && x.BrandId != p.BrandId && x.Type == p.Type);
            if (p.Type == ProductType.Tire)
            {
                var w = p.TireWidth; var a = p.TireAspect; var r = p.TireRim;
                q = q.Where(x => x.TireWidth == w && x.TireAspect == a && x.TireRim == r);
            }
            else if (p.Type == ProductType.Wheel)
            {
                var d = p.WheelDiameter; var pcd = p.Pcd;
                q = q.Where(x => x.WheelDiameter == d && x.Pcd == pcd);
            }
            else
            {
                var c = p.Category;
                q = q.Where(x => x.Category == c);
            }
            var list = await q.Take(50).ToListAsync();
            var ids = list.Select(x => x.Id).ToList();
            var levels = await _db.StockLevels.Include(l => l.Location).Where(l => ids.Contains(l.ProductId)).ToListAsync();
            return list.Select(x => new ProductRow { Product = x, Levels = levels.Where(l => l.ProductId == x.Id).ToList() })
                .Where(r => r.Available > 0).ToList();
        }

        // ---------- F-01 / F-02 Create and edit ----------

        [Perm(Permission.EditCatalog)]
        public async Task<IActionResult> Create(ProductType type = ProductType.Tire)
        {
            var p = new Product { Type = type };
            await Lists(p);
            return View("Form", p);
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> Create(Product input)
        {
            var errors = new List<string>();
            var brand = await _db.Brands.FirstOrDefaultAsync(b => b.Id == input.BrandId && b.IsActive);
            if (brand == null) errors.Add("Select an active brand.");
            Normalize(input);
            Validate(input, errors);

            if (!User.Has(Permission.ViewCost)) input.Cost = 0;
            if (input.MarginPct == null && brand != null)
                input.MarginPct = input.Type == ProductType.Tire ? brand.MarginTire : input.Type == ProductType.Wheel ? brand.MarginWheel : brand.MarginPart;
            input.PreferredSupplierId ??= brand?.PreferredSupplierId;
            if (input.RetailPrice == 0 && input.Cost > 0 && input.MarginPct.HasValue && input.MarginPct < 100)
                input.RetailPrice = AppRuntime.Round(input.Cost / (1 - input.MarginPct.Value / 100));
            input.LastCost = input.Cost;

            if (errors.Count == 0)
            {
                var saved = await PostingGate.Run(async () =>
                {
                    if (string.IsNullOrWhiteSpace(input.Sku))
                    {
                        var prefix = input.Type switch { ProductType.Tire => "TIR", ProductType.Wheel => "WHL", ProductType.Part => "PRT", ProductType.Service => "SVC", _ => "BND" };
                        string sku;
                        do { sku = prefix + "-" + (await _numbers.Take("SKU", 0)).ToString("D6"); }
                        while (await _db.Products.AnyAsync(x => x.Sku == sku));
                        input.Sku = sku;
                        await _db.SaveChangesAsync();
                    }
                    else if (await _db.Products.AnyAsync(x => x.Sku == input.Sku))
                    {
                        errors.Add("SKU " + input.Sku + " already exists.");
                        return false;
                    }
                    input.Id = 0;
                    _db.Products.Add(input);
                    _audit.Log("Product", input.Sku, "Created", null, AppRuntime.Money(input.RetailPrice));
                    await _db.SaveChangesAsync();
                    return true;
                });
                if (saved)
                {
                    Success("Product " + input.Sku + " created.");
                    return RedirectToAction(nameof(Details), new { id = input.Id });
                }
            }
            foreach (var e in errors) ModelState.AddModelError("", e);
            await Lists(input);
            return View("Form", input);
        }

        [Perm(Permission.EditCatalog)]
        public async Task<IActionResult> Edit(int id)
        {
            var p = await _db.Products.FindAsync(id);
            if (p == null) return NotFound();
            await Lists(p);
            return View("Form", p);
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> Edit(int id, Product input)
        {
            var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == id);
            if (p == null) return NotFound();
            var errors = new List<string>();
            input.Type = p.Type;
            input.Sku = p.Sku;
            Normalize(input);
            Validate(input, errors);
            if (!await _db.Brands.AnyAsync(b => b.Id == input.BrandId)) errors.Add("Select a brand.");

            if (errors.Count > 0)
            {
                foreach (var e in errors) ModelState.AddModelError("", e);
                input.Id = id;
                await Lists(input);
                return View("Form", input);
            }

            var cost = User.Has(Permission.ViewCost) ? input.Cost : p.Cost;
            if (p.RetailPrice != input.RetailPrice)
                _audit.Log("Product", p.Sku, "Retail price changed", p.RetailPrice.ToString("0.00"), input.RetailPrice.ToString("0.00"));
            if (p.Cost != cost)
                _audit.Log("Product", p.Sku, "Cost changed", p.Cost.ToString("0.00"), cost.ToString("0.00"));

            p.BrandId = input.BrandId; p.Name = input.Name; p.TireWidth = input.TireWidth; p.TireAspect = input.TireAspect; p.TireRim = input.TireRim;
            p.LoadIndex = input.LoadIndex; p.SpeedRating = input.SpeedRating; p.Season = input.Season;
            p.WheelDiameter = input.WheelDiameter; p.WheelWidth = input.WheelWidth; p.Pcd = input.Pcd; p.WheelOffset = input.WheelOffset; p.CenterBore = input.CenterBore;
            p.Category = input.Category; p.PartNumber = input.PartNumber; p.Uom = input.Uom; p.Cost = cost; p.RetailPrice = input.RetailPrice;
            p.MarginPct = input.MarginPct; p.PreferredSupplierId = input.PreferredSupplierId;
            p.ReorderPoint = input.ReorderPoint; p.ReorderQuantity = input.ReorderQuantity; p.WarrantyMonths = input.WarrantyMonths;
            p.IsSerialized = input.IsSerialized; p.IsActive = input.IsActive;
            await _db.SaveChangesAsync();
            Success("Product saved.");
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> SetActive(int id, bool active)
        {
            var p = await _db.Products.FindAsync(id);
            if (p == null) return NotFound();
            p.IsActive = active;
            _audit.Log("Product", p.Sku, active ? "Activated" : "Deactivated");
            await _db.SaveChangesAsync();
            Success("Product " + (active ? "activated." : "deactivated. It is hidden from sales and purchasing."));
            return RedirectToAction(nameof(Details), new { id });
        }

        private static void Normalize(Product p)
        {
            p.Sku = p.Sku?.Trim();
            p.Name = p.Name?.Trim();
            if (p.Type != ProductType.Tire) { p.TireWidth = p.TireAspect = p.TireRim = null; p.LoadIndex = p.SpeedRating = null; p.Season = null; }
            if (p.Type != ProductType.Wheel) { p.WheelDiameter = p.WheelWidth = p.CenterBore = null; p.Pcd = null; p.WheelOffset = null; }
            if (p.Type != ProductType.Part) { p.Category = null; p.PartNumber = null; }
            if (!p.IsStocked) { p.IsSerialized = false; p.ReorderPoint = 0; p.ReorderQuantity = 0; }
            if (p.Uom == null) p.Uom = "Piece";
        }

        private static void Validate(Product p, List<string> e)
        {
            if (!string.IsNullOrEmpty(p.Sku) && (p.Sku.Length > 30 || p.Sku.Any(char.IsWhiteSpace))) e.Add("SKU must be up to 30 characters with no spaces.");
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100) e.Add("Model / name is required (up to 100 characters).");
            if (p.Type == ProductType.Tire)
            {
                if (!p.TireWidth.HasValue || p.TireWidth < 125 || p.TireWidth > 355) e.Add("Tire width must be 125 to 355.");
                if (!p.TireAspect.HasValue || p.TireAspect < 25 || p.TireAspect > 80) e.Add("Aspect ratio must be 25 to 80.");
                if (!p.TireRim.HasValue || p.TireRim < 10 || p.TireRim > 26) e.Add("Rim size must be 10 to 26.");
            }
            if (p.Type == ProductType.Wheel)
            {
                if (!p.WheelDiameter.HasValue || p.WheelDiameter < 10 || p.WheelDiameter > 26) e.Add("Wheel diameter must be 10 to 26.");
                if (!p.WheelWidth.HasValue || p.WheelWidth < 3 || p.WheelWidth > 14) e.Add("Wheel width must be 3 to 14.");
                if (string.IsNullOrWhiteSpace(p.Pcd) || !Regex.IsMatch(p.Pcd.Trim(), @"^\d{1,2}x\d{2,3}(\.\d)?$", RegexOptions.IgnoreCase)) e.Add("PCD is required, for example 5x112.");
                if (!p.WheelOffset.HasValue || p.WheelOffset < -100 || p.WheelOffset > 150) e.Add("Offset must be -100 to 150.");
                if (p.CenterBore.HasValue && (p.CenterBore < 40 || p.CenterBore > 140)) e.Add("Center bore must be 40 to 140.");
            }
            if (p.Type == ProductType.Part)
            {
                if (string.IsNullOrWhiteSpace(p.Category) || !Categories.Contains(p.Category)) e.Add("Select a part category.");
                if (string.IsNullOrWhiteSpace(p.PartNumber)) e.Add("Part number is required.");
            }
            if (p.Cost < 0 || p.RetailPrice < 0) e.Add("Cost and retail price must be zero or more.");
            if (p.ReorderPoint < 0 || p.ReorderQuantity < 0) e.Add("Reorder point and quantity must be whole numbers, zero or more.");
            if (p.WarrantyMonths < 0) e.Add("Warranty months must be zero or more.");
            if (p.MarginPct < 0 || p.MarginPct >= 100) e.Add("Margin must be 0 to under 100%.");
        }

        private async Task Lists(Product p)
        {
            ViewBag.Brands = new SelectList(await _db.Brands.Where(b => b.IsActive || b.Id == p.BrandId).OrderBy(b => b.Name).ToListAsync(), "Id", "Name", p.BrandId);
            ViewBag.Suppliers = new SelectList(await _db.Suppliers.Where(s => s.IsActive).OrderBy(s => s.Name).ToListAsync(), "Id", "Name", p.PreferredSupplierId);
            ViewBag.BrandDefaults = await _db.Brands.Select(b => new { b.Id, b.MarginTire, b.MarginWheel, b.MarginPart, b.PreferredSupplierId }).ToListAsync();
        }

        // ---------- F-03 Codes, fitment, bundle components ----------

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> AddCode(int id, CodeKind kind, string code)
        {
            code = code?.Trim();
            if (string.IsNullOrEmpty(code) || code.Length > 60) Fail("Enter a code up to 60 characters.");
            else if (await _db.ProductCodes.AnyAsync(c => c.Code == code)) Fail("Code " + code + " is already used by another product.");
            else if (await _db.Products.AnyAsync(p => p.Sku == code && p.Id != id)) Fail("Code " + code + " matches another product's SKU.");
            else
            {
                _db.ProductCodes.Add(new ProductCode { ProductId = id, Kind = kind, Code = code });
                await _db.SaveChangesAsync();
                Success("Code added.");
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> RemoveCode(int id, int codeId)
        {
            var c = await _db.ProductCodes.FirstOrDefaultAsync(x => x.Id == codeId && x.ProductId == id);
            if (c != null) { _db.ProductCodes.Remove(c); await _db.SaveChangesAsync(); }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> AddFitment(int id, string make, string model, int yearFrom, int yearTo)
        {
            if (string.IsNullOrWhiteSpace(make) || string.IsNullOrWhiteSpace(model) || yearFrom < 1950 || yearTo < yearFrom || yearTo > 2100)
                Fail("Enter make, model and a valid year range.");
            else
            {
                _db.Fitments.Add(new VehicleFitment { ProductId = id, Make = make.Trim(), Model = model.Trim(), YearFrom = yearFrom, YearTo = yearTo });
                await _db.SaveChangesAsync();
                Success("Fitment added.");
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> RemoveFitment(int id, int fitmentId)
        {
            var f = await _db.Fitments.FirstOrDefaultAsync(x => x.Id == fitmentId && x.ProductId == id);
            if (f != null) { _db.Fitments.Remove(f); await _db.SaveChangesAsync(); }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> AddBundleItem(int id, int componentId, int quantity)
        {
            var bundle = await _db.Products.FirstOrDefaultAsync(p => p.Id == id && p.Type == ProductType.Bundle);
            var comp = await _db.Products.FirstOrDefaultAsync(p => p.Id == componentId && p.Type != ProductType.Bundle);
            if (bundle == null || comp == null || quantity < 1) Fail("Select a component and a quantity of at least 1.");
            else
            {
                _db.BundleItems.Add(new BundleItem { BundleId = id, ComponentId = componentId, Quantity = quantity });
                await _db.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        [Perm(Permission.EditCatalog), HttpPost]
        public async Task<IActionResult> RemoveBundleItem(int id, int itemId)
        {
            var i = await _db.BundleItems.FirstOrDefaultAsync(x => x.Id == itemId && x.BundleId == id);
            if (i != null) { _db.BundleItems.Remove(i); await _db.SaveChangesAsync(); }
            return RedirectToAction(nameof(Details), new { id });
        }
    }
}
