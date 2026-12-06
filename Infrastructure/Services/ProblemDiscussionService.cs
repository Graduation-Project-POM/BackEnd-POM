using Microsoft.EntityFrameworkCore;
using MIO.Core.Settings;
using MIO.Core.DTOs.ProblemDTOs;
using MIO.Core.Interfaces;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;
using MIO2.Core.Interfaces;

namespace MIO2.Infrastructure.Services;

public class ProblemDiscussionService : IProblemDiscussionService
{
    private readonly AppDbContext _context;
    private readonly ICurrentUserService _currentUser;

    private readonly TimeProvider _time;
    private readonly ProblemAccessService _access;

    private readonly MIO.Infrastructure.Media.MediaService _media;

    public ProblemDiscussionService(AppDbContext context, ICurrentUserService currentUser, TimeProvider timeProvider,
                                    ProblemAccessService access, MIO.Infrastructure.Media.MediaService media)
    {
        _media = media;
        _context = context;
        _currentUser = currentUser;
        _time = timeProvider;
        _access = access;
    }

    /// <summary>
    /// A discussion is reachable exactly when its problem is visible to the caller (shared
    /// rule) and is not hidden from them by a contest they are currently taking part in.
    /// </summary>
    private async Task EnsureDiscussionAccessibleAsync(int problemId)
    {
        await _access.GetViewableAsync(problemId);
        await _access.EnsureBankNotRestrictedAsync(problemId);
    }

    private ProblemCommentDto ToDto(ProblemComment c, bool canModerate) => new()
    {
        Id = c.Id,
        ProblemId = c.ProblemId,
        ParentCommentId = c.ParentCommentId,
        AuthorId = c.UserId,
        AuthorName = c.User == null
            ? string.Empty
            : $"{c.User.FirstName} {c.User.LastName}".Trim(),
        AuthorRole = c.User == null ? string.Empty : c.User.RoleID.ToString(),
        AuthorImageUrl = c.User?.ProfileImageUrl,
        Body = c.Body,
        PhotoUrl = c.PhotoFileKey,
        CreatedAt = c.CreatedAt,
        UpdatedAt = c.UpdatedAt,
        IsMine = c.UserId == _currentUser.UserId,
        CanEdit = c.UserId == _currentUser.UserId,
        CanDelete = c.UserId == _currentUser.UserId || canModerate,
    };

    public async Task<IEnumerable<ProblemCommentDto>> GetDiscussion(int problemId)
    {
        await EnsureDiscussionAccessibleAsync(problemId);
        var canModerate = await _access.CanModerateCommentsAsync(problemId);

        var comments = await _context.ProblemComments
            .AsNoTracking()
            .Where(c => c.ProblemId == problemId)
            .Include(c => c.User)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync();

        var roots = comments
            .Where(c => c.ParentCommentId == null)
            .Select(c => ToDto(c, canModerate))
            .ToList();

        var repliesByParent = comments
            .Where(c => c.ParentCommentId != null)
            .GroupBy(c => c.ParentCommentId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(c => ToDto(c, canModerate)).ToList());

        foreach (var root in roots)
        {
            if (repliesByParent.TryGetValue(root.Id, out var replies))
                root.Replies = replies;
        }

        return roots;
    }

    public async Task<ProblemCommentDto> AddComment(int problemId, CreateProblemCommentDto dto)
    {
        await EnsureDiscussionAccessibleAsync(problemId);

        var body = dto.Body?.Trim();
        if (string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("A message or an image is required", StatusCodes.Status400BadRequest);

        int? parentId = null;
        if (dto.ParentCommentId is int requestedParent)
        {
            var parent = await _context.ProblemComments
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == requestedParent && c.ProblemId == problemId);

            if (parent == null)
                throw new AppException(
                    $"Comment {requestedParent} not found on this problem",
                    StatusCodes.Status404NotFound);

            parentId = parent.ParentCommentId ?? parent.Id;
        }

        // Serialized with the deletion of the caller's account (OD-75d).
        await using var transaction = await _media.BeginOwnerWriteAsync(_currentUser.UserId);
        var photoFileKey = await _media.ResolveAsync(dto.PhotoFileKey, null,
            MIO.Core.Entities.MediaAttachKind.Comment, _currentUser.UserId);

        var comment = new ProblemComment
        {
            ProblemId = problemId,
            UserId = _currentUser.UserId,
            ParentCommentId = parentId,
            Body = body,
            PhotoFileKey = photoFileKey,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        };

        _context.ProblemComments.Add(comment);
        await _context.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();

        await _context.Entry(comment).Reference(c => c.User).LoadAsync();
        return ToDto(comment, await _access.CanModerateCommentsAsync(problemId));
    }

    public async Task<ProblemCommentDto> UpdateComment(int commentId, UpdateProblemCommentDto dto)
    {
        var comment = await _context.ProblemComments
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.Id == commentId);

        // Reaching a comment by its id must not get around the rules of its discussion:
        // a comment on a problem the caller cannot see answers like an unknown comment.
        if (comment == null || !await CanSeeProblemAsync(comment.ProblemId))
            throw new AppException($"Comment {commentId} not found", StatusCodes.Status404NotFound);

        if (comment.UserId != _currentUser.UserId)
            throw new AppException("You can only edit your own messages", StatusCodes.Status403Forbidden);

        await _access.EnsureBankNotRestrictedAsync(comment.ProblemId);

        var body = dto.Body?.Trim();
        if (string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("A message or an image is required", StatusCodes.Status400BadRequest);

        await using var transaction = await _media.BeginOwnerWriteAsync(_currentUser.UserId);   // OD-75d
        comment.Body = body;
        comment.PhotoFileKey = await _media.ResolveAsync(dto.PhotoFileKey, comment.PhotoFileKey,
            MIO.Core.Entities.MediaAttachKind.Comment, _currentUser.UserId);
        comment.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await _context.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();
        return ToDto(comment, await _access.CanModerateCommentsAsync(comment.ProblemId));
    }

    public async Task DeleteComment(int commentId)
    {
        var comment = await _context.ProblemComments
            .FirstOrDefaultAsync(c => c.Id == commentId);

        if (comment == null)
            throw new AppException($"Comment {commentId} not found", StatusCodes.Status404NotFound);

        // Authors may remove their own comment. Anyone else needs moderation rights on
        // this particular problem: an admin, or a trainer who owns the problem or manages
        // a contest that contains it. Being a trainer is not enough by itself.
        var isAuthor = comment.UserId == _currentUser.UserId;
        if (!isAuthor && !await _access.CanModerateCommentsAsync(comment.ProblemId))
            throw new AppException(
                "FORBIDDEN",
                "You can only delete your own messages, or messages on problems you manage.",
                StatusCodes.Status403Forbidden);

        // A student cannot act on a discussion that is currently hidden from them.
        await _access.EnsureBankNotRestrictedAsync(comment.ProblemId);

        if (comment.ParentCommentId == null)
        {
            var replies = await _context.ProblemComments
                .Where(c => c.ParentCommentId == comment.Id)
                .ToListAsync();

            if (replies.Count > 0)
                _context.ProblemComments.RemoveRange(replies);
        }

        _context.ProblemComments.Remove(comment);
        await _context.SaveChangesAsync();
    }

    private async Task<bool> CanSeeProblemAsync(int problemId)
    {
        var problem = await _context.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == problemId);
        return problem != null && await _access.CanViewAsync(problem);
    }
}
