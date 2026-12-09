using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations;

public class EmailOutboxMessageConfiguration : IEntityTypeConfiguration<EmailOutboxMessage>
{
    public void Configure(EntityTypeBuilder<EmailOutboxMessage> builder)
    {
        builder.ToTable("EmailOutbox", t =>
        {
            t.HasCheckConstraint("CK_EmailOutbox_State",
                "[State] IN ('Pending', 'Processing', 'RetryScheduled', 'Sent', 'Failed', 'Expired', 'Superseded', 'Suppressed')");
            t.HasCheckConstraint("CK_EmailOutbox_Attempts", "[Attempts] >= 0");
        });
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Kind).IsRequired().HasMaxLength(32);
        builder.Property(m => m.State).IsRequired().HasMaxLength(16);
        builder.Property(m => m.Recipient).IsRequired().HasMaxLength(256);
        builder.Property(m => m.Parameters).HasMaxLength(2000);
        builder.Property(m => m.Provider).HasMaxLength(16);
        builder.Property(m => m.ProviderMessageId).HasMaxLength(200);
        builder.Property(m => m.LastError).HasMaxLength(200);

        // No foreign keys: an account or token may be deleted while its message waits; the
        // dispatcher then finds it missing and does not send.

        // The dispatcher's query: due messages in order.
        builder.HasIndex(m => new { m.State, m.NextAttemptAt });
        // Clean-up of finished messages, and supersession of an account's waiting messages.
        builder.HasIndex(m => m.CompletedAt);
        builder.HasIndex(m => new { m.UserId, m.State });
    }
}
