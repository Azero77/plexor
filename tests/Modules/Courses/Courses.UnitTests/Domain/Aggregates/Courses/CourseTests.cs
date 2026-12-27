using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Events;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Domain.Aggregates.Courses;

public class CourseTests : DomainTest
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid SubjectId = Guid.NewGuid();

    [Fact]
    public void Create_Should_SetStatusToDraft()
    {
        // Act
        var result = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", "Basics", SubjectId);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Status.Should().Be(CourseStatus.Draft);
    }

    [Fact]
    public void SubmitForReview_Should_Fail_WhenCourseIsEmpty()
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Empty Course", null, SubjectId).Value;

        // Act
        var result = course.SubmitForReview();

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.Empty");
    }

    [Fact]
    public void Publish_Should_Fail_WhenNoPlans()
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Title", null, SubjectId).Value;
        course.AddSection("Section 1");
        course.Sections.First().AddItem(Guid.NewGuid(), "Lesson 1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview();
        course.Approve();

        // Act
        var service = new CoursePublishingService(new CourseReadinessService());
        var result = service.Publish(course, overview: null);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NoPlans");
    }

    [Fact]
    public void Publish_Should_RaiseDomainEvent_WhenCalled()
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Title", null, SubjectId).Value;

        // Act
        var result = course.Publish();

        // Assert
        result.IsError.Should().BeFalse();
        course.Status.Should().Be(CourseStatus.Published);
        AssertDomainEvent<CoursePublishedDomainEvent>(course);
    }

    [Fact]
    public void ReorderSections_Should_Fail_WhenPublished()
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Title", null, SubjectId).Value;
        course.AddSection("S1");
        course.AddSection("S2");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.AddPlan("Standard", Guid.NewGuid());
        course.SubmitForReview();
        course.Approve();
        course.Publish();

        // Act
        var result = course.ReorderSections(new List<Guid> { Guid.NewGuid() });

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.Status");
    }

    [Fact]
    public void Reject_Should_PersistReasonAndTimestamp_AndRaiseDomainEvent()
    {
        // Arrange
        var submitterId = Guid.NewGuid();
        var course = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", null, SubjectId).Value;
        course.AddSection("S1");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview(submitterId);
        var before = DateTime.UtcNow;

        // Act
        var result = course.Reject("  Missing lab video  ");

        // Assert
        result.IsError.Should().BeFalse();
        course.Status.Should().Be(CourseStatus.Draft);
        course.RejectionReason.Should().Be("Missing lab video");
        course.RejectedOn.Should().NotBeNull();
        course.RejectedOn!.Value.Should().BeOnOrAfter(before);
        course.LastSubmittedBy.Should().Be(submitterId);

        var domainEvent = AssertDomainEvent<CourseRejectedDomainEvent>(course);
        domainEvent.CourseId.Should().Be(course.Id);
        domainEvent.TenantId.Should().Be(TenantId);
        domainEvent.CourseTitle.Should().Be("Physics 101");
        domainEvent.SubmitterId.Should().Be(submitterId);
        domainEvent.RejectionReason.Should().Be("Missing lab video");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Reject_Should_Fail_WhenReasonIsBlank(string reason)
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", null, SubjectId).Value;
        course.AddSection("S1");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview();

        // Act
        var result = course.Reject(reason);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.RejectionReason");
        course.RejectionReason.Should().BeNull();
        course.RejectedOn.Should().BeNull();
    }

    [Fact]
    public void SubmitForReview_Should_ClearRejectionFeedback_AndRecordNewSubmitter()
    {
        // Arrange
        var firstSubmitter = Guid.NewGuid();
        var secondSubmitter = Guid.NewGuid();
        var course = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", null, SubjectId).Value;
        course.AddSection("S1");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview(firstSubmitter);
        course.Reject("Needs revision");

        // Act
        var result = course.SubmitForReview(secondSubmitter);

        // Assert
        result.IsError.Should().BeFalse();
        course.Status.Should().Be(CourseStatus.UnderReview);
        course.RejectionReason.Should().BeNull();
        course.RejectedOn.Should().BeNull();
        course.LastSubmittedBy.Should().Be(secondSubmitter);
    }

    [Fact]
    public void Approve_Should_ClearRejectionFeedback_AndRaiseDomainEventWithSubmitter()
    {
        // Arrange
        var submitterId = Guid.NewGuid();
        var course = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", null, SubjectId).Value;
        course.AddSection("S1");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview(submitterId);

        // Act
        var result = course.Approve();

        // Assert
        result.IsError.Should().BeFalse();
        course.Status.Should().Be(CourseStatus.Approved);
        course.RejectionReason.Should().BeNull();
        course.RejectedOn.Should().BeNull();

        var domainEvent = AssertDomainEvent<CourseApprovedDomainEvent>(course);
        domainEvent.CourseId.Should().Be(course.Id);
        domainEvent.TenantId.Should().Be(TenantId);
        domainEvent.CourseTitle.Should().Be("Physics 101");
        domainEvent.SubmitterId.Should().Be(submitterId);
    }

    [Fact]
    public void Publish_Should_ClearRejectionFeedback()
    {
        // Arrange
        var course = Course.Create(Guid.NewGuid(), TenantId, "Physics 101", null, SubjectId).Value;
        course.AddSection("S1");
        course.Sections.First().AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        course.SubmitForReview();
        course.Reject("Needs polish");

        // Act
        var result = course.Publish();

        // Assert
        result.IsError.Should().BeFalse();
        course.Status.Should().Be(CourseStatus.Published);
        course.RejectionReason.Should().BeNull();
        course.RejectedOn.Should().BeNull();
    }
}
