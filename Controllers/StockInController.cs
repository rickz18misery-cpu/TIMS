using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public class LabelModel
    {
        public string Title { get; set; }
        public string Size { get; set; }
        public string Sku { get; set; }
        public string Barcode { get; set; }
        public string Dot { get; set; }
        public string Serial { get; set; }
        public decimal Price { get; set; }
        public int Quantity { get; set; }
    }

    public class ImportRow
    {
        public int RowNo { get; set; }
        public string Sku { get; set; }
        public string SupplierName { get; set; }
        public string LocationName { get; set; }
        public string InvoiceNo { get; set; }
        public string Dot { get; set; }
        public string Serials { get; set; }
        public string Notes { get; set; }
        public int? Quantity { get; set; }
        public decimal? Cost { get; set; }
        public DateTime? Date { get; set; }
        public ReceiveInput Input { get; set; }
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public bool Posted { get; set; }
        public string Receipt { get; set; }
        public string Status => Errors.Count > 0 ? "Rejected" : Posted ? "Posted" : Warnings.Count > 0 ? "Warning" : "OK";
    }

    [Perm(Permission.StockIn)]
    public class StockInController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly ReceivingService _receiving;

        public StockInController(AppDbContext db, ReceivingService receiving) { _db = db; _receiving = receiving; }

        // ---------- Receipts list and details ----------

        public async Task<IActionResult> Index(string q)
        {
            var query = _db.StockReceipts.Include(r => r.Supplier).Include(r => r.User).Include(r => r.Lines).AsQueryable();
            if (!string.IsNullOrWhiteSpace(q)) { var like = "%" + q.Trim() + "%"; query = query.Where(r => EF.Functions.Like(r.InvoiceNo, like) || EF.Functions.Like(r.Number, like)); }
            ViewBag.Q = q;
            return View(await query.OrderByDescending(r => r.Id).Take(200).ToListAsync());
        }

        public async Task<IActionResult> Details(int id)
        {
            var r = await _db.StockReceipts.Include(x => x.Supplier).Include(x => x.User).Include(x => x.PurchaseOrder)
                .Include(x => x.Lines).ThenInclude(l => l.Product).Include(x => x.Lines).ThenInclude(l => l.Location)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound();
            return View(r);
        }

        public async Task<IActionResult> Labels(int id, string mode = "unit")
        {
            var r = await _db.StockReceipts.Include(x => x.Lines).ThenInclude(l => l.Product).ThenInclude(p => p.Codes)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound();
            var labels = new List<LabelModel>();
            foreach (var l in r.Lines)
            {
                var p = l.Product;
                var barcode = p.Codes.FirstOrDefault(c => c.Kind == CodeKind.Barcode)?.Code ?? p.Sku;
                var title = p.Name + (p.SizeText != null ? " " + p.SizeText : "");
                var dots = new List<string>();
                foreach (var (code, qty) in Dot.ParseStored(l.DotCodes)) for (int i = 0; i < qty; i++) dots.Add(code);
                var serials = (l.Serials ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (mode == "carton")
                    labels.Add(new LabelModel { Title = title, Sku = p.Sku, Barcode = barcode, Price = p.RetailPrice, Quantity = l.Quantity, Dot = string.Join(", ", dots.Distinct()) });
                else
                    for (int i = 0; i < l.Quantity; i++)
                        labels.Add(new LabelModel
                        {
                            Title = title, Sku = p.Sku, Barcode = barcode, Price = p.RetailPrice, Quantity = 1,
                            Dot = i < dots.Count ? dots[i] : null, Serial = i < serials.Count ? serials[i] : null
                        });
            }
            ViewBag.Receipt = r;
            return View(labels);
        }

        // ---------- F-11 / F-12 Entry ----------

        public async Task<IActionResult> Direct()
        {
            return await Entry(new ReceiveInput { Date = AppRuntime.Today }, null);
        }

        [HttpPost]
        public async Task<IActionResult> Direct(ReceiveInput input)
        {
            input.PurchaseOrderId = null;
            return await Submit(input);
        }

        public async Task<IActionResult> Po(int id)
        {
            var po = await _db.PurchaseOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.Id == id);
            if (po == null) return NotFound();
            if (po.Status != PoStatus.Sent && po.Status != PoStatus.PartiallyReceived) { Fail("This order cannot be received."); return RedirectToAction("Details", "Purchasing", new { id }); }
            var loc = (await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).FirstAsync()).Id;
            var input = new ReceiveInput { SupplierId = po.SupplierId, PurchaseOrderId = id, Date = AppRuntime.Today };
            foreach (var l in po.Lines.Where(x => x.Outstanding > 0))
                input.Lines.Add(new ReceiveLineInput { ProductId = l.ProductId, PoLineId = l.Id, Quantity = l.Outstanding, UnitCost = l.UnitCost, LocationId = loc });
            return await Entry(input, null);
        }

        [HttpPost]
        public async Task<IActionResult> Po(int id, ReceiveInput input)
        {
            var po = await _db.PurchaseOrders.FirstOrDefaultAsync(o => o.Id == id);
            if (po == null) return NotFound();
            input.PurchaseOrderId = id;
            input.SupplierId = po.SupplierId;
            input.Lines = input.Lines.Where(l => l.Quantity != 0).ToList();
            return await Submit(input);
        }

        private async Task<IActionResult> Submit(ReceiveInput input)
        {
            input.Lines ??= new List<ReceiveLineInput>();
            var r = await _receiving.Receive(input, CurrentUserId, User.Has(Permission.ViewCost));
            if (r.Posted)
            {
                Success("Stock-in " + r.Receipt.Number + " posted. Stock levels were updated.");
                return RedirectToAction(nameof(Details), new { id = r.Receipt.Id });
            }
            return await Entry(input, r);
        }

        private async Task<IActionResult> Entry(ReceiveInput input, ReceiveResult result)
        {
            ViewBag.Locations = await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).ToListAsync();
            ViewBag.Suppliers = new SelectList(await _db.Suppliers.Where(s => s.IsActive).OrderBy(s => s.Name).ToListAsync(), "Id", "Name", input.SupplierId);
            ViewBag.Result = result;
            ViewBag.NeedAccept = result != null && result.Errors.Count == 0 && result.Warnings.Count > 0;
            ViewBag.CanCost = User.Has(Permission.ViewCost);
            var ids = input.Lines.Where(l => l.ProductId.HasValue).Select(l => l.ProductId.Value).ToList();
            ViewBag.Names = await _db.Products.Include(p => p.Brand).Where(p => ids.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Sku + " - " + p.Brand.Name + " " + p.Name + " " + p.SizeText + (p.Type == ProductType.Tire ? " [tire]" : "") + (p.IsSerialized ? " [serialized]" : ""));
            if (input.PurchaseOrderId.HasValue)
                ViewBag.Po = await _db.PurchaseOrders.FindAsync(input.PurchaseOrderId.Value);
            return View("Entry", input);
        }

        // ---------- F-13 CSV import ----------

        static readonly string[] Columns = { "Sku", "Quantity", "UnitCost", "Supplier", "Location", "ReceivingDate", "InvoiceNo", "DotCode", "Serials", "Notes" };

        public IActionResult Import() => View();

        public IActionResult Template()
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", Columns));
            sb.AppendLine("TIR-000001,4,60.00,Global Tyres,Warehouse," + AppRuntime.Today.ToString("yyyy-MM-dd") + ",INV-1001,\"1224:2;2024:2\",,");
            return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "stock-in-template.csv");
        }

        [HttpPost]
        public async Task<IActionResult> Preview(IFormFile file)
        {
            if (file == null || file.Length == 0) { Fail("Choose a CSV file."); return RedirectToAction(nameof(Import)); }
            if (file.Length > 2_000_000) { Fail("The file is too large."); return RedirectToAction(nameof(Import)); }
            string csv;
            using (var reader = new System.IO.StreamReader(file.OpenReadStream(), Encoding.UTF8)) csv = await reader.ReadToEndAsync();
            var rows = await Evaluate(csv);
            ViewBag.Csv = csv;
            return View("Preview", rows);
        }

        [HttpPost]
        public async Task<IActionResult> Confirm(string csv, bool acceptWarnings)
        {
            var rows = await Evaluate(csv ?? "");
            var canCost = User.Has(Permission.ViewCost);
            var ok = rows.Where(r => r.Errors.Count == 0 && (r.Warnings.Count == 0 || acceptWarnings)).ToList();
            foreach (var g in ok.GroupBy(r => new { r.Input.SupplierId, Invoice = r.Input.InvoiceNo.Trim().ToLowerInvariant(), Date = r.Input.Date }))
            {
                var first = g.First().Input;
                var grouped = new ReceiveInput { SupplierId = first.SupplierId, InvoiceNo = first.InvoiceNo, Date = first.Date, Notes = "CSV import", AcceptWarnings = true };
                foreach (var r in g) grouped.Lines.AddRange(r.Input.Lines);
                var prepared = await _receiving.Prepare(grouped, canCost);
                if (prepared.Errors.Count > 0)
                {
                    foreach (var r in g) r.Errors.Add("Group " + first.InvoiceNo + " failed: " + string.Join("; ", prepared.Errors));
                    continue;
                }
                var res = await _receiving.Post(grouped, prepared, CurrentUserId);
                foreach (var r in g) { r.Posted = true; r.Receipt = res.Receipt.Number; }
            }
            ViewBag.Csv = csv;
            ViewBag.Done = true;
            return View("Preview", rows);
        }

        [HttpPost]
        public async Task<IActionResult> RejectReport(string csv)
        {
            var rows = (await Evaluate(csv ?? "")).Where(r => r.Errors.Count > 0).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("Row," + string.Join(",", Columns) + ",Reason");
            foreach (var r in rows)
                sb.AppendLine(string.Join(",", new[] { r.RowNo.ToString(), r.Sku, r.Quantity?.ToString(), r.Cost?.ToString(CultureInfo.InvariantCulture), r.SupplierName, r.LocationName,
                    r.Date?.ToString("yyyy-MM-dd"), r.InvoiceNo, r.Dot, r.Serials, r.Notes, string.Join("; ", r.Errors) }.Select(Csv)));
            return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "rejected-rows.csv");
        }

        private static string Csv(string v) => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";

        private async Task<List<ImportRow>> Evaluate(string csv)
        {
            var table = ParseCsv(csv);
            var result = new List<ImportRow>();
            if (table.Count == 0) return result;
            var header = table[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
            string Get(List<string> row, string col) { var i = header.IndexOf(col.ToLowerInvariant()); return i >= 0 && i < row.Count ? row[i].Trim() : null; }

            var suppliers = await _db.Suppliers.Where(s => s.IsActive).ToListAsync();
            var locations = await _db.Locations.Where(l => l.IsActive).OrderBy(l => l.Id).ToListAsync();
            var defaultLoc = locations.FirstOrDefault(l => l.Name.Equals("Warehouse", StringComparison.OrdinalIgnoreCase)) ?? locations.FirstOrDefault();
            var canCost = User.Has(Permission.ViewCost);
            var batch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 1; i < table.Count; i++)
            {
                var cells = table[i];
                if (cells.All(string.IsNullOrWhiteSpace)) continue;
                var row = new ImportRow
                {
                    RowNo = i + 1, Sku = Get(cells, "Sku"), SupplierName = Get(cells, "Supplier"), LocationName = Get(cells, "Location"),
                    InvoiceNo = Get(cells, "InvoiceNo"), Dot = Get(cells, "DotCode"), Serials = Get(cells, "Serials"), Notes = Get(cells, "Notes")
                };
                if (int.TryParse(Get(cells, "Quantity"), out var q)) row.Quantity = q; else row.Errors.Add("Quantity is not a whole number.");
                var costText = Get(cells, "UnitCost");
                if (!string.IsNullOrEmpty(costText))
                {
                    if (decimal.TryParse(costText, NumberStyles.Number, CultureInfo.InvariantCulture, out var c)) row.Cost = c; else row.Errors.Add("Unit cost is not a number.");
                }
                var dateText = Get(cells, "ReceivingDate");
                if (string.IsNullOrEmpty(dateText)) row.Date = AppRuntime.Today;
                else if (DateTime.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) row.Date = d.Date;
                else row.Errors.Add("Receiving date is not valid.");

                var supplier = suppliers.FirstOrDefault(s => s.Name.Equals(row.SupplierName ?? "", StringComparison.OrdinalIgnoreCase));
                if (supplier == null) row.Errors.Add("Supplier '" + row.SupplierName + "' was not found.");
                var loc = string.IsNullOrWhiteSpace(row.LocationName) ? defaultLoc : locations.FirstOrDefault(l => l.Name.Equals(row.LocationName, StringComparison.OrdinalIgnoreCase));
                if (loc == null) row.Errors.Add("Location '" + row.LocationName + "' was not found.");

                if (row.Errors.Count == 0)
                {
                    row.Input = new ReceiveInput { SupplierId = supplier.Id, InvoiceNo = row.InvoiceNo, Date = row.Date };
                    row.Input.Lines.Add(new ReceiveLineInput { Sku = row.Sku, Quantity = row.Quantity.Value, UnitCost = row.Cost, LocationId = loc.Id, DotCodes = row.Dot, Serials = row.Serials, Note = row.Notes });
                    var prepared = await _receiving.Prepare(row.Input, canCost, batch);
                    row.Errors.AddRange(prepared.Errors);
                    row.Warnings.AddRange(prepared.Warnings);
                }
                result.Add(row);
            }
            return result;
        }

        private static List<List<string>> ParseCsv(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (quoted)
                {
                    if (ch == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else quoted = false; }
                    else cell.Append(ch);
                }
                else if (ch == '"') quoted = true;
                else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
                else if (ch == '\r') { }
                else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); }
                else cell.Append(ch);
            }
            if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
            if (rows.Count > 0 && rows[0].Count > 0) rows[0][0] = rows[0][0].TrimStart('\uFEFF');
            return rows;
        }
    }
}
