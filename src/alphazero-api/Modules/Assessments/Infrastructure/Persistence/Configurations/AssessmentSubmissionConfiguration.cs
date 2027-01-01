using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlphaZero.Modules.Assessments.Infrastructure.Persistence.Configurations;

public class AssessmentSubmissionConfiguration : IEntityTypeConfiguration<AssessmentSubmission>
{
    public void Configure(EntityTypeBuilder<AssessmentSubmission> builder)
    {
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();

        builder.Property(s => s.Status).HasConversion<string>();

        // JSONB Mapping
        builder.Property(s => s.Responses)
            .HasColumnType("jsonb");
            
        builder.Property(s => s.PassingScoreSnapshot)
            .HasPrecision(10, 2);

        builder.HasIndex(s => new { s.TenantId, s.StudentId, s.CourseId, s.CurriculumResourceId });
    }
}
