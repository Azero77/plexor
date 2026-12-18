namespace AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;

/// <summary>
/// The origin of a Courses access grant/revoke. Persistence stores this as varchar.
/// Not a glossary term: it is an internal identity discriminator, not domain language.
/// </summary>
public static class CourseAccessSourceType
{
    public const string AccessCode = "AccessCode";
    public const string Purchase = "Purchase";
}
