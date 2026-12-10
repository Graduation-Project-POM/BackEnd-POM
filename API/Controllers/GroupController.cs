using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Core.DTOs;
using MIO.Core.Interfaces;
using MIO.Core.DTOs.GroupDTOs;

namespace MIO.API.Controllers;

[ApiController]
[Route("[Controller]")]
[Authorize]
public class GroupController : ControllerBase
{
    private readonly IGroupService _groupService;
    private readonly ICurrentUserService _currentUser;

    public GroupController(IGroupService groupService, ICurrentUserService currentUser)
    {
        _groupService = groupService;
        _currentUser = currentUser;
    }

    [HttpGet]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult<IEnumerable<GroupResponseDto>>> GetAll([FromQuery] bool includeArchived = false)
    {
        var groups = await _groupService.GetAllAsync(includeArchived);
        return Ok(groups);
    }

    [HttpPost("{id:int}/archive")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> Archive(int id)
    {
        await _groupService.ArchiveAsync(id);
        return Ok(new { message = "Group archived" });
    }

    [HttpGet("my")]
    [Authorize(Roles = "Student")]
    public async Task<ActionResult<IEnumerable<GroupResponseDto>>> GetMyGroups()
    {
        var groups = await _groupService.GetGroupsForStudentByUserIdAsync(_currentUser.UserId);
        return Ok(groups);
    }

    [HttpGet("{id:int}")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult<GroupResponseDto>> GetById(int id)
    {
        var group = await _groupService.GetByIdAsync(id);
        return Ok(group);
    }

    [HttpPost]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> Create(CreateGroupDto dto)
    {
        var created = await _groupService.CreateAsync(dto);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, new
        {
            message = "Group created successfully",
            groupId = created.Id
        });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> Update(int id, UpdateGroupDto dto)
    {
        await _groupService.UpdateAsync(id, dto);
        return Ok(new { message = "Group updated successfully" });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> Delete(int id)
    {
        await _groupService.DeleteAsync(id);
        return Ok(new { message = "Group deleted successfully" });
    }

    [HttpGet("{id}/students")]
    [Authorize(Policy = "GroupMemberOrAdminOrTrainer")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IEnumerable<GroupStudentDto>>> GetStudents(int id)
    {
        var students = await _groupService.GetStudentsAsync(id);
        return Ok(students);
    }

    [HttpPost("{id}/students")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> AddStudents(int id, AddStudentsToGroupDto dto)
    {
        var result = await _groupService.AddStudentsAsync(id, dto);
        return Ok(result);
    }

    
    [HttpDelete("{id}/students/{studentId}")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> RemoveStudent(int id, int studentId)
    {
        await _groupService.RemoveStudentAsync(id, studentId);
        return Ok(new { message = "Student removed from group successfully" });
    }

    [HttpGet("{id}/contests")]
    [Authorize(Policy = "GroupMemberOrAdminOrTrainer")]
    public async Task<ActionResult<IEnumerable<GroupContestDto>>> GetContests(int id)
    {
        var contests = await _groupService.GetContestsAsync(id);
        return Ok(contests);
    }

    
    [HttpPost("{id}/contests")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> AddContest(int id, AddContestToGroupDto dto)
    {
        await _groupService.AddContestAsync(id, dto.ContestId);
        return Ok(new { message = "Contest added to group successfully" });
    }

    [HttpDelete("{id}/contests/{contestId}")]
    [Authorize(Roles = "Admin,Trainer")]
    public async Task<ActionResult> RemoveContest(int id, int contestId)
    {
        await _groupService.RemoveContestAsync(id, contestId);
        return Ok(new { message = "Contest removed from group successfully" });
    }

    [HttpGet("student/{studentId}/contests")]
    [Authorize(Roles = "Admin,Trainer,Student")]
    public async Task<ActionResult<IEnumerable<GroupContestDto>>> GetContestsForStudent(int studentId)
    {
        var contests = await _groupService.GetContestsForStudentAsync(studentId);
        return Ok(contests);
    }
}