using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class CourseAssetAttachValidatorTests
{
    private readonly IRepository<CourseAsset> _assetRepository = Substitute.For<IRepository<CourseAsset>>();
    private readonly IDocumentLookupService _documentLookup = Substitute.For<IDocumentLookupService>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly CourseAssetAttachValidator _sut;

    public CourseAssetAttachValidatorTests()
    {
        _sut = new CourseAssetAttachValidator(_assetRepository, _documentLookup, _tenantProvider);
    }

    [Fact]
    public async Task ValidateAsync_Should_ReturnNotFound_WhenAssetBelongsToOtherTenant()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = VideoCourseAsset.Create(assetId, tenantA, ResourceArn.ForVideo(tenantA, assetId), "V", courseId).Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantB);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: false);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.NotFound");
    }

    [Fact]
    public async Task ValidateAsync_Should_ReturnWrongCourse_WhenAssetCourseDiffers()
    {
        var tenantId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = VideoCourseAsset.Create(assetId, tenantId, ResourceArn.ForVideo(tenantId, assetId), "V", Guid.NewGuid()).Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantId);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);

        var result = await _sut.ValidateAsync(Guid.NewGuid(), assetId, isPreview: false);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.WrongCourse");
    }

    [Fact]
    public async Task ValidateAsync_Should_ReturnForbidden_WhenArnTenantDoesNotMatch()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = VideoCourseAsset.Create(assetId, tenantA, ResourceArn.ForVideo(tenantB, assetId), "V", courseId).Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantA);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: false);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.InvalidArnTenant");
    }

    [Fact]
    public async Task ValidateAsync_Should_ReturnValidation_WhenArnServiceMismatchesAssetType()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = VideoCourseAsset.Create(assetId, tenantId, ResourceArn.ForDocument(tenantId, assetId), "V", courseId).Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantId);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: false);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.InvalidArnService");
    }

    [Fact]
    public async Task ValidateAsync_Should_RejectPublicDocument_WhenNotPreview()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = DocumentCourseAsset.Create(assetId, tenantId, ResourceArn.ForDocument(tenantId, docId), "Doc", courseId, "a.pdf").Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantId);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);
        _documentLookup.GetDocumentMetadataAsync(docId, tenantId, Arg.Any<CancellationToken>())
            .Returns(new DocumentMetadataResult(docId, Exists: true, IsPublic: true));

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: false);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CourseAsset.PublicDocumentMustBePreview");
    }

    [Fact]
    public async Task ValidateAsync_Should_AllowPublicDocument_WhenIsPreview()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = DocumentCourseAsset.Create(assetId, tenantId, ResourceArn.ForDocument(tenantId, docId), "Doc", courseId, "a.pdf").Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantId);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);
        _documentLookup.GetDocumentMetadataAsync(docId, tenantId, Arg.Any<CancellationToken>())
            .Returns(new DocumentMetadataResult(docId, Exists: true, IsPublic: true));

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: true);

        result.IsError.Should().BeFalse();
        result.Value.DocumentIsPublic.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateAsync_Should_RejectAssessment_WhenIsPreview()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var assessmentId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = AssessmentCourseAsset.Create(assetId, tenantId, ResourceArn.ForAssessment(tenantId, assessmentId), "Quiz", courseId).Value;
        asset.MarkAvailable();

        _tenantProvider.GetTenant().Returns(tenantId);
        _assetRepository.GetById(assetId, Arg.Any<CancellationToken>()).Returns(asset);

        var result = await _sut.ValidateAsync(courseId, assetId, isPreview: true);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CurriculumResource.AssessmentCannotBePreview");
    }
}
