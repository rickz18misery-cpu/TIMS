using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TireInventoryManagement.Data;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Services
{
    public class AuthService
    {
        private readonly AppDbContext _db;
        private readonly PasswordHasher<User> _hasher = new PasswordHasher<User>();

        public AuthService(AppDbContext db) { _db = db; }

        public string Hash(User user, string password) => _hasher.HashPassword(user, password);

        public async Task<User> Validate(string userName, string password)
        {
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password)) return null;
            var user = await _db.Users.FirstOrDefaultAsync(u => u.UserName == userName.Trim() && u.IsActive);
            if (user == null) return null;
            var result = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
            return result == PasswordVerificationResult.Failed ? null : user;
        }

        public async Task<User> ValidateManager(string userName, string password)
        {
            var user = await Validate(userName, password);
            return user != null && user.Role == Role.Manager ? user : null;
        }
    }

    public class AuditService
    {
        private readonly AppDbContext _db;
        private readonly IHttpContextAccessor _http;

        public AuditService(AppDbContext db, IHttpContextAccessor http) { _db = db; _http = http; }

        /// <summary>Adds an audit entry to the current context. The caller saves.</summary>
        public void Log(string entity, object id, string action, string oldValue = null, string newValue = null, string detail = null)
        {
            var u = _http.HttpContext?.User;
            int? userId = null;
            string name = "system";
            if (u != null && u.Identity != null && u.Identity.IsAuthenticated)
            {
                userId = u.UserId();
                name = u.Identity.Name;
            }
            _db.AuditLogs.Add(new AuditLog
            {
                Date = AppRuntime.Now, UserId = userId, UserName = name, Entity = entity,
                EntityId = id?.ToString(), Action = action, OldValue = oldValue, NewValue = newValue, Detail = detail
            });
        }
    }

    public class SettingsService
    {
        private readonly AppDbContext _db;
        public SettingsService(AppDbContext db) { _db = db; }

        public async Task<AppSetting> Get()
        {
            var s = await _db.Settings.FirstOrDefaultAsync();
            if (s == null)
            {
                s = new AppSetting();
                _db.Settings.Add(s);
                await _db.SaveChangesAsync();
            }
            return s;
        }
    }

    public class NumberService
    {
        private readonly AppDbContext _db;
        public NumberService(AppDbContext db) { _db = db; }

        /// <summary>Takes the next value from a sequence. Must be called inside the posting gate and the same transaction as the document it numbers.</summary>
        public async Task<int> Take(string key, int year)
        {
            var seq = _db.Sequences.Local.FirstOrDefault(x => x.Key == key && x.Year == year)
                      ?? await _db.Sequences.FirstOrDefaultAsync(x => x.Key == key && x.Year == year);
            if (seq == null)
            {
                seq = new NumberSequence { Key = key, Year = year, NextValue = 1 };
                _db.Sequences.Add(seq);
            }
            var n = seq.NextValue;
            seq.NextValue = n + 1;
            return n;
        }

        public async Task<string> Document(string prefix, string key)
        {
            var year = AppRuntime.Now.Year;
            var n = await Take(key, year);
            return prefix + "-" + year + "-" + n.ToString("D6");
        }

        public async Task<string> Receipt(AppSetting s)
        {
            var year = AppRuntime.Now.Year;
            var seqYear = s.ReceiptIncludeYear && s.ReceiptResetYearly ? year : 0;
            var n = await Take("RECEIPT", seqYear);
            return s.ReceiptPrefix + "-" + (s.ReceiptIncludeYear ? year + "-" : "") + n.ToString("D" + s.ReceiptDigits);
        }
    }
}
