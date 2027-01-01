using AlphaZero.Modules.Documents.Application.Queries.GetDocument;
using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Modules.Documents.Application.Queries.ListDocuments;
using AlphaZero.Modules.Documents.Application.Services;
using AlphaZero.Modules.Documents.Domain.Models;
using AlphaZero.Modules.Documents.Domain.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace Documents.UnitTests.Queries;

public class GetDocumentDownloadUrlTests
{
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluator;
    private readonly IContextualAuthorizationRouter _contextualAuthRouter;
    private readonly ITenantLifecycleGuard _tenantLifecycleGuard;
    private readonly IDocumentStorageService _documentStorageService;
    private readonly IDocumentRepository _documentRepository;
    private readonly Aspire.Shared.AWSResources _awsResources;
    private readonly GetDocumentDownloadUrlQueryHandler _handler;

    public GetDocumentDownloadUrlTests()
    {
        _tenantProvider = Substitute.For<ITenantProvider>();
        _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
        _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
        _contextualAuthRouter = Substitute.For<IContextualAuthorizationRouter>();
        _tenantLifecycleGuard = Substitute.For<ITenantLifecycleGuard>();
        _documentStorageService = Substitute.For<IDocumentStorageService>();
        _documentRepository = Substitute.For<IDocumentRepository>();
        _awsResources = new Aspire.Shared.AWSResources
        {
            DocumentPublicCdnDomain = "public-cdn.alphazero.com",
            DocumentPrivateCdnDomain = "private-cdn.alphazero.com"
        };

        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        });
        _tenantLifecycleGuard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Result.Success);

        var resourceAuthService = new ResourceAuthorizationService(_authContextProvider, _policyEvaluator);

        _handler = new GetDocumentDownloadUrlQueryHandler(
            _tenantProvider,
            _authContextProvider,
            resourceAuthService,
            _contextualAuthRouter,
            _tenantLifecycleGuard,
            _documentStorageService,
            _documentRepository,
            _awsResources);
    }

    [Fact]
    public async Task Handle_Unauthorized_WhenPrivateDocumentAndTenantIsNull()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns((Guid?)null);

        var document = Document.Create(documentId, tenantId, "Syllabus", null, "pdf", "docs/syllabus.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var query = new GetDocumentDownloadUrlQuery(documentId, "original");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task Handle_NotFound_WhenDocumentDoesNotExist()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(Guid.NewGuid());
        _documentRepository.GetByIdIgnoringTenantAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((Document?)null);

        var query = new GetDocumentDownloadUrlQuery(Guid.NewGuid(), "thumbnail");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_NotFound_WhenPrivateDocumentBelongsToDifferentTenant()
    {
        // Arrange
        var docTenantId = Guid.NewGuid();
        var callerTenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(callerTenantId);

        var document = Document.Create(documentId, docTenantId, "Private Notes", null, "pdf", "docs/notes.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var query = new GetDocumentDownloadUrlQuery(documentId, "original");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_ReturnsPresignedUrl_WithDerivedExtensionAndContentType_WhenAuthorizedAndPrivate()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/thumbnail.webp";
        _tenantProvider.GetTenant().Returns(tenantId);

        var document = Document.Create(documentId, tenantId, "Title", null, "pdf", "s3key", 1024, null, false, DateTime.UtcNow).Value;
        var metadataJson = $"{{\"Variants\": {{\"thumbnail\": \"{s3Key}\"}}}}";
        document.ProcessingCompleted(metadataJson, DateTime.UtcNow);

        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        _documentStorageService.GenerateDownloadPresignedUrlAsync(
                s3Key,
                "Title-thumbnail.pdf",
                Arg.Any<TimeSpan>(),
                "application/pdf")
            .Returns($"https://r2.cloudflare.com/{s3Key}?signature=abc");

        var query = new GetDocumentDownloadUrlQuery(documentId, "thumbnail");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse(because: result.IsError ? result.FirstError.Description : "");
        result.Value.Url.Should().Be($"https://r2.cloudflare.com/{s3Key}?signature=abc");
        await _documentStorageService.Received(1).GenerateDownloadPresignedUrlAsync(
            s3Key,
            "Title-thumbnail.pdf",
            Arg.Any<TimeSpan>(),
            "application/pdf");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("original")]
    public async Task Handle_FallsBackToSourceKey_WithPdfFilenameAndContentType_WhenUnprocessedPdf(string? variantName)
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var sourceKey = $"documents/{tenantId}/{documentId}/lecture.pdf";
        _tenantProvider.GetTenant().Returns(tenantId);

        var document = Document.Create(documentId, tenantId, "Lecture 1", null, "pdf", sourceKey, 2048, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        _documentStorageService.GenerateDownloadPresignedUrlAsync(
                sourceKey,
                "Lecture 1.pdf",
                Arg.Any<TimeSpan>(),
                "application/pdf")
            .Returns($"https://r2.cloudflare.com/{sourceKey}?signature=pdf");

        var query = new GetDocumentDownloadUrlQuery(documentId, variantName);

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be($"https://r2.cloudflare.com/{sourceKey}?signature=pdf");
        await _documentStorageService.Received(1).GenerateDownloadPresignedUrlAsync(
            sourceKey,
            "Lecture 1.pdf",
            Arg.Any<TimeSpan>(),
            "application/pdf");
    }

    [Fact]
    public async Task Handle_ReturnsDirectUrl_WhenDocumentIsPublic_EvenWithoutTenant()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/thumbnail.webp";
        _tenantProvider.GetTenant().Returns((Guid?)null);

        var document = Document.Create(documentId, tenantId, "Title", null, "pdf", "s3key", 1024, null, true, DateTime.UtcNow).Value;
        var metadataJson = $"{{\"Variants\": {{\"thumbnail\": \"{s3Key}\"}}}}";
        document.ProcessingCompleted(metadataJson, DateTime.UtcNow);

        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var query = new GetDocumentDownloadUrlQuery(documentId, "thumbnail");

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be($"public-cdn.alphazero.com/{s3Key}");
    }

    [Fact]
    public async Task Handle_ReturnsSourceCdnUrl_WhenPublicDocumentHasNoVariants()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var sourceKey = $"documents/{tenantId}/{documentId}/cover.png";
        _tenantProvider.GetTenant().Returns((Guid?)null);

        var document = Document.Create(documentId, tenantId, "Cover", null, "png", sourceKey, 512, null, true, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var query = new GetDocumentDownloadUrlQuery(documentId, null);

        // Act
        var result = await _handler.Handle(query, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be($"public-cdn.alphazero.com/{sourceKey}");
    }

    [Fact]
    public async Task ListDocuments_IncludesStatusIsPublicTypeAndPublicUrl()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);

        var publicDoc = Document.Create(Guid.NewGuid(), tenantId, "Public Cover", null, "png", "docs/cover.png", 100, null, true, DateTime.UtcNow).Value;
        var privateDoc = Document.Create(Guid.NewGuid(), tenantId, "Private PDF", null, "pdf", "docs/private.pdf", 200, null, false, DateTime.UtcNow).Value;

        _documentRepository.ListAsync(null, Arg.Any<CancellationToken>())
            .Returns([publicDoc, privateDoc]);

        var handler = new ListDocumentsQueryHandler(_documentRepository, _tenantProvider, _awsResources);

        // Act
        var result = await handler.Handle(new ListDocumentsQuery(), CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Should().HaveCount(2);

        var pub = result.Value.Single(x => x.Id == publicDoc.Id);
        pub.Type.Should().Be("Image");
        pub.Status.Should().Be("Pending");
        pub.IsPublic.Should().BeTrue();
        pub.PublicUrl.Should().Be("public-cdn.alphazero.com/docs/cover.png");

        var priv = result.Value.Single(x => x.Id == privateDoc.Id);
        priv.Type.Should().Be("Pdf");
        priv.Status.Should().Be("Pending");
        priv.IsPublic.Should().BeFalse();
        priv.PublicUrl.Should().BeNull();
    }

    [Fact]
    public async Task GetDocument_IncludesPublicUrl_WhenPublic()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var publicDoc = Document.Create(Guid.NewGuid(), tenantId, "Public Cover", null, "png", "docs/cover.png", 100, null, true, DateTime.UtcNow).Value;

        _documentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Document, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(publicDoc);

        var handler = new GetDocumentQueryHandler(_documentRepository, _awsResources);

        // Act
        var result = await handler.Handle(new GetDocumentQuery(publicDoc.Id), CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.PublicUrl.Should().Be("public-cdn.alphazero.com/docs/cover.png");
    }

    [Fact]
    public async Task Handle_Unauthorized_WhenPrivateDocumentAndUnauthenticated()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);

        var document = Document.Create(documentId, tenantId, "Private PDF", null, "pdf", "docs/priv.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        await _tenantLifecycleGuard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task Handle_Forbidden_WhenPrivateDocumentAndTenantSuspended()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        _tenantLifecycleGuard.EnsureActiveAsync(tenantId, Arg.Any<CancellationToken>())
            .Returns(TenantLifecycleErrors.Suspended);

        var document = Document.Create(documentId, tenantId, "Private PDF", null, "pdf", "docs/priv.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Tenant.Suspended");
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task Handle_NotFound_WhenPrivateDocumentAndTenantDeactivated()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        _tenantLifecycleGuard.EnsureActiveAsync(tenantId, Arg.Any<CancellationToken>())
            .Returns(TenantLifecycleErrors.NotFound);

        var document = Document.Create(documentId, tenantId, "Private PDF", null, "pdf", "docs/priv.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Tenant.NotFound");
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task Handle_Forbidden_WhenDocumentsViewDenied()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = userId,
            TenantId = tenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.TenantUser)
        });
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Denied"));

        var document = Document.Create(documentId, tenantId, "Handout", null, "pdf", "docs/handout.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Document.AccessDenied");
        await _documentStorageService.DidNotReceiveWithAnyArgs().GenerateDownloadPresignedUrlAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Handle_AuthorizesWithTypedDocumentsViewPermission()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/doc.pdf";
        _tenantProvider.GetTenant().Returns(tenantId);

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", s3Key, 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);
        _documentStorageService.GenerateDownloadPresignedUrlAsync(s3Key, "Doc.pdf", Arg.Any<TimeSpan>(), "application/pdf")
            .Returns("https://r2.cloudflare.com/doc.pdf?sig=staff");

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(ctx =>
            ctx.RequiredPermission == Permissions.Documents.View.Name));
    }

    [Fact]
    public async Task Handle_PrivateDocument_Succeeds_WhenDocumentPrivateCdnDomainIsEmpty()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/doc.pdf";
        _tenantProvider.GetTenant().Returns(tenantId);
        _awsResources.DocumentPrivateCdnDomain = null;

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", s3Key, 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);
        _documentStorageService.GenerateDownloadPresignedUrlAsync(s3Key, "Doc.pdf", Arg.Any<TimeSpan>(), "application/pdf")
            .Returns("https://r2.cloudflare.com/doc.pdf?sig=staff");

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be("https://r2.cloudflare.com/doc.pdf?sig=staff");
    }

    [Fact]
    public async Task Handle_PublicDocument_SkipsAuthAndLifecycleChecks()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/cover.png";
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        _tenantProvider.GetTenant().Returns((Guid?)null);
        _tenantLifecycleGuard.EnsureActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(TenantLifecycleErrors.Suspended);

        var document = Document.Create(documentId, tenantId, "Cover", null, "png", s3Key, 512, null, true, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be($"public-cdn.alphazero.com/{s3Key}");
        await _tenantLifecycleGuard.DidNotReceiveWithAnyArgs().EnsureActiveAsync(default, default);
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
    }

    [Fact]
    public async Task Handle_Allows_WhenFlatImplicitDenyAndContextualRouterAllows()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{documentId}/doc.pdf";
        var contextArn = ResourceArn.ForCourse(tenantId, courseId).Value;
        _tenantProvider.GetTenant().Returns(tenantId);
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        });
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Denied"));
        _contextualAuthRouter.AuthorizeAsync(
                Arg.Is<AuthorizeContextualActionRequest>(r =>
                    r.TenantId == tenantId
                    && r.ContextResourceArn == contextArn
                    && r.TargetResourceArn == ResourceArn.ForDocument(tenantId, documentId).Value
                    && r.RequiredPermission == Permissions.Documents.View.Name
                    && !r.IsMutating),
                Arg.Any<CancellationToken>())
            .Returns(new AuthorizeContextualActionResponse(Allowed: true));

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", s3Key, 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);
        _documentStorageService.GenerateDownloadPresignedUrlAsync(s3Key, "Doc.pdf", Arg.Any<TimeSpan>(), "application/pdf")
            .Returns("https://r2.cloudflare.com/doc.pdf?sig=ctx");

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId, null, contextArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Url.Should().Be("https://r2.cloudflare.com/doc.pdf?sig=ctx");
    }

    [Fact]
    public async Task Handle_DoesNotCallContextualRouter_WhenFlatExplicitDeny()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var contextArn = ResourceArn.ForCourse(tenantId, Guid.NewGuid()).Value;
        _tenantProvider.GetTenant().Returns(tenantId);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.ExplicitDeny", "Explicit deny."));

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", "docs/doc.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId, null, contextArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.ExplicitDeny");
        await _contextualAuthRouter.DidNotReceiveWithAnyArgs().AuthorizeAsync(default!, default);
    }

    [Fact]
    public async Task Handle_Forbidden_WhenContextArnBelongsToDifferentTenant()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var wrongContextArn = ResourceArn.ForCourse(otherTenantId, Guid.NewGuid()).Value;
        _tenantProvider.GetTenant().Returns(tenantId);

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", "docs/doc.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId, null, wrongContextArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(default!);
        await _contextualAuthRouter.DidNotReceiveWithAnyArgs().AuthorizeAsync(default!, default);
    }

    [Fact]
    public async Task Handle_Returns503_WhenContextualRouterUnavailable()
    {
        var tenantId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var contextArn = ResourceArn.ForCourse(tenantId, Guid.NewGuid()).Value;
        _tenantProvider.GetTenant().Returns(tenantId);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Denied"));
        _contextualAuthRouter.AuthorizeAsync(Arg.Any<AuthorizeContextualActionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Error.Custom(503, "ContextualAuthorization.Unavailable", "Unavailable"));

        var document = Document.Create(documentId, tenantId, "Doc", null, "pdf", "docs/doc.pdf", 1024, null, false, DateTime.UtcNow).Value;
        _documentRepository.GetByIdIgnoringTenantAsync(documentId, Arg.Any<CancellationToken>())
            .Returns(document);

        var result = await _handler.Handle(new GetDocumentDownloadUrlQuery(documentId, null, contextArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
    }
}
