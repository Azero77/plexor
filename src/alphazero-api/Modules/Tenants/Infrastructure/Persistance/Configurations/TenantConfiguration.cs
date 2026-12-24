using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlphaZero.Modules.Tenants.Infrastructure.Persistance.Configurations;

public class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.Subdomain)
            .IsRequired()
            .HasMaxLength(64);

        builder.HasIndex(x => x.Subdomain).IsUnique();

        builder.OwnsOne(x => x.Branding, b =>
        {
            b.Property(p => p.PrimaryColor)
                .HasColumnName("PrimaryColor")
                .HasMaxLength(32)
                .IsRequired()
                .HasDefaultValue(TenantBranding.DefaultPrimaryColor);

            b.Property(p => p.SecondaryColor)
                .HasColumnName("SecondaryColor")
                .HasMaxLength(32);

            b.Property(p => p.LogoUrl)
                .HasColumnName("LogoUrl")
                .HasMaxLength(512);

            b.Property(p => p.DarkModeLogoUrl)
                .HasColumnName("DarkModeLogoUrl")
                .HasMaxLength(512);

            b.Property(p => p.FaviconUrl)
                .HasColumnName("FaviconUrl")
                .HasMaxLength(512);
        });

        builder.Property(x => x.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(x => x.CreatedAt)
            .IsRequired();

        builder.Property(x => x.IsDeleted)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.OnDeleted);

        builder.HasIndex(x => x.IsDeleted)
            .HasFilter("\"IsDeleted\" = FALSE");

        builder.HasQueryFilter(DbContstants.SoftDeleteFilter, x => !x.IsDeleted);
    }
}
