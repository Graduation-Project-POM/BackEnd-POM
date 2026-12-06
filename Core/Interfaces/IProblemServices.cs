using MIO.Core.DTOs.ProblemDTOs;

namespace MIO2.Core.Interfaces;

public interface IProblemServices
{
    Task<IEnumerable<ProblemResponseDTO>> GetAll();
    Task<ProblemResponseDTO> GetById(int id);
    Task<int> Create(CreateProblemDto dto);
    Task<bool> Update(int id, UpdateProblemDto dto);
    Task<ProblemVersionDto> CreateVersion(int id);
    Task<bool> Delete(int id);
    Task<SubmitSolutionResponseDto> SubmitSolution(int problemId, SubmitSolutionDto dto);
    Task<IEnumerable<SubmissionResponseDto>> GetSubmissions(int problemId, int? contestId = null);
    Task<SubmissionResponseDto> GradeSubmission(int submissionId, GradeSubmissionDto dto);
    Task<IEnumerable<SubmissionResponseDto>> GetMySubmissions();

    Task<BankSubmissionResponseDto> SubmitBankSolution(int problemId, SubmitSolutionDto dto);
    Task<IEnumerable<BankSubmissionResponseDto>> GetBankSubmissions(int problemId);
    Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissions();
    Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissionsForProblem(int problemId);

    Task<IEnumerable<MySolvedProblemSummaryDto>> GetMySolvedProblems();
    Task<MyProblemSolutionsDto?> GetMyProblemSolutions(int problemId);

    Task<MyProblemSolutionsDto?> GetAllProblemSolutions(int problemId);

    Task<MyProblemSolutionsDto?> GetMyDraftsForProblem(int problemId);

    Task<StudentProblemSolutionsDto> GetStudentProblemSolutions(int problemId, bool includeOthers);

    Task DeleteBankSubmission(int submissionId);
    Task<BankSubmissionLimitDto> GetBankSubmissionLimit(int problemId);
    Task SetBankSubmissionVisibility(int submissionId, bool isPublished);
    Task DeleteContestSubmission(int submissionId);
    Task SetContestSubmissionVisibility(int submissionId, bool isPublished);
}