using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public class DayRow { public DateTime Day { get; set; } public int Count { get; set; } public decimal Net { get; set; } public decimal Tax { get; set; } public decimal Total { get; set; } public decimal Margin { get; set; } }
    public class ValueRow { public string Location { get; set; } public int Units { get; set; } public decimal Value { get; set; } }
    public class LowRow { public string Sku { get; set; } public string Name { get; set; } public int OnHand { get; set; } public int Reserved { get; set; } public int ReorderPoint { get; set; } }
    public class TopRow { public string Sku { get; set; } public string Name { get; set; } public int Units { get; set; } public decimal Revenue { get; set; } }

    public class ReportsViewModel
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public List<DayRow> Days { get; set; } = new List<DayRow>();
        public int VoidedCount { get; set; }
        public decimal VoidedTotal { get; set; }
        public List<ValueRow> Values { get; set; } = new List<ValueRow>();
        public List<LowRow> Low { get; set; } = new List<LowRow>();
        public List<TopRow> Top { get; set; } = new List<TopRow>();
    }

    [Perm(Permission.ViewReports)]
    public class ReportsController : BaseController
    {
        private readonly AppDbContext _db;
        public ReportsController(AppDbContext db) { _db = db; }

        public async Task<IActionResult> Index(DateTime? from, DateTime? to)
        {
            var vm = new ReportsViewModel { From = (from ?? AppRuntime.Today.AddDays(-29)).Date, To = (to ?? AppRuntime.Today).Date };
            var end = vm.To.AddDays(1);

            var sales = await _db.Sales.Include(s => s.Lines)
                .Where(s => s.Status == SaleStatus.Completed && s.Date >= vm.From && s.Date < end).ToListAsync();
            vm.Days = sales.GroupBy(s => s.Date.Date).OrderBy(g => g.Key).Select(g => new DayRow
            {
                Day = g.Key, Count = g.Count(), Net = g.Sum(s => s.Total - s.Tax), Tax = g.Sum(s => s.Tax), Total = g.Sum(s => s.Total),
                Margin = g.Sum(s => s.Total - s.Tax - s.Lines.Where(l => !l.IsService).Sum(l => l.UnitCost * l.StockUnits))
            }).ToList();

            var voided = await _db.Sales.Where(s => s.Status == SaleStatus.Voided && s.VoidedAt >= vm.From && s.VoidedAt < end).ToListAsync();
            vm.VoidedCount = voided.Count; vm.VoidedTotal = voided.Sum(s => s.Total);

            vm.Top = sales.SelectMany(s => s.Lines).GroupBy(l => l.ProductId)
                .Select(g => new { g.Key, Units = g.Sum(l => l.StockUnits), Revenue = g.Sum(l => l.LineTotal), Desc = g.First().Description })
                .OrderByDescending(x => x.Revenue).Take(10).ToList()
                .Select(x => new TopRow { Sku = _db.Products.Where(p => p.Id == x.Key).Select(p => p.Sku).FirstOrDefault(), Name = x.Desc, Units = x.Units, Revenue = x.Revenue }).ToList();

            var levels = await _db.StockLevels.Include(l => l.Location).Include(l => l.Product).Where(l => l.Product.IsActive).ToListAsync();
            vm.Values = levels.GroupBy(l => l.Location.Name).OrderBy(g => g.Key)
                .Select(g => new ValueRow { Location = g.Key, Units = g.Sum(l => l.OnHand), Value = g.Sum(l => l.OnHand * l.Product.Cost) }).ToList();

            vm.Low = levels.Where(l => l.Product.ReorderPoint > 0).GroupBy(l => l.Product)
                .Select(g => new LowRow { Sku = g.Key.Sku, Name = g.Key.Name, OnHand = g.Sum(l => l.OnHand), Reserved = g.Sum(l => l.Reserved), ReorderPoint = g.Key.ReorderPoint })
                .Where(r => r.OnHand - r.Reserved <= r.ReorderPoint).OrderBy(r => r.OnHand - r.Reserved).Take(50).ToList();
            return View(vm);
        }
    }
}
