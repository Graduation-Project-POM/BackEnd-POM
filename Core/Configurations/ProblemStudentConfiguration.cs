using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO2.Core.Entities;

namespace MIO.Core.Configurations;

public class ProblemStudentConfiguration : IEntityTypeConfiguration<ProblemStudent>
{
    public void Configure(EntityTypeBuilder<ProblemStudent> builder)
    {
        
        // One submission per student per problem *per contest*.
        builder.HasIndex(ps => new { ps.ContestId, ps.ProblemId, ps.StudentId }).IsUnique();

        // Contests are archived, never hard-deleted, so a submission always keeps
        // its contest; Restrict guarantees that at the database level.
        builder.HasOne(ps => ps.Contest)
            .WithMany()
            .HasForeignKey(ps => ps.ContestId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(ps => ps.Problem)
            .WithMany(p => p.ProblemStudents)
            .HasForeignKey(ps => ps.ProblemId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(ps => ps.Student)
            .WithMany(s => s.ProblemStudents)
            .HasForeignKey(ps => ps.StudentId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
