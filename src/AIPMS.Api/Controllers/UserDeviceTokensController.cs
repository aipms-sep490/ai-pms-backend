using AIPMS.Application.Features.Notifications.Abstractions;
using AIPMS.Application.Features.Notifications.Push;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/users/me/device-tokens")]
public sealed class UserDeviceTokensController(IUserDeviceTokenService deviceTokens) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<DeviceTokenDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DeviceTokenDto>> Register(
        [FromBody] RegisterDeviceTokenRequest request,
        CancellationToken ct) =>
        Ok(await deviceTokens.RegisterAsync(request, ct));

    [HttpDelete("{deviceId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Revoke(
        string deviceId,
        CancellationToken ct)
    {
        await deviceTokens.RevokeAsync(deviceId, ct);
        return NoContent();
    }
}
