using AlphaZero.Modules.Documents.Application.Models;
using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Modules.Documents.Application.Services;
using AlphaZero.Modules.Documents.Infrastructure.Persistance;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Database;
using Aspire.Shared;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Documents.Infrastructure.Consumers;

public class DocumentQueriesConsumer(
    AppDbContext dbContext,
    [FromKeyedServices(StorageType.OutputPrivate)] IDocumentStorageService outputPrivateStorageService,
    AWSResources awsResources,
    IClock clock) :
    IConsumer<DocumentExistsQuery>,
    IConsumer<GetCourseDocumentDeliveryRequest>
{
    public async Task Consume(ConsumeContext<DocumentExistsQuery> context)
    {
        var document = await dbContext.Documents
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == context.Message.DocumentId, context.CancellationToken);

        if (document is null || document.TenantId != context.Message.TenantId)
        {
            await context.RespondAsync(new DocumentNotFoundResponse(context.Message.DocumentId));
            return;
        }

        await context.RespondAsync(new DocumentExistsResponse(
            true,
            document.Title,
            document.FileType,
            document.FileSizeBytes,
            document.IsPublic));
    }

    public async Task Consume(ConsumeContext<GetCourseDocumentDeliveryRequest> context)
    {
        var msg = context.Message;
        var document = await dbContext.Documents
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == msg.DocumentId, context.CancellationToken);

        if (document is null || document.TenantId != msg.TenantId)
        {
            await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
                Found: false,
                IsPublic: false,
                FileName: null,
                ContentType: null,
                FileSizeBytes: null,
                DownloadUrl: null,
                ExpiresAt: null,
                ErrorCode: "Document.NotFound"));
            return;
        }

        var fileName = GetDocumentDownloadUrlQueryHandler.BuildDownloadFileName(
            document.Title, document.FileType, msg.VariantName);
        var contentType = GetDocumentDownloadUrlQueryHandler.ResolveContentType(document.FileType);

        var key = document.GetVariantDownloadKey(msg.VariantName);
        if (key.IsError)
        {
            await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
                Found: true,
                IsPublic: document.IsPublic,
                FileName: fileName,
                ContentType: contentType,
                FileSizeBytes: document.FileSizeBytes,
                DownloadUrl: null,
                ExpiresAt: null,
                ErrorCode: key.FirstError.Code));
            return;
        }

        if (document.IsPublic)
        {
            var publicDomain = awsResources.DocumentPublicCdnDomain;
            if (string.IsNullOrWhiteSpace(publicDomain))
            {
                await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
                    Found: true,
                    IsPublic: true,
                    FileName: fileName,
                    ContentType: contentType,
                    FileSizeBytes: document.FileSizeBytes,
                    DownloadUrl: null,
                    ExpiresAt: null,
                    ErrorCode: "Document.Domain.NotFound"));
                return;
            }

            await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
                Found: true,
                IsPublic: true,
                FileName: fileName,
                ContentType: contentType,
                FileSizeBytes: document.FileSizeBytes,
                DownloadUrl: $"{publicDomain.TrimEnd('/')}/{key.Value.TrimStart('/')}",
                ExpiresAt: null,
                ErrorCode: null));
            return;
        }

        if (msg.UrlTtlSeconds <= 0)
        {
            await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
                Found: true,
                IsPublic: false,
                FileName: fileName,
                ContentType: contentType,
                FileSizeBytes: document.FileSizeBytes,
                DownloadUrl: null,
                ExpiresAt: null,
                ErrorCode: "Document.InvalidTtl"));
            return;
        }

        var ttl = TimeSpan.FromSeconds(msg.UrlTtlSeconds);
        var downloadUrl = await outputPrivateStorageService.GenerateDownloadPresignedUrlAsync(
            key.Value, fileName, ttl, contentType);
        var expiresAt = new DateTimeOffset(DateTime.SpecifyKind(clock.Now, DateTimeKind.Utc)).Add(ttl);

        await context.RespondAsync(new GetCourseDocumentDeliveryResponse(
            Found: true,
            IsPublic: false,
            FileName: fileName,
            ContentType: contentType,
            FileSizeBytes: document.FileSizeBytes,
            DownloadUrl: downloadUrl,
            ExpiresAt: expiresAt,
            ErrorCode: null));
    }
}
