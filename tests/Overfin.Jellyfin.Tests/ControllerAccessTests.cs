using System;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Overfin.Jellyfin;
using Xunit;

// Who may call the plugin: every controller is for Overfin alone, a
// Jellyfin administrator's key ("RequiresElevation") that is Overfin's
// own (OverfinOnly); none of their actions opened up. A controller added
// later must be named here.
public class ControllerAccessTests
{
    [Fact]
    public void EveryControllerIsOverfinsAlone()
    {
        // Named here: listing the assembly's types would load Jellyfin's,
        // which the tests don't carry.
        foreach (var c in new[] { typeof(OverfinController), typeof(DeliveriesController) })
        {
            Assert.Contains("RequiresElevation", c.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy));
            Assert.NotNull(c.GetCustomAttribute<OverfinOnlyAttribute>());
            Assert.Null(c.GetCustomAttribute<AllowAnonymousAttribute>());
            var actions = c.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any()).ToList();
            Assert.NotEmpty(actions);
            foreach (var m in actions)
            {
                Assert.True(m.GetCustomAttribute<AllowAnonymousAttribute>() is null, c.Name + "." + m.Name + " is opened up");
            }
        }
    }
}
