using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO2.Core.Entities;

namespace MIO.Core.Configurations;

public class GalleryConfiguration : IEntityTypeConfiguration<Gallery>
{
    public void Configure(EntityTypeBuilder<Gallery> builder)
    {
        builder.ToTable("Gallery", t =>
        {
            t.HasCheckConstraint("CK_Gallery_PublishedNotRemoved", "[IsPublished] = 0 OR [IsDeleted] = 0");
            t.HasCheckConstraint("CK_Gallery_Uploader", "[UploadedByID] IS NULL OR [UploadedByID] = [AddedByUserId]");
            t.HasCheckConstraint("CK_Gallery_PublicationAudit",
                "([PublishedAt] IS NULL AND [PublishedByUserId] IS NULL) OR ([PublishedAt] IS NOT NULL AND [PublishedByUserId] IS NOT NULL)");
            t.HasCheckConstraint("CK_Gallery_PublishedHasAudit", "[IsPublished] = 0 OR [PublishedAt] IS NOT NULL");
        });

        builder.Property(g => g.FileKey).IsRequired().HasMaxLength(500);
        builder.Property(g => g.RefType).HasMaxLength(50);
        builder.Property(g => g.Title).HasMaxLength(200);
        builder.Property(g => g.Description).HasMaxLength(2000);

        builder.HasOne(g => g.User)
            .WithMany()
            .HasForeignKey(g => g.UploadedByID)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(g => g.Id)
            .HasDatabaseName("IX_Gallery_Published")
            .HasFilter("[IsPublished] = 1 AND [IsDeleted] = 0");

        foreach (var name in new[]
                 {
                     nameof(Gallery.AddedByUserId), nameof(Gallery.UploadedByID), nameof(Gallery.FileKey),
                     nameof(Gallery.IsPublished), nameof(Gallery.PublishedAt), nameof(Gallery.PublishedByUserId),
                 })
            builder.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
