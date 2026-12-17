using MIO.API.Idempotency;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Core.DTOs.ContestDTOs;
using MIO.Core.DTOs.ProblemDTOs;
using MIO2.Core.Entities;
using MIO.Core.Interfaces;

namespace MIO.API.Controllers;

[ApiController]
[Route("[Controller]")]
[Authorize]
public class ContestController  : ControllerBase
{
private readonly IContestService _contestService;
    
public ContestController(IContestService contestService) 
{
    _contestService = contestService;
}

    [HttpPost]
    [Authorize(Roles = "Admin,Trainer")]
    [Idempotent("contest.create")]
    public async Task<ActionResult<Contest>> CreateContest(createContestDTO contestDto)
    {
        var Contest = await _contestService.CreateContest(contestDto);
        
        return new OkObjectResult(new
        {
            message = "Contest Created successfully",
            ContestID = Contest.Id
        });
        
    }
    
    [HttpPost("{contestId}/students")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<IActionResult> AddStudents(int contestId, [FromBody] AddStudentsToContestDTO dto)
    {
        var result = await _contestService.AddStudentToContest(contestId, dto);
        return Ok(result);
    }
    
    [HttpGet]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult<List<ContestDTO>>> GetContests()
    {
        var contests = await _contestService.GetContests();
        return Ok(contests);
    }

    [HttpGet("{contestId}")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<ActionResult<ContestDTO>> GetContestById(int contestId)
    {
        var contest = await _contestService.GetContestById(contestId);
        return Ok(contest);
    }

    [HttpGet("{contestId}/students")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<ActionResult<ContestsStudentsResponseDTO>> GetContestsStudents(int contestId)
    {
        var students= await _contestService.GetContestsStudents(contestId);
        return Ok(students);
    }

    [HttpGet("{contestId}/problems")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<ActionResult<List<ProblemResponseDTO>>> GetContestProblems(int contestId)
    {
        var problems = await _contestService.GetContestProblems(contestId);
        return Ok(problems);
    }


    [HttpGet("{contestId}/my-problems")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<List<StudentContestProblemDto>>> GetMyContestProblems(int contestId)
    {
        var problems = await _contestService.GetContestProblemsForStudent(contestId);
        return Ok(problems);
    }
    
    [HttpGet("{contestId}/leaderboard")]
    public async Task<ActionResult<List<ContestLeaderboardEntryDTO>>> GetContestLeaderboard(int contestId)
    {
        var leaderboard = await _contestService.GetContestLeaderboard(contestId);
        return Ok(leaderboard);
    }

    [HttpPut("{contestId}")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<IActionResult> UpdateContest(int contestId, UpdateContestDTO dto)
    {
        var result = await _contestService.UpdateContest(contestId, dto);
        return Ok(result);
    }
    
    // Cancels an upcoming or running contest. Permanent: there is no way to reactivate.
    [HttpPost("{contestId}/cancel")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<ActionResult<ContestDTO>> CancelContest(int contestId)
    {
        var result = await _contestService.CancelContest(contestId);
        return Ok(result);
    }

    [HttpDelete("{contestId}")]
    [Authorize(Policy = "ContestOwnerOrAdmin")]
    public async Task<IActionResult> DeleteContest(int contestId)
    {
        await _contestService.DeleteContest(contestId);
        return NoContent(); // 204
    }
    
}