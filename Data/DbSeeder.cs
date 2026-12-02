using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Data
{
    public static class DbSeeder
    {
        public static async Task Run(IServiceProvider sp, bool demo)
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
            await db.Database.EnsureCreatedAsync();

            var settings = await scope.ServiceProvider.GetRequiredService<SettingsService>().Get();
            AppRuntime.Configure(settings.TimeZoneId, settings.CurrencySymbol);

            if (!await db.Users.AnyAsync())
            {
                var admin = new User { UserName = "admin", FullName = "Administrator", Role = Role.Manager };
                admin.PasswordHash = auth.Hash(admin, "Admin123!");
                db.Users.Add(admin);
                if (demo)
                {
                    foreach (var (name, role) in new[] { ("counter", Role.Counter), ("warehouse", Role.Warehouse), ("purchasing", Role.Purchasing),
                                 ("technician", Role.Technician), ("accountant", Role.Accountant) })
                    {
                        var u = new User { UserName = name, FullName = name[0].ToString().ToUpper() + name.Substring(1), Role = role };
                        u.PasswordHash = auth.Hash(u, "Passw0rd!");
                        db.Users.Add(u);
                    }
                }
                await db.SaveChangesAsync();
            }

            if (!await db.Locations.AnyAsync())
            {
                db.Locations.Add(new Location { Name = "Main Shop" });
                db.Locations.Add(new Location { Name = "Warehouse" });
                await db.SaveChangesAsync();
            }

            if (demo && !await db.Products.AnyAsync()) await SeedDemo(scope.ServiceProvider, db);
        }

        private static async Task SeedDemo(IServiceProvider sp, AppDbContext db)
        {
            var receiving = sp.GetRequiredService<ReceivingService>();
            var admin = await db.Users.FirstAsync(u => u.UserName == "admin");
            var shop = await db.Locations.FirstAsync(l => l.Name == "Main Shop");
            var wh = await db.Locations.FirstAsync(l => l.Name == "Warehouse");

            var sup1 = new Supplier { Name = "Manila Tire Wholesale Corp.", ContactName = "Ana Reyes", Phone = "(02) 8555-0101", Email = "orders@manilatire.example", Address = "Quezon City, Metro Manila", LeadTimeDays = 5, PaymentTerms = "Net 30" };
            var sup2 = new Supplier { Name = "Pasig Mags & Wheels", ContactName = "Jun Dela Cruz", Phone = "(02) 8555-0102", Email = "sales@pasigmags.example", Address = "Pasig City, Metro Manila", LeadTimeDays = 10, PaymentTerms = "Net 15" };
            var sup3 = new Supplier { Name = "AutoParts Direct Philippines", ContactName = "Lena Ramos", Phone = "0917 555 0103", Email = "hello@autopartsdirect.example", Address = "Makati City, Metro Manila", LeadTimeDays = 3, PaymentTerms = "COD" };
            db.Suppliers.AddRange(sup1, sup2, sup3);
            await db.SaveChangesAsync();

            Brand B(string name, string types, Supplier s, decimal? mt, decimal? mw, decimal? mp) =>
                new Brand { Name = name, ProductTypes = types, PreferredSupplierId = s.Id, MarginTire = mt, MarginWheel = mw, MarginPart = mp, DefaultWarrantyMonths = 24 };
            var michelin = B("Michelin", "Tire", sup1, 35, null, null);
            var bridgestone = B("Bridgestone", "Tire", sup1, 33, null, null);
            var continental = B("Continental", "Tire", sup1, 34, null, null);
            var hankook = B("Hankook", "Tire", sup1, 30, null, null);
            var oz = B("Enkei", "Wheel", sup2, null, 38, null);
            var bosch = B("Bosch", "Part", sup3, null, null, 40);
            var generic = new Brand { Name = "Generic", ProductTypes = "Part,Service" };
            db.Brands.AddRange(michelin, bridgestone, continental, hankook, oz, bosch, generic);
            await db.SaveChangesAsync();

            Product Tire(string sku, Brand b, string name, int w, int a, int r, string load, string speed, Season season, decimal price, Supplier s) => new Product
            {
                Type = ProductType.Tire, Sku = sku, BrandId = b.Id, Name = name, TireWidth = w, TireAspect = a, TireRim = r, LoadIndex = load,
                SpeedRating = speed, Season = season, RetailPrice = price, PreferredSupplierId = s.Id, ReorderPoint = 8, ReorderQuantity = 16, WarrantyMonths = 36, Uom = "Piece"
            };

            var t1 = Tire("TIRE-MICH-1956515", michelin, "Primacy 4", 195, 65, 15, "91", "V", Season.Summer, 5200, sup1);
            var t2 = Tire("TIRE-BRID-2155517", bridgestone, "Turanza T005A", 215, 55, 17, "94", "V", Season.Summer, 7400, sup1);
            var t3 = Tire("TIRE-CONT-1856515", continental, "ComfortContact CC6", 185, 65, 15, "88", "H", Season.AllSeason, 4100, sup1);
            var t4 = Tire("TIRE-HANK-2656517", hankook, "Dynapro AT2", 265, 65, 17, "112", "T", Season.AllTerrain, 9800, sup1);
            var wheel = new Product
            {
                Type = ProductType.Wheel, Sku = "WHEEL-ENKEI-SC-17", BrandId = oz.Id, Name = "SC 17-inch alloy", WheelDiameter = 17, WheelWidth = 7.5m,
                Pcd = "6x139.7", WheelOffset = 30, CenterBore = 106.1m, RetailPrice = 9500, PreferredSupplierId = sup2.Id, ReorderPoint = 4, ReorderQuantity = 8, Uom = "Piece"
            };
            var part = new Product
            {
                Type = ProductType.Part, Sku = "PART-BOSCH-VALVE", BrandId = bosch.Id, Name = "Valve stem kit", Category = "Valves", PartNumber = "BV-100",
                RetailPrice = 150, PreferredSupplierId = sup3.Id, ReorderPoint = 20, ReorderQuantity = 100, Uom = "Set"
            };
            var svc = new Product { Type = ProductType.Service, Sku = "SVC-MOUNT-BAL", BrandId = generic.Id, Name = "Mounting and balancing (per tire)", RetailPrice = 150, Uom = "Piece" };
            db.Products.AddRange(t1, t2, t3, t4, wheel, part, svc);
            await db.SaveChangesAsync();

            var bundle = new Product { Type = ProductType.Bundle, Sku = "BUNDLE-4T-MOUNT", BrandId = generic.Id, Name = "4 Primacy 4 tires with mounting and balancing", RetailPrice = 20900, Uom = "Set" };
            bundle.BundleItems.Add(new BundleItem { ComponentId = t1.Id, Quantity = 4 });
            bundle.BundleItems.Add(new BundleItem { ComponentId = svc.Id, Quantity = 4 });
            db.Products.Add(bundle);
            db.ProductCodes.Add(new ProductCode { ProductId = t1.Id, Kind = CodeKind.Barcode, Code = "3528700000011" });
            db.ProductCodes.Add(new ProductCode { ProductId = t1.Id, Kind = CodeKind.ManufacturerPart, Code = "MICH-PR4-205-55-16-91V" });
            db.Fitments.Add(new VehicleFitment { Make = "Toyota", Model = "Corolla Altis", YearFrom = 2014, YearTo = 2019, ProductId = t1.Id });
            db.Fitments.Add(new VehicleFitment { Make = "Toyota", Model = "Vios", YearFrom = 2013, YearTo = 2022, ProductId = t3.Id });
            db.Fitments.Add(new VehicleFitment { Make = "Toyota", Model = "Camry", YearFrom = 2012, YearTo = 2017, ProductId = t2.Id });
            db.Fitments.Add(new VehicleFitment { Make = "Toyota", Model = "Fortuner", YearFrom = 2016, YearTo = 2023, ProductId = t4.Id });
            db.Fitments.Add(new VehicleFitment { Make = "Toyota", Model = "Fortuner", YearFrom = 2016, YearTo = 2023, ProductId = wheel.Id });
            db.Fitments.Add(new VehicleFitment { Make = "Mitsubishi", Model = "Montero Sport", YearFrom = 2016, YearTo = 2023, ProductId = t4.Id });
            db.Customers.Add(new Customer { Name = "Metro Courier Express Inc.", Phone = "(02) 8555-0200", PriceLevelDiscountPct = 8 });
            db.Customers.Add(new Customer { Name = "Maria Santos", Phone = "0917 555 0201" });
            await db.SaveChangesAsync();

            // Stock-in through the normal posting path so costs, DOT lots and movements are real.
            var today = AppRuntime.Today;
            var dot1 = (today.DayOfYear / 7 + 1).ToString("00") + (today.Year % 100).ToString("00");
            var dot2 = "10" + ((today.Year - 1) % 100).ToString("00");
            async Task In(Supplier s, string inv, params ReceiveLineInput[] lines)
            {
                var input = new ReceiveInput { SupplierId = s.Id, InvoiceNo = inv, Date = today, AcceptWarnings = true };
                input.Lines.AddRange(lines);
                var r = await receiving.Receive(input, admin.Id, true);
                if (!r.Posted) throw new InvalidOperationException("Demo seed failed: " + string.Join("; ", r.Errors));
            }
            await In(sup1, "MT-5001",
                new ReceiveLineInput { Sku = t1.Sku, LocationId = shop.Id, Quantity = 12, UnitCost = 3850, DotCodes = dot1 + ":8;" + dot2 + ":4" },
                new ReceiveLineInput { Sku = t2.Sku, LocationId = shop.Id, Quantity = 6, UnitCost = 5500, DotCodes = dot1 },
                new ReceiveLineInput { Sku = t3.Sku, LocationId = wh.Id, Quantity = 4, UnitCost = 3050, DotCodes = dot2 },
                new ReceiveLineInput { Sku = t4.Sku, LocationId = wh.Id, Quantity = 10, UnitCost = 7300, DotCodes = dot1 });
            await In(sup2, "PMW-778",
                new ReceiveLineInput { Sku = wheel.Sku, LocationId = shop.Id, Quantity = 4, UnitCost = 6900 });
            await In(sup3, "AP-912",
                new ReceiveLineInput { Sku = part.Sku, LocationId = shop.Id, Quantity = 50, UnitCost = 60 });
        }
    }
}
