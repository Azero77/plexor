using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application.Courses;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;
using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class GetLearnResourceTests
{
    private readonly ICourseResourceQueryService _resourceQuery = Substitute.For<ICourseResourceQueryService>();
    private readonly IEnrollmentQueryService _enrollmentQuery = Substitute.For<IEnrollmentQueryService>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly ILearnResourceDeliveryClient _deliveryClient = Substitute.For<ILearnResourceDeliveryClient>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAuthorizationContextProvider _authProvider = Substitute.For<IAuthorizationContextProvider>();

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _resourceId = Guid.NewGuid();
    private readonly Guid _assetId = Guid.NewGuid();
    private readonly Guid _externalId = Guid.NewGuid();

    public GetLearnResourceTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
        _authProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = "TenantUser"
        });
        _enrollmentQuery.HasActiveEnrollmentAsync(_tenantId, _userId, _courseId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);
    }

    private GetLearnResourceQueryHandler CreateHandler() =>
        new(_resourceQuery, _enrollmentQuery, _policyEvaluator, _deliveryClient, _tenantProvider, _authProvider);

    private GetLearnResourcePreviewQueryHandler CreatePreviewHandler() =>
        new(_resourceQuery, _deliveryClient, _tenantProvider);

    [Fact]
    public async Task GetLearnResource_Article_ReturnsText_AndChecksLessonArn()
    {
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Article, IsPreview: false,
                null, null, null, null, null,
                ArticleContent: "Hello learner"));

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Type.Should().Be("article");
        result.Value.Article!.Text.Should().Be("Hello learner");
        result.Value.RequiresNoStore.Should().BeFalse();

        var expectedArn = ResourceArn.ForLesson(_tenantId, _courseId, _sectionId, _itemId);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == CoursesPermissions.View &&
            c.ResourcePath == expectedArn.ResourcePath));
    }

    [Fact]
    public async Task GetLearnResource_Document_DelegatesWithVariantAnd600sTtl_AndSetsNoStoreForPrivate()
    {
        var arn = ResourceArn.ForDocument(_tenantId, _externalId);
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(600);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Document, IsPreview: false,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn,
                DocumentVariantName: "mobile"));

        _deliveryClient.GetDocumentDeliveryAsync(_tenantId, _externalId, "mobile", 600, Arg.Any<CancellationToken>())
            .Returns(new CourseDocumentDeliveryResult(
                true, false, "guide-mobile.pdf", "application/pdf", 1234, "https://signed.example/doc", expiresAt, null));

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Type.Should().Be("document");
        result.Value.Document!.DownloadUrl.Should().Be("https://signed.example/doc");
        result.Value.Document.ExpiresAt.Should().Be(expiresAt);
        result.Value.RequiresNoStore.Should().BeTrue();
    }

    [Fact]
    public async Task GetLearnResource_DocumentTimeout_FailsClosedWith503()
    {
        var arn = ResourceArn.ForDocument(_tenantId, _externalId);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Document, IsPreview: false,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn));

        _deliveryClient.GetDocumentDeliveryAsync(_tenantId, _externalId, null, 600, Arg.Any<CancellationToken>())
            .Returns(Error.Custom(503, "Document.DeliveryUnavailable", "Unavailable"));

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
    }

    [Fact]
    public async Task GetLearnResource_Video_ReturnsDurationAndThumbnail_WithoutStreamingUrl()
    {
        var arn = ResourceArn.ForVideo(_tenantId, _externalId);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Video, IsPreview: false,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn,
                VideoDurationSeconds: 185, VideoThumbnailUrl: "https://cdn.example/thumb.jpg"));

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Type.Should().Be("video");
        result.Value.Video!.DurationSeconds.Should().Be(185);
        result.Value.Video.ThumbnailUrl.Should().Be("https://cdn.example/thumb.jpg");
        result.Value.RequiresNoStore.Should().BeFalse();
    }

    [Fact]
    public async Task GetLearnResource_Assessment_PassesPlacementType_AndSetsNoStore()
    {
        var arn = ResourceArn.ForAssessment(_tenantId, _externalId);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Assessment, IsPreview: false,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn,
                AssessmentType: AssessmentType.Midterm));

        _deliveryClient.GetAssessmentForLearnerAsync(
                _tenantId, _userId, _courseId, _resourceId, _externalId, "Midterm", Arg.Any<CancellationToken>())
            .Returns(new GetAssessmentForLearnerResponse(
                true, "Midterm Exam", "Desc", 70m, 1, null, null, null, null));

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Type.Should().Be("assessment");
        result.Value.Assessment!.PlacementAssessmentType.Should().Be("Midterm");
        result.Value.Assessment.Questions.Should().BeNull();
        result.Value.RequiresNoStore.Should().BeTrue();
    }

    [Fact]
    public async Task GetLearnResource_Unenrolled_ReturnsForbidden()
    {
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Article, IsPreview: false,
                null, null, null, null, null, ArticleContent: "Secret"));
        _enrollmentQuery.HasActiveEnrollmentAsync(_tenantId, _userId, _courseId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await CreateHandler().Handle(new GetLearnResourceQuery(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Enrollment.Required");
    }

    [Fact]
    public async Task Preview_RejectsDraft_NonPreview_AndAssessment()
    {
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Draft,
                ResourceType.Article, IsPreview: true, null, null, null, null, null, ArticleContent: "Draft"));
        (await CreatePreviewHandler().Handle(new GetLearnResourcePreviewQuery(_courseId, _resourceId), CancellationToken.None))
            .FirstError.Code.Should().Be("Course.NotPublished");

        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Article, IsPreview: false, null, null, null, null, null, ArticleContent: "Paid"));
        (await CreatePreviewHandler().Handle(new GetLearnResourcePreviewQuery(_courseId, _resourceId), CancellationToken.None))
            .FirstError.Code.Should().Be("CurriculumResource.NotPreview");

        var arn = ResourceArn.ForAssessment(_tenantId, _externalId);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Assessment, IsPreview: true,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn,
                AssessmentType: AssessmentType.Practice));
        (await CreatePreviewHandler().Handle(new GetLearnResourcePreviewQuery(_courseId, _resourceId), CancellationToken.None))
            .FirstError.Code.Should().Be("CurriculumResource.PreviewNotSupported");
    }

    [Fact]
    public async Task Preview_PublicDocument_DoesNotRequireNoStore_PrivateDoes()
    {
        var arn = ResourceArn.ForDocument(_tenantId, _externalId);
        _resourceQuery.GetLearnResourceInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new LearnResourceInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                ResourceType.Document, IsPreview: true,
                _assetId, _courseId, _tenantId, CourseAssetState.Available, arn));

        _deliveryClient.GetDocumentDeliveryAsync(_tenantId, _externalId, null, 600, Arg.Any<CancellationToken>())
            .Returns(new CourseDocumentDeliveryResult(
                true, true, "pub.pdf", "application/pdf", 100, "https://cdn.example/pub.pdf", null, null));

        var pub = await CreatePreviewHandler().Handle(new GetLearnResourcePreviewQuery(_courseId, _resourceId), CancellationToken.None);
        pub.IsError.Should().BeFalse();
        pub.Value.RequiresNoStore.Should().BeFalse();

        _deliveryClient.GetDocumentDeliveryAsync(_tenantId, _externalId, null, 600, Arg.Any<CancellationToken>())
            .Returns(new CourseDocumentDeliveryResult(
                true, false, "priv.pdf", "application/pdf", 100, "https://signed.example/priv", DateTimeOffset.UtcNow.AddSeconds(600), null));

        var priv = await CreatePreviewHandler().Handle(new GetLearnResourcePreviewQuery(_courseId, _resourceId), CancellationToken.None);
        priv.IsError.Should().BeFalse();
        priv.Value.RequiresNoStore.Should().BeTrue();
    }
}
