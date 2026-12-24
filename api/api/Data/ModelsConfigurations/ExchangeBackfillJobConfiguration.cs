using api.Cryptos.Models;
using api.Exchanges.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace api.Data.ModelsConfigurations;

public class ExchangeBackfillJobConfiguration : IEntityTypeConfiguration<ExchangeBackfillJob>
{
    public void Configure(EntityTypeBuilder<ExchangeBackfillJob> builder)
    {
        builder.ToTable("ExchangeBackfillJobs");
        builder.Property(x => x.Exchange).HasColumnType("varchar").HasMaxLength(50).IsRequired();
        builder.Property(x => x.Status).HasColumnType("varchar").HasMaxLength(30).IsRequired();
        builder.Property(x => x.LastOrderId).HasColumnType("varchar").HasMaxLength(100);
        builder.Property(x => x.ErrorMessage).HasColumnType("varchar").HasMaxLength(1000);

        builder.HasIndex(x => new { x.UserId, x.AccountId, x.CreatedAtUtc });
        builder.HasIndex(x => new { x.AccountId, x.Exchange })
            .IsUnique()
            .HasFilter("[Status] IN ('Queued', 'Running')");

        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
