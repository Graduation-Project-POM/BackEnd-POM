using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;

namespace MIO.API.Controllers;

/// <summary>
/// System settings (D-01, D-02, OD-32). Reading needs a signed-in account with normal
/// access; changing needs an administrator. Only the named settings are returned —
/// never the table, configuration values or anything internal.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SettingsController : ControllerBase
{
    private readonly SystemSettingsService _settings;
    private readonly ICurrentUserService _currentUser;

    public SettingsController(SystemSettingsService settings, ICurrentUserService currentUser)
    {
        _settings = settings;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult> Get()
    {
        return Ok(new
        {
            problemBank = await ProblemBankAsync()
        });
    }

    [HttpGet("problem-bank")]
    public async Task<ActionResult> GetProblemBank() => Ok(await ProblemBankAsync());

    [HttpPut("problem-bank")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> UpdateProblemBank([FromBody] JsonElement body)
    {
        var limit = SystemSettingsService.ParseBankSubmissionLimit(body);
        await _settings.SetBankSubmissionLimitAsync(limit, _currentUser.UserId);
        return Ok(await ProblemBankAsync());
    }

    private async Task<object> ProblemBankAsync() => new
    {
        maxSubmissionsPerStudentPerProblem = await _settings.GetBankSubmissionLimitAsync(),
        minimum = SystemSettingsService.MinBankSubmissionLimit,
        maximum = SystemSettingsService.MaxBankSubmissionLimit
    };
}
