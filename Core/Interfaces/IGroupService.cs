using MIO.Core.DTOs.GroupDTOs;

namespace MIO.Core.Interfaces;

public interface IGroupService
{
    Task<IEnumerable<GroupResponseDto>> GetAllAsync(bool includeArchived = false);
    Task<bool> ArchiveAsync(int id);
    Task<GroupResponseDto> GetByIdAsync(int id);

    Task<GroupResponseDto> CreateAsync(CreateGroupDto dto);
    Task<bool> UpdateAsync(int id, UpdateGroupDto dto);
    Task<bool> DeleteAsync(int id);

    Task<AddStudentsToGroupResponseDto> AddStudentsAsync(int groupId, AddStudentsToGroupDto dto);
    Task<bool> RemoveStudentAsync(int groupId, int studentId);
    Task<IEnumerable<GroupStudentDto>> GetStudentsAsync(int groupId);

    Task<bool> AddContestAsync(int groupId, int contestId);
    Task<bool> RemoveContestAsync(int groupId, int contestId);
    Task<IEnumerable<GroupContestDto>> GetContestsAsync(int groupId);

    Task<IEnumerable<GroupContestDto>> GetContestsForStudentAsync(int studentId);

    Task<IEnumerable<GroupResponseDto>> GetGroupsForStudentByUserIdAsync(int userId);
}