using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations;

public class MediaUploadConfiguration : IEntityTypeConfiguration<MediaUpload>
{
    public void Configure(EntityTypeBuilder<MediaUpload> builder)
    {
        builder.ToTable("Uploads", t =>
        {
            t.HasCheckConstraint("CK_Uploads_Provider", "[Provider] IN ('Local', 'S3')");
            t.HasCheckConstraint("CK_Uploads_Purpose", "[Purpose] IN ('Content', 'ProfileImage', 'Gallery')");
            t.HasCheckConstraint("CK_Uploads_AttachedKind",
                "[AttachedKind] IS NULL OR [AttachedKind] IN ('Problem', 'ContestSolution', 'BankSolution', 'Comment', 'Profile', 'Gallery')");
            t.HasCheckConstraint("CK_Uploads_SizeBytes", "[SizeBytes] >= 0");
            t.HasCheckConstraint("CK_Uploads_Owner", "[OwnerUserId] IS NULL OR [OwnerUserId] = [UploadedByUserId]");
        });
        builder.HasKey(u => u.Id);
        builder.Property(u => u.Id).ValueGeneratedNever();
        builder.Property(u => u.Provider).IsRequired().HasMaxLength(10);
        builder.Property(u => u.StorageKey).IsRequired().HasMaxLength(300);
        builder.Property(u => u.Purpose).IsRequired().HasMaxLength(20);
        builder.Property(u => u.ContentType).IsRequired().HasMaxLength(100);
        builder.Property(u => u.AttachedKind).HasMaxLength(30);

        builder.HasOne<User>().WithMany().HasForeignKey(u => u.OwnerUserId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(u => u.StorageKey).IsUnique();
        builder.HasIndex(u => new { u.OwnerUserId, u.CreatedAt });
        builder.HasIndex(u => new { u.UploadedByUserId, u.CreatedAt });

        foreach (var property in builder.Metadata.GetProperties())
            property.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
