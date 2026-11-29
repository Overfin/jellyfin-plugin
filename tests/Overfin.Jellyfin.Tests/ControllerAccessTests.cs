using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Overfin.Jellyfin;
using Xunit;

// Who may call the plugin: every controller is for Overfin alone, its key
// (OverfinOnly), checked first, before Jellyfin's policies or the request's
// binding; anyone else gets the 404 of an unknown route. A controller added
// later must be named here.
public class ControllerAccessTests
{
    // Named here: listing the assembly's types would load Jellyfin's,
    // which the tests don't carry.
    private static readonly Type[] Controllers = [typeof(OverfinController), typeof(DeliveriesController)];

    [Fact]
    public void EveryControllerIsOverfinsAlone()
    {
        foreach (var c in Controllers)
        {
            Assert.NotNull(c.GetCustomAttribute<OverfinOnlyAttribute>());
            // No Jellyfin policy: it would answer 401 or 403 before the gate.
            Assert.Empty(c.GetCustomAttributes<AuthorizeAttribute>());
            var actions = c.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any()).ToList();
            Assert.NotEmpty(actions);
            foreach (var m in actions)
            {
                Assert.True(!m.GetCustomAttributes<AuthorizeAttribute>().Any(), c.Name + "." + m.Name + " has a policy of its own");
            }
        }

        // An authorization filter, first of all: before binding and validation.
        var gate = new OverfinOnlyAttribute();
        Assert.IsAssignableFrom<IAuthorizationFilter>(gate);
        Assert.Equal(int.MinValue, gate.Order);
    }

    // ---- The gate, in a server ------------------------------------------------

    private const string OverfinsKey = "overfins-own-key";

    // Jellyfin's authentication as far as the gate sees it: the claims of
    // a key, a user's token or no one.
    private sealed class Who(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            (string Token, bool ApiKey)? who = Request.Headers["X-Who"].ToString() switch
            {
                "overfin" => (OverfinsKey, true),
                "other-key" => ("another-admins-key", true),
                "admin" => ("an-admins-session", false),
                _ => null,
            };
            if (who is not { } w)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Role, "Administrator"),
                new Claim("Jellyfin-Token", w.Token),
                new Claim("Jellyfin-IsApiKey", w.ApiKey ? "True" : "False"),
            ], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    // The plugin's controllers alone, as Jellyfin adds a plugin's.
    private sealed class Only : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var c in Controllers)
            {
                feature.Controllers.Add(c.GetTypeInfo());
            }
        }
    }

    // Past the gate, a controller would be made: here, it says it was
    // reached (making one needs Jellyfin's assemblies).
    private sealed class Reached : Exception;

    private sealed class NoActivator : IControllerActivator
    {
        public object Create(ControllerContext context) => throw new Reached();

        public void Release(ControllerContext context, object controller)
        {
        }
    }

    private static async Task<(WebApplication App, HttpClient Client)> Server()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, Who>("Test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy("RequiresElevation", p => p.RequireRole("Administrator")));
        builder.Services.AddSingleton<IControllerActivator, NoActivator>();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m =>
        {
            m.ApplicationParts.Clear();
            m.FeatureProviders.Add(new Only());
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseRouting();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static HttpRequestMessage Ask(HttpMethod method, string path, string? who, string? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        if (who is not null)
        {
            req.Headers.Add("X-Who", who);
        }

        if (body is not null)
        {
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return req;
    }

    // Anyone but Overfin: a bare 404 on every route, a malformed request
    // as well (never a 400 or a 401 that would show the plugin is there),
    // the same as a route that doesn't exist.
    [Fact]
    public async Task AnyoneElseGetsANotFound()
    {
        OverfinOnlyAttribute.KeyHash = () => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OverfinsKey)));
        var (app, client) = await Server();
        await using var _ = app;
        var routes = new (HttpMethod Method, string Path, string? Body)[]
        {
            (HttpMethod.Post, "/Overfin/Deliveries", "{ not json"),
            (HttpMethod.Post, "/Overfin/Deliveries", "{\"ItemId\": 12}"),
            (HttpMethod.Get, "/Overfin/Subtitles/" + Guid.NewGuid() + "/a/1?from=abc&to=", null),
            (HttpMethod.Get, "/Overfin/Frame/" + Guid.NewGuid() + "/a?at=abc", null),
            (HttpMethod.Get, "/Overfin/Items?limit=abc", null),
            (HttpMethod.Get, "/Overfin/Info", null),
            (HttpMethod.Get, "/Overfin/Encoders", null),
            (HttpMethod.Delete, "/Overfin/Deliveries", null),
            (HttpMethod.Post, "/Overfin/Deliveries/" + new string('a', 32) + "/Ping", null),
            (HttpMethod.Get, "/Overfin/NoSuchRoute", null),
        };
        foreach (var who in new string?[] { null, "admin", "other-key" })
        {
            foreach (var (method, path, body) in routes)
            {
                using var res = await client.SendAsync(Ask(method, path, who, body));
                Assert.True(res.StatusCode == HttpStatusCode.NotFound, $"{who ?? "anonymous"} {method} {path}: {(int)res.StatusCode}");
                Assert.Empty(await res.Content.ReadAsByteArrayAsync());
                Assert.Null(res.Content.Headers.ContentType);
            }
        }

        // Overfin's key goes past it, to the controller.
        foreach (var (method, path, body) in routes.SkipLast(1))
        {
            await Assert.ThrowsAsync<Reached>(() => client.SendAsync(Ask(method, path, "overfin", body)));
        }
    }

    // The filter alone: Overfin's key passes, nothing else does, and no
    // hash set (Overfin hasn't yet) lets no one in.
    [Fact]
    public void TheGateItself()
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OverfinsKey)));
        ClaimsPrincipal User(string token, bool apiKey) => new(new ClaimsIdentity(
            [new Claim("Jellyfin-Token", token), new Claim("Jellyfin-IsApiKey", apiKey ? "True" : "False")], "Test"));
        AuthorizationFilterContext Context(ClaimsPrincipal user) => new(
            new ActionContext(new DefaultHttpContext { User = user }, new RouteData(), new ActionDescriptor()), []);

        OverfinOnlyAttribute.KeyHash = () => hash;
        var gate = new OverfinOnlyAttribute();
        var overfin = Context(User(OverfinsKey, true));
        gate.OnAuthorization(overfin);
        Assert.Null(overfin.Result);
        foreach (var other in new[] { Context(User(OverfinsKey, false)), Context(User("another", true)), Context(new ClaimsPrincipal()) })
        {
            gate.OnAuthorization(other);
            Assert.NotNull(other.Result);
        }

        OverfinOnlyAttribute.KeyHash = () => null;
        var none = Context(User(OverfinsKey, true));
        gate.OnAuthorization(none);
        Assert.NotNull(none.Result);
    }
}
