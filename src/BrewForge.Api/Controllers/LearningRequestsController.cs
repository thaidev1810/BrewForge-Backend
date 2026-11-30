using BrewForge.Api.Auth;
using BrewForge.Application.Training;
using BrewForge.Domain.Identity;
using Microsoft.AspNetCore.Mvc;
namespace BrewForge.Api.Controllers;
[ApiController]
[Route("api/v1/enrollments/{id:long}/requests")]
[AuthorizeRoles(RoleName.Trainee, RoleName.Trainer)]
public sealed class LearningRequestsController(LearningRequestService requests) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<LearningRequestDto>> List(long id, CancellationToken ct) => requests.ListAsync(id, ct);
    [HttpPost]
    public async Task<IActionResult> Send(long id, LearningRequestCreateRequest request, CancellationToken ct)
    { await requests.SendAsync(id, request, ct); return NoContent(); }
}
