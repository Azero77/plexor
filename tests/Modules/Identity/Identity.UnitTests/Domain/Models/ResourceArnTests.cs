using AlphaZero.Shared.Domain;
using FluentAssertions;

namespace AlphaZero.Modules.Identity.UnitTests.Domain.Models;

public class ResourceArnTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid CourseId = Guid.NewGuid();

    [Fact]
    public void Create_Should_Succeed_ForValidStrictArn()
    {
        // Act
        var result = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}");

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.ToString().Should().Be($"az:course:{TenantId.ToString().ToLowerInvariant()}:course/{CourseId}");
    }

    [Fact]
    public void Create_Should_Fail_IfArnContainsWildcard()
    {
        // Act
        var result = ResourceArn.Create("course", TenantId.ToString(), "course/*");

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Identity.Application");
    }

    [Fact]
    public void ResourcePattern_Should_MatchCorrectArn()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var pattern = ResourcePattern.Create($"az:course:{TenantId}:course/*").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeTrue();
    }

    [Fact]
    public void ResourcePattern_Should_Match_AzStar()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var pattern = ResourcePattern.All;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeTrue();
    }

    [Fact]
    public void ResourcePattern_Should_Match_ServiceWildcard()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var pattern = ResourcePattern.Create("az:*:*:*").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeTrue();
    }

    [Fact]
    public void AppUrn_Should_EmitCanonicalPlatformRoot()
    {
        ResourceArn.AppUrn.Value.Should().Be("az:platform:global:platform/root");
        ResourceArn.AppUrn.Service.Should().Be("platform");
        ResourceArn.AppUrn.TenantIdString.Should().Be("global");
        ResourceArn.AppUrn.ResourcePath.Should().Be("platform/root");
    }

    [Fact]
    public void ForTenant_Should_EmitCanonicalTenantArnWithTenantIdInBothSegments()
    {
        var tid = TenantId;
        var arn = ResourceArn.ForTenant(tid);

        arn.Value.Should().Be($"az:tenant:{tid}:tenants/tenant/{tid}");
        arn.Service.Should().Be("tenant");
        arn.TenantIdString.Should().Be(tid.ToString().ToLowerInvariant());
        arn.ExtractResourceId().Should().Be(tid);
    }

    [Fact]
    public void ForUser_Should_EmitCanonicalGlobalUserArn()
    {
        var uid = Guid.NewGuid();
        var arn = ResourceArn.ForUser(uid);

        arn.Value.Should().Be($"az:user:global:identity/user/{uid}");
        arn.Service.Should().Be("user");
        arn.TenantIdString.Should().Be("global");
        arn.ExtractResourceId().Should().Be(uid);
    }

    [Fact]
    public void AllStaticFactories_Should_EmitModulePrefixedResourcePaths()
    {
        var id = Guid.NewGuid();
        var sectionId = Guid.NewGuid();
        var lessonId = Guid.NewGuid();

        ResourceArn.ForPrincipal(TenantId, id).Value.Should().Be($"az:principal:{TenantId}:identity/principal/{id}");
        ResourceArn.ForPolicy(TenantId, id).Value.Should().Be($"az:policy:{TenantId}:identity/policy/{id}");
        ResourceArn.ForSubject(TenantId, id).Value.Should().Be($"az:subject:{TenantId}:courses/subject/{id}");
        ResourceArn.ForCourse(TenantId, CourseId).Value.Should().Be($"az:course:{TenantId}:courses/course/{CourseId}");
        ResourceArn.ForSection(TenantId, CourseId, sectionId).Value.Should().Be($"az:section:{TenantId}:courses/course/{CourseId}/section/{sectionId}");
        ResourceArn.ForLesson(TenantId, CourseId, sectionId, lessonId).Value.Should().Be($"az:lesson:{TenantId}:courses/course/{CourseId}/section/{sectionId}/lesson/{lessonId}");
        ResourceArn.ForAssessment(TenantId, CourseId, sectionId, id).Value.Should().Be($"az:assessment:{TenantId}:courses/course/{CourseId}/section/{sectionId}/assessment/{id}");
        ResourceArn.ForEnrollment(TenantId, id).Value.Should().Be($"az:enrollment:{TenantId}:courses/enrollment/{id}");
        ResourceArn.ForVideo(TenantId, id).Value.Should().Be($"az:video:{TenantId}:videos/video/{id}");
        ResourceArn.ForCourseVideo(TenantId, id, CourseId).Value.Should().Be($"az:coursevideo:{TenantId}:courses/course/{CourseId}/video/{id}");
        ResourceArn.ForLibrary(TenantId, id).Value.Should().Be($"az:library:{TenantId}:libraries/library/{id}");
        ResourceArn.ForAccessCode(TenantId, id).Value.Should().Be($"az:accesscode:{TenantId}:libraries/code/{id}");
        ResourceArn.ForAssessment(TenantId, id).Value.Should().Be($"az:assessment:{TenantId}:assessments/assessment/{id}");
        ResourceArn.ForAssessmentSubmission(TenantId, id).Value.Should().Be($"az:submission:{TenantId}:assessments/submission/{id}");
        ResourceArn.ForDocument(TenantId, id).Value.Should().Be($"az:document:{TenantId}:documents/document/{id}");
    }

    [Fact]
    public void ForServiceRoot_Should_EmitTenantAndGlobalRoots()
    {
        var tenantRoot = ResourceArn.ForServiceRoot("course", TenantId);
        tenantRoot.Value.Should().Be($"az:course:{TenantId}:root");
        tenantRoot.Service.Should().Be("course");
        tenantRoot.TenantIdString.Should().Be(TenantId.ToString().ToLowerInvariant());
        tenantRoot.ResourcePath.Should().Be("root");

        var globalRoot = ResourceArn.ForServiceRoot("tenant");
        globalRoot.Value.Should().Be("az:tenant:global:root");
        globalRoot.Service.Should().Be("tenant");
        globalRoot.TenantIdString.Should().Be("global");
        globalRoot.ResourcePath.Should().Be("root");

        var explicitNullGlobalRoot = ResourceArn.ForServiceRoot("course", null);
        explicitNullGlobalRoot.Value.Should().Be("az:course:global:root");
    }

    [Fact]
    public void ExactEntityServiceNames_Should_BeRetained()
    {
        var sectionId = Guid.NewGuid();
        var lessonId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var submissionId = Guid.NewGuid();

        ResourceArn.ForSection(TenantId, CourseId, sectionId).Service.Should().Be("section");
        ResourceArn.ForLesson(TenantId, CourseId, sectionId, lessonId).Service.Should().Be("lesson");
        ResourceArn.ForCourseVideo(TenantId, videoId, CourseId).Service.Should().Be("coursevideo");
        ResourceArn.ForAssessmentSubmission(TenantId, submissionId).Service.Should().Be("submission");
    }

    [Fact]
    public void Create_Should_RejectGuidEmptyTenantId()
    {
        var fromParts = ResourceArn.Create("course", Guid.Empty.ToString(), $"course/{CourseId}");
        fromParts.IsError.Should().BeTrue();

        var fromString = ResourceArn.Create($"az:course:{Guid.Empty}:course/{CourseId}");
        fromString.IsError.Should().BeTrue();

        ResourceArn.TryParse($"az:course:{Guid.Empty}:course/{CourseId}", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("course*", "00000000-0000-0000-0000-000000000001", "course/abc")]
    [InlineData("course", "global*", "course/abc")]
    [InlineData("", "global", "root")]
    [InlineData("course", "", "root")]
    [InlineData("course", "global", "")]
    [InlineData("course-1", "global", "root")]
    public void Create_FromParts_Should_RejectInvalidServiceTenantOrPath(string service, string tenantId, string path)
    {
        var result = ResourceArn.Create(service, tenantId, path);
        result.IsError.Should().BeTrue();
    }

    [Fact]
    public void StaticFactories_Should_RejectGuidEmptyTenantId()
    {
        Action forTenant = () => ResourceArn.ForTenant(Guid.Empty);
        Action forServiceRoot = () => ResourceArn.ForServiceRoot("course", Guid.Empty);
        Action forCourse = () => ResourceArn.ForCourse(Guid.Empty, CourseId);
        Action forVideo = () => ResourceArn.ForVideo(Guid.Empty, Guid.NewGuid());

        forTenant.Should().Throw<ArgumentException>();
        forServiceRoot.Should().Throw<ArgumentException>();
        forCourse.Should().Throw<ArgumentException>();
        forVideo.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("az:*")]
    [InlineData("az:*:*")]
    [InlineData("az:course")]
    [InlineData("az:course:global")]
    [InlineData("az:course:global:root:extra")]
    [InlineData("az:course:00000000-0000-0000-0000-000000000000:root")]
    public void ResourcePattern_Should_RejectNonFourSegmentOrEmptyGuidPatterns(string rawPattern)
    {
        var result = ResourcePattern.Create(rawPattern);
        result.IsError.Should().BeTrue();
    }

    [Fact]
    public void ResourcePattern_All_Should_BeStrictFourSegmentWildcard()
    {
        ResourcePattern.All.Value.Should().Be("az:*:*:*");
    }

    [Fact]
    public void ResourcePattern_Should_ExpandPlaceholderWithTrailingWildcard()
    {
        var sectionId = Guid.NewGuid();
        var courseArn = ResourceArn.ForCourse(TenantId, CourseId);
        var sectionArn = ResourceArn.ForSection(TenantId, CourseId, sectionId);
        var libraryArn = ResourceArn.ForLibrary(TenantId, Guid.NewGuid());
        var otherCoursePrefixArn = ResourceArn.Create("course", TenantId.ToString(), $"course-extra/{CourseId}").Value;

        var pattern = ResourcePattern.Create($"az:*:{TenantId}:courses/course/{{courseId}}/*").Value;

        pattern.IsMatch(courseArn).Should().BeTrue();
        pattern.IsMatch(sectionArn).Should().BeTrue();
        pattern.IsMatch(libraryArn).Should().BeFalse();
        pattern.IsMatch(otherCoursePrefixArn).Should().BeFalse();
    }

    [Fact]
    public void ResourcePattern_Should_EnforceNonWildcardService()
    {
        var courseRootArn = ResourceArn.ForServiceRoot("course", TenantId);
        var libraryArn = ResourceArn.ForLibrary(TenantId, Guid.NewGuid());
        var sectionArn = ResourceArn.ForSection(TenantId, CourseId, Guid.NewGuid());

        var courseWildcard = ResourcePattern.Create($"az:course:{TenantId}:*").Value;

        courseWildcard.IsMatch(courseRootArn).Should().BeTrue();
        courseWildcard.IsMatch(libraryArn).Should().BeFalse();
        courseWildcard.IsMatch(sectionArn).Should().BeFalse();
    }

    [Fact]
    public void ResourcePattern_Should_Match_GlobalTenant()
    {
        // Arrange
        var arn = ResourceArn.ForUser(Guid.NewGuid()); // global tenant
        var pattern = ResourcePattern.Create("az:user:global:identity/user/*").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeTrue();
    }

    [Fact]
    public void ResourcePattern_Should_Match_Placeholders()
    {
        // Arrange
        var courseId = Guid.NewGuid();
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{courseId}").Value;
        var pattern = ResourcePattern.Create($"az:course:{TenantId}:course/{{courseId}}").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeTrue();
    }

    [Fact]
    public void ResourcePattern_Should_NotMatch_IfPathSegmentDifferent_WithPlaceholders()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"subject/{Guid.NewGuid()}").Value;
        var pattern = ResourcePattern.Create($"az:course:{TenantId}:course/{{courseId}}").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeFalse();
    }

    [Fact]
    public void ResourcePattern_Should_NotMatchDifferentTenant()
    {
        // Arrange
        var arn = ResourceArn.Create("course", Guid.NewGuid().ToString(), $"course/{CourseId}").Value;
        var pattern = ResourcePattern.Create($"az:course:{TenantId}:course/*").Value;

        // Act & Assert
        pattern.IsMatch(arn).Should().BeFalse();
    }

    [Fact]
    public void ContainsSubResource_Should_ReturnTrue_When_ExactPathMatches()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;

        // Act & Assert
        arn.ContainsSubResource($"course/{CourseId}").Should().BeTrue();
    }

    [Fact]
    public void ContainsSubResource_Should_ReturnTrue_When_RequestedPathIsChildOfResource()
    {
        // Arrange
        var sectionId = Guid.NewGuid();
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var childPath = $"course/{CourseId}/section/{sectionId}";

        // Act & Assert
        arn.ContainsSubResource(childPath).Should().BeTrue();
    }

    [Fact]
    public void ContainsSubResource_Should_ReturnTrue_When_RequestedPathIsDeepChildOfResource()
    {
        // Arrange
        var sectionId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var deepChildPath = $"course/{CourseId}/section/{sectionId}/item/{itemId}/video/{videoId}";

        // Act & Assert
        arn.ContainsSubResource(deepChildPath).Should().BeTrue();
    }

    [Fact]
    public void ContainsSubResource_Should_ReturnFalse_When_RequestedPathIsParentOfResource()
    {
        // Arrange
        var sectionId = Guid.NewGuid();
        var arn = ResourceArn.Create("section", TenantId.ToString(), $"course/{CourseId}/section/{sectionId}").Value;
        var parentPath = $"course/{CourseId}";

        // Act & Assert
        arn.ContainsSubResource(parentPath).Should().BeFalse();
    }

    [Fact]
    public void ContainsSubResource_Should_ReturnFalse_When_RequestedPathIsPrefixWithoutSlashBoundary()
    {
        // Arrange
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var prefixPath = $"course/{CourseId}-suffix";

        // Act & Assert
        arn.ContainsSubResource(prefixPath).Should().BeFalse();
    }

    [Fact]
    public void IsRequestedPathContainedInResource_Should_DelegateToContainsSubResource()
    {
        // Arrange
        var sectionId = Guid.NewGuid();
        var arn = ResourceArn.Create("course", TenantId.ToString(), $"course/{CourseId}").Value;
        var childPath = $"course/{CourseId}/section/{sectionId}";

        // Act & Assert
        arn.IsRequestedPathContainedInResource(childPath).Should().BeTrue();
    }
}

