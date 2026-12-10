using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations;

public class GroupContestConfiguration : IEntityTypeConfiguration<GroupContest>
{
    public void Configure(EntityTypeBuilder<GroupContest> builder)
    {
        builder.HasIndex(gc => new { gc.GroupId, gc.ContestId }).IsUnique();

        // Relationships (formerly in the duplicate GroupContestConfigurtaion class, ARCH-08).
        builder.HasOne(gc => gc.Group)
            .WithMany(g => g.GroupContests)
            .HasForeignKey(gc => gc.GroupId);

        builder.HasOne(gc => gc.Contest)
            .WithMany()
            .HasForeignKey(gc => gc.ContestId);
    }
}
