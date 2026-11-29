using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Overfin.Jellyfin;

/// <summary>
/// Lets through only Overfin's key (KeyCheck); anyone else (another
/// administrator, a user, no one signed in) gets a bare 404, as an unknown
/// route does, as if the plugin weren't there. An authorization filter, the
/// first of them: it answers before the request is bound or validated, so a
/// malformed request from anyone else is a 404 too, never a 400 that would
/// show the route exists. The controllers are left open to Jellyfin's own
/// policies ([AllowAnonymous]): "RequiresElevation" would answer 401 to an
/// anonymous caller (and 403 to a user) before any filter. Jellyfin's
/// authentication still reads the request's key on every request (its
/// default scheme), and fills the claims this checks.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class OverfinOnlyAttribute : Attribute, IAuthorizationFilter, IOrderedFilter
{
    /// <summary>
    /// Overfin's key's hash, as the plugin's configuration keeps it; tests
    /// set their own (the plugin's type needs Jellyfin's assemblies).
    /// </summary>
    internal static Func<string?> KeyHash { get; set; } = () => Plugin.Instance?.Configuration.KeyHash;

    /// <inheritdoc />
    public int Order => int.MinValue;

    /// <inheritdoc />
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!IsOverfin(context.HttpContext.User))
        {
            context.Result = Bare404.Instance;
        }
    }

    /// <summary>Whether a request's user is Overfin's key.</summary>
    internal static bool IsOverfin(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return false;
        }

        string? Claim(string type) => user.Claims.FirstOrDefault(c => c.Type == type)?.Value;
        var isApiKey = string.Equals(Claim("Jellyfin-IsApiKey"), "True", StringComparison.OrdinalIgnoreCase);
        return KeyCheck.IsOverfins(KeyHash(), isApiKey, Claim("Jellyfin-Token"));
    }

    // A 404 with no body: [ApiController] would turn NotFoundResult into a
    // problem-details body, which an unknown route doesn't have.
    private sealed class Bare404 : IActionResult
    {
        public static readonly Bare404 Instance = new();

        public Task ExecuteResultAsync(ActionContext context)
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
    }
}
