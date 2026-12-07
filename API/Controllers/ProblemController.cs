using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Core.DTOs.ProblemDTOs;
using MIO2.Core.Interfaces;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ProblemsController : ControllerBase
{
    private readonly IProblemServices _Problemservice;
    private readonly MIO.Infrastructure.Media.MediaService _media;
    private readonly MIO.Core.Interfaces.ICurrentUserService _currentUser;

    public ProblemsController(IProblemServices problemservice,
                              MIO.Infrastructure.Media.MediaService media,
                              MIO.Core.Interfaces.ICurrentUserService currentUser)
    {
        _Problemservice = problemservice;
        _media = media;
        _currentUser = currentUser;
    }


    /// <summary>
    /// Uploads an image for a problem statement, solution or comment (Phase 5). The file is
    /// checked by content, stored privately and registered to the caller. Store "fileKey"
    /// in the record; "url" is a short-lived preview link and must not be stored.
    /// Same as POST /api/Media/images?purpose=content.
    /// </summary>
    [HttpPost("upload-image")]
    [Authorize(Roles = "Admin,Trainer,Student")]
    public async Task<ActionResult> UploadImage()
    {
        MIO.API.Media.UploadReader.RejectDeclaredOversize(Request, _media.Options.MaxImageBytes);
        await _media.BeginUploadAsync(_currentUser.UserId);
        var file = await MIO.API.Media.UploadReader.ReadSingleFileAsync(Request, _media.Options.MaxImageBytes);
        var result = await _media.UploadImageAsync(file.Content, file.FileName, file.ContentType,
            MIO.Core.Entities.MediaPurpose.Content, _currentUser.UserId);
        Response.Headers.CacheControl = "no-store, private";
        return Ok(new
        {
            fileKey = result.FileKey,
            url = result.Url,
            contentType = result.ContentType,
            size = result.SizeBytes,
            expiresInSeconds = (int)_media.Options.LinkLifetime.TotalSeconds,
        });
    }
    // public ProblemsController(IProblemServices problemservice,IS3Service s3Service)
    // {
    //     _Problemservice = problemservice;
    //     _s3Service = s3Service;
    // }
    [HttpGet]
    [Authorize(Roles ="Admin,Trainer,Student")]
    public async Task<ActionResult<IEnumerable<ProblemResponseDTO>>> GetAll()
    {
        return Ok(await _Problemservice.GetAll());
    }

    [HttpGet("{id}")]
    [Authorize(Roles ="Admin,Trainer,Student")]
    public async Task<ActionResult<ProblemResponseDTO>> Get(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");
        
        var result = await _Problemservice.GetById(id);
        return Ok(result);
    }

    // [HttpPost("upload-url")]            
    // [Authorize(Roles = "Admin,Trainer")]
    // public ActionResult GetUploadUrl([FromQuery] string fileName, [FromQuery] string contentType)
    // {
    //     var (fileKey, preSignedUrl) = _s3Service.CreateUploadURL(fileName, contentType);
    //     
    //     return Ok(new { fileKey, preSignedUrl });
    // }
    
    [HttpPost]
    [Authorize(Roles ="Admin,Trainer")]
    public async Task<ActionResult> Create([FromBody] CreateProblemDto dto)
    {
        var id = await _Problemservice.Create(dto);
        return CreatedAtAction("Get", new { id }, new { problemId = id });
    }

    // POST /Problem/5/versions — new version (a separate, unpublished problem) of a
    // problem whose content is frozen because a contest relies on it.
    [HttpPost("{id}/versions")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult<ProblemVersionDto>> CreateVersion(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        var version = await _Problemservice.CreateVersion(id);
        return CreatedAtAction("Get", new { id = version.Id }, version);
    }

    [HttpPut("{id}")]
    [Authorize(Roles ="Admin,Trainer")]
    public async Task<ActionResult> Update(int id, UpdateProblemDto dto)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");
        
        var success = await _Problemservice.Update(id, dto);
       

        return Ok(new
        {
            message = "Problem updated successfully",
            ProblemId = id
        });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles ="Admin,Trainer")]
    public async Task<ActionResult> Delete(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");
        
        var success = await _Problemservice.Delete(id);
      

        return Ok(new
        {
            message = "Problem deleted successfully",
            ProblemId = id
        });
    }
    
    [HttpPost("{id}/submit")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> SubmitSolution(int id, SubmitSolutionDto dto)
    {
        var result = await _Problemservice.SubmitSolution(id, dto);
        return Ok(result);
    }

    [HttpGet("{id}/submissions")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult<IEnumerable<SubmissionResponseDto>>> GetSubmissions(int id, [FromQuery] int? contestId)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        return Ok(await _Problemservice.GetSubmissions(id, contestId));
    }

    [HttpGet("my/submissions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<IEnumerable<SubmissionResponseDto>>> GetMySubmissions()
    {
        return Ok(await _Problemservice.GetMySubmissions());
    }

    [HttpPut("submissions/{submissionId}/grade")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> GradeSubmission(int submissionId, GradeSubmissionDto dto)
    {
        if (submissionId <= 0)
            return BadRequest("Invalid ID");

        var result = await _Problemservice.GradeSubmission(submissionId, dto);
        return Ok(result);
    }


    [HttpPost("{id}/bank-submit")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> SubmitBankSolution(int id, SubmitSolutionDto dto)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        var result = await _Problemservice.SubmitBankSolution(id, dto);
        return Ok(result);
    }

    [HttpGet("{id}/bank/submission-limit")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<BankSubmissionLimitDto>> GetBankSubmissionLimit(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        return Ok(await _Problemservice.GetBankSubmissionLimit(id));
    }

    [HttpGet("{id}/bank-submissions")]
    [Authorize(Roles = "Admin,Trainer,Student")]
    public async Task<ActionResult<IEnumerable<BankSubmissionResponseDto>>> GetBankSubmissions(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        return Ok(await _Problemservice.GetBankSubmissions(id));
    }

    [HttpGet("bank/my-submissions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<IEnumerable<BankSubmissionResponseDto>>> GetMyBankSubmissions()
    {
        return Ok(await _Problemservice.GetMyBankSubmissions());
    }

    [HttpGet("{id}/bank/my-submissions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<IEnumerable<BankSubmissionResponseDto>>> GetMyBankSubmissionsForProblem(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        return Ok(await _Problemservice.GetMyBankSubmissionsForProblem(id));
    }

    [HttpGet("my-solutions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<IEnumerable<MySolvedProblemSummaryDto>>> GetMySolvedProblems()
    {
        return Ok(await _Problemservice.GetMySolvedProblems());
    }

    [HttpGet("{id}/my-solutions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<MyProblemSolutionsDto>> GetMyProblemSolutions(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        var result = await _Problemservice.GetMyProblemSolutions(id);
        if (result == null) return NotFound();
        return Ok(result);
    }

    [HttpGet("{id}/all-solutions")]
    [Authorize(Roles = "Admin,Trainer,Student")]
    public async Task<ActionResult<MyProblemSolutionsDto>> GetAllProblemSolutions(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        var result = await _Problemservice.GetAllProblemSolutions(id);
        if (result == null) return NotFound();
        return Ok(result);
    }

    // Student Problem Bank: own submissions always; other students' published
    // submissions only when includeOthers=true.
    [HttpGet("{id}/bank/solutions")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<StudentProblemSolutionsDto>> GetStudentProblemSolutions(int id, [FromQuery] bool includeOthers = false)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        return Ok(await _Problemservice.GetStudentProblemSolutions(id, includeOthers));
    }

    [HttpGet("{id}/my-drafts")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<MyProblemSolutionsDto>> GetMyDraftsForProblem(int id)
    {
        if (id <= 0)
            return BadRequest("Invalid ID");

        var result = await _Problemservice.GetMyDraftsForProblem(id);
        if (result == null) return NotFound();
        return Ok(result);
    }

    [HttpDelete("bank-submissions/{submissionId}")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> DeleteBankSubmission(int submissionId)
    {
        if (submissionId <= 0) return BadRequest("Invalid ID");
        await _Problemservice.DeleteBankSubmission(submissionId);
        return NoContent();
    }

    [HttpPatch("bank-submissions/{submissionId}/visibility")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> SetBankSubmissionVisibility(int submissionId, [FromBody] UpdateSubmissionVisibilityDto dto)
    {
        if (submissionId <= 0) return BadRequest("Invalid ID");
        await _Problemservice.SetBankSubmissionVisibility(submissionId, dto.IsPublished!.Value);
        return NoContent();
    }

    [HttpDelete("submissions/{submissionId}")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> DeleteContestSubmission(int submissionId)
    {
        if (submissionId <= 0) return BadRequest("Invalid ID");
        await _Problemservice.DeleteContestSubmission(submissionId);
        return NoContent();
    }

    [HttpPatch("submissions/{submissionId}/visibility")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult> SetContestSubmissionVisibility(int submissionId, [FromBody] UpdateSubmissionVisibilityDto dto)
    {
        if (submissionId <= 0) return BadRequest("Invalid ID");
        await _Problemservice.SetContestSubmissionVisibility(submissionId, dto.IsPublished!.Value);
        return NoContent();
    }

}