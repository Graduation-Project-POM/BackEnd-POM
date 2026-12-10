using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations;

public class UserTokenConfiguration : IEntityTypeConfiguration<UserToken>
{
    public void Configure(EntityTypeBuilder<UserToken> builder)
    {
        builder.ToTable("UserTokens", t => t.HasCheckConstraint(
            "CK_UserTokens_Purpose",
            "[Purpose] IN ('EmailVerification', 'AccountActivation', 'PasswordReset', 'EmailChange')"));
        builder.HasKey(t => t.Id);

        // No cascade: deleting an account removes its tokens explicitly, in the same
        // transaction, so nothing disappears as a side effect.
        builder.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(t => t.Purpose).IsRequired().HasMaxLength(32);
        builder.Property(t => t.TokenHash).IsRequired().HasMaxLength(128);
        builder.Property(t => t.Email).IsRequired().HasMaxLength(256);

        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.HasIndex(t => new { t.UserId, t.Purpose });
    }
}
