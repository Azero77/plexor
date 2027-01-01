using System.Linq.Expressions;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Consumers;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class CourseAssetRegistrationTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _courseA = Guid.NewGuid();
    private readonly Guid _courseB = Guid.NewGuid();

    [Fact]
    public async Task EnsureCourseAsset_AllocatesFreshGuid_AndAllowsMultiCourseReuse()
    {
        var added = new List<CourseAsset>();
        var repo = Substitute.For<IRepository<CourseAsset>>();
        repo.GetFirst(Arg.Any<Expression<Func<CourseAsset, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var filter = callInfo.Arg<Expression<Func<CourseAsset, bool>>>().Compile();
                return added.FirstOrDefault(filter);
            });
        repo.When(r => r.Add(Arg.Any<CourseAsset>())).Do(ci => added.Add(ci.Arg<CourseAsset>()));

        var handler = new EnsureCourseAssetCommandHandler(repo);
        var videoId = Guid.NewGuid();
        var videoArn = ResourceArn.ForVideo(_tenantId, videoId);

        var first = await handler.Handle(new EnsureCourseAssetCommand(_tenantId, _courseA, videoArn, "Intro"), CancellationToken.None);
        var duplicate = await handler.Handle(new EnsureCourseAssetCommand(_tenantId, _courseA, videoArn, "Intro"), CancellationToken.None);
        var secondCourse = await handler.Handle(new EnsureCourseAssetCommand(_tenantId, _courseB, videoArn, "Intro"), CancellationToken.None);

        first.IsError.Should().BeFalse();
        duplicate.IsError.Should().BeFalse();
        secondCourse.IsError.Should().BeFalse();
        duplicate.Value.Should().Be(first.Value);
        secondCourse.Value.Should().NotBe(first.Value);
        added.Should().HaveCount(2);
        added[0].Id.Should().NotBe(videoId);
        added[1].Id.Should().NotBe(videoId);
        added[0].Id.Should().NotBe(added[1].Id);
        added[0].ResourceArn.Should().Be(added[1].ResourceArn);
        added[0].State.Should().Be(CourseAssetState.Pending);
        added[1].State.Should().Be(CourseAssetState.Pending);
    }

    [Fact]
    public async Task EnsureCourseAsset_RejectsUnsupportedService()
    {
        var repo = Substitute.For<IRepository<CourseAsset>>();
        var handler = new EnsureCourseAssetCommandHandler(repo);
        var unsupportedArn = ResourceArn.ForPrincipal(_tenantId, Guid.NewGuid());

        var result = await handler.Handle(
            new EnsureCourseAssetCommand(_tenantId, _courseA, unsupportedArn, "Unsupported"),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.UnsupportedService");
        repo.DidNotReceive().Add(Arg.Any<CourseAsset>());
    }

    [Fact]
    public async Task MarkCourseAssetAvailable_UpdatesAllPendingRowsByTenantAndArn()
    {
        var arn = ResourceArn.ForVideo(_tenantId, Guid.NewGuid());
        var pendingA = VideoCourseAsset.Create(Guid.NewGuid(), _tenantId, arn, "V", _courseA).Value;
        var pendingB = VideoCourseAsset.Create(Guid.NewGuid(), _tenantId, arn, "V", _courseB).Value;
        var archivedC = VideoCourseAsset.Create(Guid.NewGuid(), _tenantId, arn, "V", Guid.NewGuid()).Value;
        archivedC.Archive();

        var repo = Substitute.For<IRepository<CourseAsset>>();
        repo.Get(Arg.Any<Expression<Func<CourseAsset, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new CourseAsset[] { pendingA, pendingB, archivedC });

        var handler = new MarkCourseAssetAvailableCommandHandler(repo, Array.Empty<ICourseAssetReadinessStrategy>());
        var result = await handler.Handle(new MarkCourseAssetAvailableCommand(_tenantId, arn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        pendingA.State.Should().Be(CourseAssetState.Available);
        pendingB.State.Should().Be(CourseAssetState.Available);
        archivedC.State.Should().Be(CourseAssetState.Archived);
        repo.Received(1).Update(pendingA);
        repo.Received(1).Update(pendingB);
        repo.DidNotReceive().Update(archivedC);
    }

    [Fact]
    public async Task DocumentUploadInitiatedEventHandler_IgnoresNonCourseAndWrongTenantArns()
    {
        var module = Substitute.For<ICoursesModule>();
        var consumer = new DocumentUploadInitiatedEventHandler(module, NullLogger<DocumentUploadInitiatedEventHandler>.Instance);

        var wrongTenantCtx = Substitute.For<ConsumeContext<DocumentUploadInitiatedEvent>>();
        wrongTenantCtx.Message.Returns(new DocumentUploadInitiatedEvent(
            Guid.NewGuid(), _tenantId, "Doc", "doc.pdf", "application/pdf", 100,
            ResourceArn.ForCourse(Guid.NewGuid(), _courseA).Value));

        var nonCourseCtx = Substitute.For<ConsumeContext<DocumentUploadInitiatedEvent>>();
        nonCourseCtx.Message.Returns(new DocumentUploadInitiatedEvent(
            Guid.NewGuid(), _tenantId, "Doc", "doc.pdf", "application/pdf", 100,
            ResourceArn.ForPrincipal(_tenantId, Guid.NewGuid()).Value));

        await consumer.Consume(wrongTenantCtx);
        await consumer.Consume(nonCourseCtx);

        await module.DidNotReceive().Send(Arg.Any<EnsureCourseAssetCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AssessmentCreatedEventHandler_DispatchesCommand_ForValidCourseArn()
    {
        var module = Substitute.For<ICoursesModule>();
        module.Send(Arg.Any<EnsureCourseAssetCommand>(), Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var consumer = new AssessmentCreatedEventHandler(module, NullLogger<AssessmentCreatedEventHandler>.Instance);

        var assessmentId = Guid.NewGuid();
        var ctx = Substitute.For<ConsumeContext<AssessmentCreatedIntegrationEvent>>();
        ctx.Message.Returns(new AssessmentCreatedIntegrationEvent(
            assessmentId, _tenantId, "Quiz 1", ResourceArn.ForCourse(_tenantId, _courseA).Value));

        await consumer.Consume(ctx);

        await module.Received(1).Send(
            Arg.Is<EnsureCourseAssetCommand>(c =>
                c.TenantId == _tenantId &&
                c.CourseId == _courseA &&
                c.ResourceArn.Equals(ResourceArn.ForAssessment(_tenantId, assessmentId)) &&
                c.Title == "Quiz 1" &&
                !c.MarkAvailable),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterCoursePoolAsset_RegistersDocument_AndIsIdempotent()
    {
        var docId = Guid.NewGuid();
        var docArn = ResourceArn.ForDocument(_tenantId, docId);
        var added = new List<CourseAsset>();

        var assetRepo = Substitute.For<IRepository<CourseAsset>>();
        assetRepo.GetFirst(Arg.Any<Expression<Func<CourseAsset, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var filter = ci.Arg<Expression<Func<CourseAsset, bool>>>().Compile();
                return added.FirstOrDefault(filter);
            });
        assetRepo.When(r => r.Add(Arg.Any<CourseAsset>())).Do(ci => added.Add(ci.Arg<CourseAsset>()));

        var courseRepo = Substitute.For<ICourseRepository>();
        var course = Course.Create(_courseA, _tenantId, "Course", "Desc", Guid.NewGuid()).Value;
        courseRepo.GetById(_courseA, Arg.Any<CancellationToken>()).Returns(course);

        var docLookup = Substitute.For<IDocumentLookupService>();
        docLookup.GetDocumentMetadataAsync(docId, _tenantId, Arg.Any<CancellationToken>())
            .Returns(new DocumentMetadataResult(docId, true, false, "Syllabus", "pdf", 1024));

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);

        var handler = new RegisterCoursePoolAssetCommandHandler(
            assetRepo,
            courseRepo,
            Substitute.For<IVideoLookupService>(),
            docLookup,
            Substitute.For<IAssessmentLookupService>(),
            tenantProvider);

        var first = await handler.Handle(new RegisterCoursePoolAssetCommand(_courseA, docArn.Value), CancellationToken.None);
        var second = await handler.Handle(new RegisterCoursePoolAssetCommand(_courseA, docArn.Value), CancellationToken.None);

        first.IsError.Should().BeFalse();
        second.IsError.Should().BeFalse();
        second.Value.Should().Be(first.Value);
        added.Should().HaveCount(1);
        added[0].State.Should().Be(CourseAssetState.Available);
    }

    [Fact]
    public async Task RegisterCoursePoolAsset_RejectsCrossTenantArn()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);

        var handler = new RegisterCoursePoolAssetCommandHandler(
            Substitute.For<IRepository<CourseAsset>>(),
            Substitute.For<ICourseRepository>(),
            Substitute.For<IVideoLookupService>(),
            Substitute.For<IDocumentLookupService>(),
            Substitute.For<IAssessmentLookupService>(),
            tenantProvider);

        var foreignArn = ResourceArn.ForVideo(Guid.NewGuid(), Guid.NewGuid()).Value;
        var result = await handler.Handle(new RegisterCoursePoolAssetCommand(_courseA, foreignArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.InvalidArnTenant");
    }
}
