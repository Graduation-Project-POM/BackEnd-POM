using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations
{
    public class ProblemConfiguration : IEntityTypeConfiguration<Problem>
    {
        public void Configure(EntityTypeBuilder<Problem> builder)
        {
            builder.HasOne(p => p.Trainer)
                .WithMany()
                .HasForeignKey(p => p.TrainerID)
                .OnDelete(DeleteBehavior.Restrict);

            // Version lineage. Deleting a root never cascades to its versions.
            builder.HasOne(p => p.OriginProblem)
                .WithMany()
                .HasForeignKey(p => p.OriginProblemId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.Property(p => p.VersionNumber).HasDefaultValue(1);

            // One version number per lineage, also under concurrent creation.
            builder.HasIndex(p => new { p.OriginProblemId, p.VersionNumber })
                .IsUnique()
                .HasFilter("[OriginProblemId] IS NOT NULL");

            builder.ToTable(t =>
            {
                // A root is version 1 and has no origin; a later version has an origin and is 2 or higher.
                t.HasCheckConstraint(
                    "CK_Problems_VersionLineage",
                    "([OriginProblemId] IS NULL AND [VersionNumber] = 1) OR ([OriginProblemId] IS NOT NULL AND [VersionNumber] >= 2)");
                // A problem is never its own origin.
                t.HasCheckConstraint(
                    "CK_Problems_OriginNotSelf",
                    "[OriginProblemId] IS NULL OR [OriginProblemId] <> [ID]");
            });
        }
    }
}