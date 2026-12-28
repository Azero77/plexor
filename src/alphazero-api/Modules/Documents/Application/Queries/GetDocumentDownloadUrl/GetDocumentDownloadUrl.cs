using AlphaZero.Modules.Documents.Application.Models;
using AlphaZero.Modules.Documents.Application.Services;
using AlphaZero.Modules.Documents.Domain.Repositories;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MediatR;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;

public record GetDocumentAccessInfoQuery(Guid DocumentId) : IQuery<DocumentAccessInfoResponse>;

public record DocumentAccessInfoResponse(Guid Id, Guid TenantId, bool IsPublic);

public class GetDocumentAccessInfoQueryValidator : AbstractValidator<GetDocumentAccessInfoQuery>
{
    public GetDocumentAccessInfoQueryValidator()
    {
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public class GetDocumentAccessInfoQueryHandler : IRequestHandler<GetDocumentAccessInfoQuery, ErrorOr<DocumentAccessInfoResponse>>
{
    private readonly IDocumentQueryService _documentQueryService;

    public GetDocumentAccessInfoQueryHandler(IDocumentQueryService documentQueryService)
    {
        _documentQueryService = documentQueryService;
    }

    public async Task<ErrorOr<DocumentAccessInfoResponse>> Handle(GetDocumentAccessInfoQuery request, CancellationToken cancellationToken)
    {
        var document = await _documentQueryService.GetAccessInfoAsync(request.DocumentId, cancellationToken);
        if (document is null)
            return Error.NotFound("Document.NotFound", "Document not found.");

        return new DocumentAccessInfoResponse(document.Id, document.TenantId, document.IsPublic);
    }
}

public record GetDocumentDownloadUrlQuery(Guid DocumentId, string? VariantName = null) : IQuery<GetDocumentDownloadUrlResponse>;

public record GetDocumentDownloadUrlResponse(string Url);

public class GetDocumentDownloadUrlQueryValidator : AbstractValidator<GetDocumentDownloadUrlQuery>
{
    public GetDocumentDownloadUrlQueryValidator()
    {
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public class GetDocumentDownloadUrlQueryHandler : IRequestHandler<GetDocumentDownloadUrlQuery, ErrorOr<GetDocumentDownloadUrlResponse>>
{
    private readonly ITenantProvider _tenantProvider;
    private readonly IDocumentStorageService _privateDocumentStorageService;
    private readonly IDocumentRepository _documentRepository;
    private readonly Aspire.Shared.AWSResources _awsResources;

    public GetDocumentDownloadUrlQueryHandler(
        ITenantProvider tenantProvider,
        [FromKeyedServices(StorageType.OutputPrivate)]
        IDocumentStorageService outputPrivateDocumentStorageService,
        IDocumentRepository documentRepository,
        Aspire.Shared.AWSResources awsResources)
    {
        _tenantProvider = tenantProvider;
        _privateDocumentStorageService = outputPrivateDocumentStorageService;
        _documentRepository = documentRepository;
        _awsResources = awsResources;
    }

    public async Task<ErrorOr<GetDocumentDownloadUrlResponse>> Handle(GetDocumentDownloadUrlQuery request, CancellationToken cancellationToken)
    {
        var document = await _documentRepository.GetByIdIgnoringTenantAsync(request.DocumentId, cancellationToken);
        if (document is null)
            return Error.NotFound("Document.NotFound", "Document not found.");

        var key = document.GetVariantDownloadKey(request.VariantName);
        if (key.IsError)
            return key.Errors;

        if (document.IsPublic)
        {
            var publicDomain = _awsResources.DocumentPublicCdnDomain;
            if (string.IsNullOrWhiteSpace(publicDomain))
                return Error.NotFound("Document.Domain.NotFound", "Domain is Not Supported For Now");

            return new GetDocumentDownloadUrlResponse($"{publicDomain.TrimEnd('/')}/{key.Value.TrimStart('/')}");
        }

        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Tenant.NotFound", "Active tenant is required.");

        if (document.TenantId != tenantId.Value)
            return Error.NotFound("Document.NotFound", "Document not found.");

        var privateDomain = _awsResources.DocumentPrivateCdnDomain;
        if (string.IsNullOrWhiteSpace(privateDomain))
            return Error.NotFound("Document.Domain.NotFound", "Domain is Not Supported For Now");

        var fileName = BuildDownloadFileName(document.Title, document.FileType, request.VariantName);
        var contentType = ResolveContentType(document.FileType);
        var downloadUrl = await _privateDocumentStorageService.GenerateDownloadPresignedUrlAsync(
            key.Value,
            fileName,
            TimeSpan.FromHours(1),
            contentType);

        return new GetDocumentDownloadUrlResponse(downloadUrl);
    }

    public static string BuildDownloadFileName(string title, string fileType, string? variantName)
    {
        var ext = string.IsNullOrWhiteSpace(fileType)
            ? "bin"
            : fileType.Trim().TrimStart('.').ToLowerInvariant();
        var normalizedVariant = variantName?.Trim();

        if (string.IsNullOrEmpty(normalizedVariant) ||
            string.Equals(normalizedVariant, "original", StringComparison.OrdinalIgnoreCase))
        {
            return $"{title}.{ext}";
        }

        return $"{title}-{normalizedVariant}.{ext}";
    }

    public static string ResolveContentType(string fileType)
    {
        var ext = string.IsNullOrWhiteSpace(fileType)
            ? string.Empty
            : fileType.Trim().TrimStart('.').ToLowerInvariant();

        return ext switch
        {
            "pdf" => "application/pdf",
            "jpg" or "jpeg" => "image/jpeg",
            "png" => "image/png",
            "gif" => "image/gif",
            "webp" => "image/webp",
            "doc" => "application/msword",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "txt" => "text/plain",
            "mp4" => "video/mp4",
            "mkv" => "video/x-matroska",
            "avi" => "video/x-msvideo",
            "mov" => "video/quicktime",
            "mp3" => "audio/mpeg",
            "wav" => "audio/wav",
            "ogg" => "audio/ogg",
            _ => "application/octet-stream"
        };
    }
}
