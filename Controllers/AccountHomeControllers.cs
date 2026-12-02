using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    public abstract class BaseController : Controller
    {
        protected int CurrentUserId => User.UserId();
        protected void Success(string message) => TempData["ok"] = message;
        protected void Fail(string message) => TempData["err"] = message;
    }

    public class AccountController : BaseController
    {
        private readonly AuthService _auth;
        private readonly AppDbContext _db;
        public AccountController(AuthService auth, AppDbContext db) { _auth = auth; _db = db; }

        [AllowAnonymous]
        public IActionResult Login(string returnUrl) { ViewBag.ReturnUrl = returnUrl; return View(); }

        [AllowAnonymous, HttpPost]
        public async Task<IActionResult> Login(string userName, string password, string returnUrl)
        {
            var user = await _auth.Validate(userName, password);
            if (user == null)
            {
                ViewBag.ReturnUrl = returnUrl;
                ModelState.AddModelError("", "Invalid user name or password.");
                return View();
            }
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.UserName),
                new Claim("FullName", user.FullName),
                new Claim(ClaimTypes.Role, user.Role.ToString())
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
            return !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? Redirect(returnUrl) : RedirectToAction("Index", "Home");
        }

        [HttpPost]
        public async Task<IActionResult> Logout()
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToAction(nameof(Login));
        }

        [AllowAnonymous]
        public IActionResult AccessDenied() => View();

        public IActionResult ChangePassword() => View();

        [HttpPost]
        public async Task<IActionResult> ChangePassword(string currentPassword, string newPassword, string confirmPassword)
        {
            var user = await _db.Users.FirstAsync(u => u.Id == CurrentUserId);
            if (await _auth.Validate(user.UserName, currentPassword) == null) ModelState.AddModelError("", "Current password is incorrect.");
            else if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8) ModelState.AddModelError("", "New password must be at least 8 characters.");
            else if (newPassword != confirmPassword) ModelState.AddModelError("", "Passwords do not match.");
            if (!ModelState.IsValid) return View();
            user.PasswordHash = _auth.Hash(user, newPassword);
            await _db.SaveChangesAsync();
            Success("Password changed.");
            return RedirectToAction("Index", "Home");
        }
    }

    public class HomeController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly SaleService _sales;
        public HomeController(AppDbContext db, SaleService sales) { _db = db; _sales = sales; }

        public async Task<IActionResult> Index()
        {
            await _sales.ExpireQuotes();
            var today = AppRuntime.Today;
            var tomorrow = today.AddDays(1);
            var todaySales = await _db.Sales.Where(s => s.Status == SaleStatus.Completed && s.Date >= today && s.Date < tomorrow).ToListAsync();
            ViewBag.TodayCount = todaySales.Count;
            ViewBag.TodayTotal = todaySales.Sum(s => s.Total);
            ViewBag.Products = await _db.Products.CountAsync(p => p.IsActive);
            ViewBag.PendingAdjustments = await _db.Adjustments.CountAsync(a => a.Status == AdjustmentStatus.Pending);
            ViewBag.OpenQuotes = await _db.Sales.CountAsync(s => s.Status == SaleStatus.Quote);
            ViewBag.OpenOrders = await _db.PurchaseOrders.CountAsync(o => o.Status == PoStatus.Sent || o.Status == PoStatus.PartiallyReceived);
            return View();
        }

        [AllowAnonymous]
        public IActionResult Error() => View();
    }
}
