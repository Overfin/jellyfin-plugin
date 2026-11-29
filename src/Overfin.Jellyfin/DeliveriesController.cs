using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Overfin.Jellyfin;

/// <summary>A delivery refused: its closed code.</summary>
public sealed record RefusedAnswer(string Refused);

/// <summary>
/// Deliveries' routes, for Overfin alone: remuxes and transcodes made by
/// Jellyfin's own transcoder for Overfin's orders (IDs and closed values;
/// never a path, a URL or an argument).
/// </summary>
[ApiController]
[Route("Overfin")]
[AllowAnonymous] // OverfinOnly decides, first: a 404 to anyone else
[OverfinOnly]
public partial class DeliveriesController : ControllerBase
{
    private readonly Deliveries _deliveries;

    public DeliveriesController(Deliveries deliveries)
    {
        _deliveries = deliveries;
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex DeliveryId();

    /// <summary>GET /Overfin/Encoders: what this Jellyfin encodes now.</summary>
    [HttpGet("Encoders")]
    public ActionResult<EncodersAnswer> Encoders() => _deliveries.Encoders();

    /// <summary>
    /// POST /Overfin/Deliveries: starts one; 201 with its ID, what Jellyfin
    /// made and its media playlist, once Jellyfin made the first segment
    /// exactly as ordered; 409 with a closed code otherwise.
    /// </summary>
    [HttpPost("Deliveries")]
    public async Task<IActionResult> Start([FromBody] DeliveryOrder order, CancellationToken cancel)
    {
        var token = User.Claims.FirstOrDefault(c => c.Type == "Jellyfin-Token")?.Value;
        if (string.IsNullOrEmpty(token))
        {
            return NotFound();
        }

        try
        {
            var made = await _deliveries.StartAsync(order, token, cancel).ConfigureAwait(false);
            return StatusCode(StatusCodes.Status201Created, made);
        }
        catch (DeliveryRefusedException e)
        {
            return Conflict(new RefusedAnswer(e.Code));
        }
    }

    /// <summary>POST /Overfin/Deliveries/{id}/Ping: its player is still there; 404 when it's over.</summary>
    [HttpPost("Deliveries/{id}/Ping")]
    public IActionResult Ping(string id) =>
        DeliveryId().IsMatch(id) && _deliveries.Ping(id) ? NoContent() : NotFound();

    /// <summary>DELETE /Overfin/Deliveries/{id}: stops it; 404 when there's none.</summary>
    [HttpDelete("Deliveries/{id}")]
    public async Task<IActionResult> Stop(string id) =>
        DeliveryId().IsMatch(id) && await _deliveries.StopAsync(id).ConfigureAwait(false) ? NoContent() : NotFound();

    /// <summary>DELETE /Overfin/Deliveries: stops every one (Overfin starting).</summary>
    [HttpDelete("Deliveries")]
    public async Task<IActionResult> Clear()
    {
        await _deliveries.ClearAsync().ConfigureAwait(false);
        return NoContent();
    }
}
