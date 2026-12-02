using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Services
{
    public class StockService
    {
        private readonly AppDbContext _db;
        private readonly NumberService _numbers;
        private readonly SettingsService _settings;
        private readonly AuditService _audit;

        public static readonly string[] ReasonCodes = { "damage", "theft", "count correction", "entry error", "expired" };

        public StockService(AppDbContext db, NumberService numbers, SettingsService settings, AuditService audit)
        {
            _db = db; _numbers = numbers; _settings = settings; _audit = audit;
        }

        public async Task<StockLevel> Level(int productId, int locationId)
        {
            var l = _db.StockLevels.Local.FirstOrDefault(x => x.ProductId == productId && x.LocationId == locationId)
                    ?? await _db.StockLevels.FirstOrDefaultAsync(x => x.ProductId == productId && x.LocationId == locationId);
            if (l == null)
            {
                l = new StockLevel { ProductId = productId, LocationId = locationId };
                _db.StockLevels.Add(l);
            }
            return l;
        }

        public async Task<int> Available(int productId, int locationId)
        {
            var l = await _db.StockLevels.FirstOrDefaultAsync(x => x.ProductId == productId && x.LocationId == locationId);
            return l == null ? 0 : l.OnHand - l.Reserved;
        }

        /// <summary>Changes on-hand quantity and writes the movement. The caller saves.</summary>
        public async Task Post(int productId, int locationId, int qty, MovementType type, string reference, string reason, int userId)
        {
            var l = await Level(productId, locationId);
            l.OnHand += qty;
            _db.Movements.Add(new StockMovement
            {
                Date = AppRuntime.Now, ProductId = productId, LocationId = locationId, Quantity = qty,
                Type = type, Reference = reference, UserId = userId, Reason = reason
            });
        }

        public async Task AddDot(int productId, int locationId, string code, int qty)
        {
            var d = _db.StockDots.Local.FirstOrDefault(x => x.ProductId == productId && x.LocationId == locationId && x.DotCode == code)
                    ?? await _db.StockDots.FirstOrDefaultAsync(x => x.ProductId == productId && x.LocationId == locationId && x.DotCode == code);
            if (d == null)
            {
                d = new StockDot { ProductId = productId, LocationId = locationId, DotCode = code, SortKey = Dot.SortKey(code) };
                _db.StockDots.Add(d);
            }
            d.Quantity += qty;
        }

        /// <summary>Takes units from DOT lots, oldest first, and returns "WWYY:qty;..." for what was tracked.</summary>
        public async Task<string> ConsumeDots(int productId, int locationId, int units)
        {
            var lots = await _db.StockDots
                .Where(x => x.ProductId == productId && x.LocationId == locationId && x.Quantity > 0)
                .OrderBy(x => x.SortKey).ToListAsync();
            var parts = new List<(string, int)>();
            var remaining = units;
            foreach (var lot in lots)
            {
                if (remaining <= 0) break;
                var take = Math.Min(lot.Quantity, remaining);
                lot.Quantity -= take;
                remaining -= take;
                parts.Add((lot.DotCode, take));
            }
            return Dot.Format(parts);
        }

        public async Task RestoreDots(int productId, int locationId, string stored)
        {
            foreach (var (code, qty) in Dot.ParseStored(stored))
                await AddDot(productId, locationId, code, qty);
        }

        public static bool Sellable(SerialStatus s) => s == SerialStatus.InStock || s == SerialStatus.Returned;

        // ---------- Transfers (F-16) ----------

        public async Task<List<string>> Transfer(int productId, int fromId, int toId, int qty, string serials, int userId)
        {
            var errors = new List<string>();
            if (fromId == toId) errors.Add("Source and destination locations must differ.");
            if (qty <= 0) errors.Add("Quantity must be greater than 0.");
            var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == productId);
            if (p == null || !p.IsStocked) errors.Add("Select a stocked product.");
            if (errors.Count > 0) return errors;

            return await PostingGate.Run(async () =>
            {
                var errs = new List<string>();
                if (await Available(productId, fromId) < qty)
                    errs.Add("Quantity exceeds available stock at the source location.");
                List<SerialUnit> units = null;
                if (p.IsSerialized)
                {
                    var list = SerialText.Parse(serials);
                    if (list.Count != qty) errs.Add("Enter exactly " + qty + " serial number(s).");
                    else
                    {
                        units = await _db.Serials.Where(s => s.ProductId == productId && s.LocationId == fromId && list.Contains(s.Serial)).ToListAsync();
                        if (units.Count != qty || units.Any(u => !Sellable(u.Status)))
                            errs.Add("Every serial number must be in stock at the source location.");
                    }
                }
                if (errs.Count > 0) return errs;

                await using var tx = await _db.Database.BeginTransactionAsync();
                try
                {
                    var reference = await _numbers.Document("TRF", "TRANSFER");
                    await Post(productId, fromId, -qty, MovementType.Transfer, reference, "Transfer out", userId);
                    await Post(productId, toId, qty, MovementType.Transfer, reference, "Transfer in", userId);
                    if (p.Type == ProductType.Tire)
                    {
                        var moved = await ConsumeDots(productId, fromId, qty);
                        await RestoreDots(productId, toId, moved);
                    }
                    if (units != null) foreach (var u in units) u.LocationId = toId;
                    await _db.SaveChangesAsync();
                    await tx.CommitAsync();
                }
                catch
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    throw;
                }
                return errs;
            });
        }

        // ---------- Adjustments (F-17) ----------

        public async Task<(StockAdjustment Adjustment, List<string> Errors)> SubmitAdjustment(
            int productId, int locationId, int change, string reason, string note, string serials, int userId, bool isManager)
        {
            var errors = new List<string>();
            if (change == 0) errors.Add("Quantity change cannot be zero.");
            if (!ReasonCodes.Contains(reason)) errors.Add("Select a reason code.");
            var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == productId);
            if (p == null || !p.IsStocked) errors.Add("Select a stocked product.");
            if (!await _db.Locations.AnyAsync(l => l.Id == locationId)) errors.Add("Select a location.");
            if (errors.Count > 0) return (null, errors);

            var s = await _settings.Get();
            var adj = new StockAdjustment
            {
                Date = AppRuntime.Now, ProductId = productId, LocationId = locationId, QuantityChange = change,
                ReasonCode = reason, Note = note, Serials = serials, RequestedById = userId,
                Value = AppRuntime.Round(Math.Abs(change) * p.Cost)
            };
            var needsApproval = !isManager && adj.Value > s.AdjustmentApprovalValue;

            return await PostingGate.Run(async () =>
            {
                if (needsApproval)
                {
                    adj.Status = AdjustmentStatus.Pending;
                    _db.Adjustments.Add(adj);
                    _audit.Log("Adjustment", "new", "Requested", null, change + " x " + p.Sku, "Awaiting manager approval");
                    await _db.SaveChangesAsync();
                    return (adj, new List<string>());
                }
                var errs = await ApplyTransactional(adj, userId, p);
                return (errs.Count == 0 ? adj : null, errs);
            });
        }

        public async Task<List<string>> Approve(int adjustmentId, int managerId, bool approve)
        {
            return await PostingGate.Run(async () =>
            {
                var adj = await _db.Adjustments.FirstOrDefaultAsync(a => a.Id == adjustmentId && a.Status == AdjustmentStatus.Pending);
                if (adj == null) return new List<string> { "Adjustment not found or already processed." };
                if (!approve)
                {
                    adj.Status = AdjustmentStatus.Rejected;
                    adj.ApprovedById = managerId;
                    _audit.Log("Adjustment", adj.Id, "Rejected");
                    await _db.SaveChangesAsync();
                    return new List<string>();
                }
                var p = await _db.Products.FirstAsync(x => x.Id == adj.ProductId);
                return await ApplyTransactional(adj, managerId, p);
            });
        }

        private async Task<List<string>> ApplyTransactional(StockAdjustment adj, int userId, Product p)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var err = await Apply(adj, userId, p);
                if (err != null)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    return new List<string> { err };
                }
                if (adj.Id == 0) _db.Adjustments.Add(adj);
                _audit.Log("Adjustment", adj.Id, "Posted", null, adj.QuantityChange.ToString(), adj.ReasonCode + " " + p.Sku);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return new List<string>();
            }
            catch
            {
                await tx.RollbackAsync();
                _db.ChangeTracker.Clear();
                throw;
            }
        }

        /// <summary>Applies the quantity change. Returns an error message, or null on success. The caller saves.</summary>
        private async Task<string> Apply(StockAdjustment adj, int userId, Product p)
        {
            var loc = await _db.Locations.FirstAsync(l => l.Id == adj.LocationId);
            var level = await Level(adj.ProductId, adj.LocationId);
            if (adj.QuantityChange < 0 && level.OnHand + adj.QuantityChange < 0 && !loc.AllowNegativeStock)
                return "The adjustment would make stock negative (on hand " + level.OnHand + ").";

            if (p.IsSerialized && !adj.StockCountId.HasValue)
            {
                var list = SerialText.Parse(adj.Serials);
                var qty = Math.Abs(adj.QuantityChange);
                if (list.Count != qty) return "Enter exactly " + qty + " serial number(s) for this serialized item.";
                if (adj.QuantityChange < 0)
                {
                    var units = await _db.Serials.Where(s => s.ProductId == p.Id && s.LocationId == adj.LocationId && list.Contains(s.Serial)).ToListAsync();
                    if (units.Count != qty || units.Any(u => !Sellable(u.Status)))
                        return "Every serial number must be in stock at this location.";
                    foreach (var u in units) { u.Status = SerialStatus.WrittenOff; u.LocationId = null; }
                }
                else
                {
                    if (await _db.Serials.AnyAsync(s => list.Contains(s.Serial))) return "One or more serial numbers already exist.";
                    foreach (var sn in list)
                        _db.Serials.Add(new SerialUnit { ProductId = p.Id, Serial = sn, Status = SerialStatus.InStock, LocationId = adj.LocationId });
                }
            }

            var writeOff = adj.QuantityChange < 0 && (adj.ReasonCode == "damage" || adj.ReasonCode == "theft" || adj.ReasonCode == "expired");
            await Post(adj.ProductId, adj.LocationId, adj.QuantityChange,
                writeOff ? MovementType.WriteOff : MovementType.Adjustment,
                "ADJ", adj.ReasonCode + (string.IsNullOrWhiteSpace(adj.Note) ? "" : ": " + adj.Note), userId);
            if (p.Type == ProductType.Tire && adj.QuantityChange < 0)
                await ConsumeDots(adj.ProductId, adj.LocationId, -adj.QuantityChange);
            adj.Status = AdjustmentStatus.Posted;
            adj.ApprovedById = userId;
            return null;
        }

        // ---------- Stock counts (F-18) ----------

        public async Task<StockCount> StartCount(string name, int locationId, string scope, string scopeValue, int userId)
        {
            return await PostingGate.Run(async () =>
            {
                var levels = await _db.StockLevels.Include(l => l.Product)
                    .Where(l => l.LocationId == locationId && l.Product.Type != ProductType.Service && l.Product.Type != ProductType.Bundle && !l.Product.IsSerialized).ToListAsync();
                var productIds = new List<int>();

                if (scope == "type" && Enum.TryParse<ProductType>(scopeValue, out var type))
                {
                    productIds = await _db.Products.Where(p => p.Type == type && p.IsActive && !p.IsSerialized).Select(p => p.Id).ToListAsync();
                }
                else if (scope == "skus")
                {
                    var skus = SerialText.Parse(scopeValue);
                    productIds = await _db.Products.Where(p => skus.Contains(p.Sku) && p.Type != ProductType.Service && p.Type != ProductType.Bundle && !p.IsSerialized).Select(p => p.Id).ToListAsync();
                }
                else if (scope == "suggested")
                {
                    var high = levels.OrderByDescending(l => l.OnHand * l.Product.Cost).Take(25).Select(l => l.ProductId);
                    var variances = await _db.Adjustments
                        .Where(a => a.LocationId == locationId && a.ReasonCode == "count correction")
                        .Select(a => a.ProductId).Distinct().ToListAsync();
                    productIds = high.Union(variances).ToList();
                }
                else
                {
                    productIds = levels.Where(l => l.OnHand != 0).Select(l => l.ProductId).ToList();
                }

                var count = new StockCount
                {
                    Name = name, LocationId = locationId, Status = CountStatus.Open,
                    StartedAt = AppRuntime.Now, StartedById = userId
                };
                foreach (var id in productIds.Distinct())
                {
                    var lvl = levels.FirstOrDefault(l => l.ProductId == id);
                    count.Lines.Add(new StockCountLine { ProductId = id, SnapshotQuantity = lvl?.OnHand ?? 0 });
                }

                await using var tx = await _db.Database.BeginTransactionAsync();
                count.Number = await _numbers.Document("CNT", "COUNT");
                _db.Counts.Add(count);
                _audit.Log("StockCount", count.Number, "Started", null, null, count.Lines.Count + " lines");
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return count;
            });
        }

        /// <summary>Net movements since the snapshot, per product, so trading can continue during a count.</summary>
        public async Task<Dictionary<int, int>> MovementsSince(StockCount count)
        {
            var moves = await _db.Movements
                .Where(m => m.LocationId == count.LocationId && m.Date > count.StartedAt)
                .Select(m => new { m.ProductId, m.Quantity }).ToListAsync();
            return moves.GroupBy(m => m.ProductId).ToDictionary(g => g.Key, g => g.Sum(m => m.Quantity));
        }

        public async Task<List<string>> ApproveCount(int countId, int managerId)
        {
            return await PostingGate.Run(async () =>
            {
                var errors = new List<string>();
                var count = await _db.Counts.Include(c => c.Lines).ThenInclude(l => l.Product)
                    .FirstOrDefaultAsync(c => c.Id == countId && c.Status == CountStatus.Open);
                if (count == null) return new List<string> { "Count not found or already closed." };
                var since = await MovementsSince(count);

                await using var tx = await _db.Database.BeginTransactionAsync();
                try
                {
                    foreach (var line in count.Lines.Where(l => l.CountedQuantity.HasValue))
                    {
                        var expected = line.SnapshotQuantity + (since.TryGetValue(line.ProductId, out var m) ? m : 0);
                        var variance = line.CountedQuantity.Value - expected;
                        if (variance == 0) continue;
                        var adj = new StockAdjustment
                        {
                            Date = AppRuntime.Now, ProductId = line.ProductId, LocationId = count.LocationId,
                            QuantityChange = variance, ReasonCode = "count correction", Note = count.Number,
                            RequestedById = managerId, StockCountId = count.Id,
                            Value = AppRuntime.Round(Math.Abs(variance) * line.Product.Cost)
                        };
                        var err = await Apply(adj, managerId, line.Product);
                        if (err != null) { errors.Add(line.Product.Sku + ": " + err); continue; }
                        _db.Adjustments.Add(adj);
                    }
                    if (errors.Count > 0)
                    {
                        await tx.RollbackAsync();
                        _db.ChangeTracker.Clear();
                        return errors;
                    }
                    count.Status = CountStatus.Closed;
                    count.ClosedAt = AppRuntime.Now;
                    _audit.Log("StockCount", count.Number, "Approved");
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
}
