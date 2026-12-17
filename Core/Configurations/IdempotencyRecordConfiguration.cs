using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MIO.Core.Entities;

namespace MIO.Core.Configurations;

public class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("IdempotencyRecords");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Operation).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Key).IsRequired().HasMaxLength(100);
        builder.Property(r => r.RequestHash).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Location).HasMaxLength(512);
        builder.Property(r => r.ResponseType).HasMaxLength(512);

        // One stored result per user, operation and key. Inserting the row inside the operation's
        // transaction also serialises simultaneous requests with the same key: the second waits on
        // this index until the first commits (then replays) or rolls back (then runs itself).
        builder.HasIndex(r => new { r.UserId, r.Operation, r.Key }).IsUnique();

        // Clean-up of expired rows.
        builder.HasIndex(r => r.CreatedAt);
    }
}
