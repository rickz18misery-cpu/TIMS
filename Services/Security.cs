using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TireInventoryManagement.Models;

namespace TireInventoryManagement.Services
{
    public enum Permission
    {
        ViewCost, EditCatalog, StockIn, CreatePo, CreateSale, Discount, ProcessReturn,
        VoidReceipt, Transfer, PostAdjustment, ViewReports, ManageAdmin, CountStock
    }

    public static class Permissions
    {
        private static readonly Dictionary<Permission, Role[]> Map = new Dictionary<Permission, Role[]>
        {
            [Permission.ViewCost] = new[] { Role.Manager, Role.Purchasing, Role.Accountant },
            [Permission.EditCatalog] = new[] { Role.Manager, Role.Warehouse, Role.Purchasing },
            [Permission.StockIn] = new[] { Role.Manager, Role.Warehouse, Role.Purchasing },
            [Permission.CreatePo] = new[] { Role.Manager, Role.Purchasing },
            [Permission.CreateSale] = new[] { Role.Manager, Role.Counter },
            [Permission.Discount] = new[] { Role.Manager, Role.Counter },
            [Permission.ProcessReturn] = new[] { Role.Manager, Role.Counter },
            [Permission.VoidReceipt] = new[] { Role.Manager },
            [Permission.Transfer] = new[] { Role.Manager, Role.Warehouse, Role.Technician },
            [Permission.PostAdjustment] = new[] { Role.Manager, Role.Warehouse },
            [Permission.ViewReports] = new[] { Role.Manager, Role.Purchasing, Role.Accountant },
            [Permission.ManageAdmin] = new[] { Role.Manager },
            [Permission.CountStock] = new[] { Role.Manager, Role.Warehouse },
        };

        public static bool Has(Role role, Permission p) => Map[p].Contains(role);

        public static bool Has(this ClaimsPrincipal u, Permission p) => u.Identity != null && u.Identity.IsAuthenticated && Has(u.RoleOf(), p);

        public static Role RoleOf(this ClaimsPrincipal u) =>
            Enum.TryParse<Role>(u.FindFirstValue(ClaimTypes.Role), out var r) ? r : Role.Technician;

        public static bool IsManager(this ClaimsPrincipal u) => u.RoleOf() == Role.Manager;

        public static int UserId(this ClaimsPrincipal u) => int.Parse(u.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    /// <summary>Allows the action if the signed-in user holds any of the listed permissions.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
    public class PermAttribute : Attribute, IAuthorizationFilter
    {
        private readonly Permission[] _perms;
        public PermAttribute(params Permission[] perms) { _perms = perms; }

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var user = context.HttpContext.User;
            if (user.Identity == null || !user.Identity.IsAuthenticated)
            {
                context.Result = new ChallengeResult();
                return;
            }
            if (!_perms.Any(p => user.Has(p))) context.Result = new ForbidResult();
        }
    }
}
