using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlphaZero.Modules.Courses.Infrastructure.Persistance.Configurations;

public class CourseConfiguration : IEntityTypeConfiguration<Course>
{
    public void Configure(EntityTypeBuilder<Course> builder)
    {
        builder.Property(c => c.Title)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Description)
            .HasMaxLength(2048);

        builder.Property(c => c.Status)
            .HasConversion<string>();

        builder.Property(c => c.RejectionReason)
            .HasMaxLength(2048);

        builder.Property(c => c.RejectedOn);

        builder.Property(c => c.LastSubmittedBy);

        builder.HasMany(c => c.Sections)
            .WithOne()
            .HasForeignKey(c => c.CourseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(c => c.Sections)
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(c => c.Plans);
        builder.HasMany(c => c.CatalogPlans)
            .WithOne()
            .HasForeignKey(c => c.CourseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(c => c.CatalogPlans)
            .HasField("_plans")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Property(c => c.Id)
            .ValueGeneratedNever();

        // Course-level active curriculum state: one bit per allocated bit position (set = the
        // item at that BitIndex is active). varbit, like the enrollment progress mask — Npgsql
        // maps System.Collections.BitArray natively to PostgreSQL bit varying.
        builder.Property(c => c.ActiveItemsBitmask)
            .HasColumnName("ActiveItemsBitmask")
            .HasConversion(
                v => v,
                v => v)
            .HasColumnType("varbit")
            .IsRequired();
    }
}
