using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;
using TireInventoryManagement.Services;

namespace TireInventoryManagement.Controllers
{
    [Perm(Permission.ManageAdmin)]
    public class AdminController : BaseController
    {
        private readonly AppDbContext _db;
        private readonly AuthService _auth;
        private readonly SettingsService _settings;
        private readonly AuditService _audit;

        public AdminController(AppDbContext db, AuthService auth, SettingsService settings, AuditService audit)
        {
            _db = db; _auth = auth; _settings = settings; _audit = audit;
        }

        // ---------- Users ----------

        public async Task<IActionResult> Users() => View(await _db.Users.OrderBy(u => u.UserName).ToListAsync());

        [HttpPost]
        public async Task<IActionResult> SaveUser(int id, string userName, string fullName, Role role, bool isActive, string password)
        {
            userName = userName?.Trim();
            fullName = fullName?.Trim();
            if (string.IsNullOrEmpty(userName) || string.IsNullOrEmpty(fullName)) { Fail("User name and full name are required."); return RedirectToAction(nameof(Users)); }
            if (!string.IsNullOrEmpty(password) && password.Length < 8) { Fail("The password must be at least 8 characters."); return RedirectToAction(nameof(Users)); }

            User u;
            if (id == 0)
            {
                if (string.IsNullOrEmpty(password)) { Fail("Enter a password for the new user."); return RedirectToAction(nameof(Users)); }
                if (await _db.Users.AnyAsync(x => x.UserName == userName)) { Fail("That user name is already in use."); return RedirectToAction(nameof(Users)); }
                u = new User { UserName = userName, FullName = fullName, Role = role, IsActive = true };
                u.PasswordHash = _auth.Hash(u, password);
                _db.Users.Add(u);
                _audit.Log("User", userName, "Created", null, role.ToString());
            }
            else
            {
                u = await _db.Users.FindAsync(id);
                if (u == null) return NotFound();
                var wasManager = u.Role == Role.Manager && u.IsActive;
                var staysManager = role == Role.Manager && isActive;
                if (wasManager && !staysManager && !await _db.Users.AnyAsync(x => x.Id != id && x.Role == Role.Manager && x.IsActive))
                { Fail("At least one active manager is required."); return RedirectToAction(nameof(Users)); }
                if (u.Id == CurrentUserId && !isActive) { Fail("You cannot deactivate your own account."); return RedirectToAction(nameof(Users)); }
                if (u.Role != role || u.IsActive != isActive) _audit.Log("User", u.UserName, "Changed", u.Role + (u.IsActive ? "" : " (inactive)"), role + (isActive ? "" : " (inactive)"));
                u.FullName = fullName; u.Role = role; u.IsActive = isActive;
                if (!string.IsNullOrEmpty(password)) { u.PasswordHash = _auth.Hash(u, password); _audit.Log("User", u.UserName, "Password reset"); }
            }
            await _db.SaveChangesAsync();
            Success("User saved.");
            return RedirectToAction(nameof(Users));
        }

        // ---------- Settings ----------

        public async Task<IActionResult> Settings() => View(await _settings.Get());

        [HttpPost]
        public async Task<IActionResult> Settings(AppSetting input)
        {
            try { TimeZoneInfo.FindSystemTimeZoneById(input.TimeZoneId ?? ""); }
            catch (Exception) { ModelState.AddModelError(nameof(input.TimeZoneId), "Unknown time zone."); }
            if (!ModelState.IsValid) return View(input);

            var current = await _settings.Get();
            input.Id = current.Id;
            _audit.Log("Settings", current.Id, "Updated");
            _db.Entry(current).CurrentValues.SetValues(input);
            await _db.SaveChangesAsync();
            AppRuntime.Configure(current.TimeZoneId, current.CurrencySymbol);
            Success("Settings saved. The receipt number format applies to new receipts only.");
            return RedirectToAction(nameof(Settings));
        }

        // ---------- Audit ----------

        public async Task<IActionResult> Audit(string entity, string user, string q, DateTime? from, DateTime? to)
        {
            var query = _db.AuditLogs.AsQueryable();
            if (!string.IsNullOrWhiteSpace(entity)) query = query.Where(a => a.Entity == entity);
            if (!string.IsNullOrWhiteSpace(user)) { var like = "%" + user.Trim() + "%"; query = query.Where(a => EF.Functions.Like(a.UserName, like)); }
            if (!string.IsNullOrWhiteSpace(q)) { var like = "%" + q.Trim() + "%"; query = query.Where(a => EF.Functions.Like(a.EntityId, like) || EF.Functions.Like(a.Detail, like) || EF.Functions.Like(a.Action, like)); }
            if (from.HasValue) { var f = from.Value.Date; query = query.Where(a => a.Date >= f); }
            if (to.HasValue) { var t = to.Value.Date.AddDays(1); query = query.Where(a => a.Date < t); }
            ViewBag.Entities = await _db.AuditLogs.Select(a => a.Entity).Distinct().OrderBy(x => x).ToListAsync();
            return View(await query.OrderByDescending(a => a.Id).Take(300).ToListAsync());
        }
    }
}
