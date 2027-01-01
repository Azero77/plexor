using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetBatchStatus;

public record GetBatchStatusQuery(Guid BatchId) : IRequest<ErrorOr<BatchStatusDto>>;

public class GetBatchStatusQueryValidator : AbstractValidator<GetBatchStatusQuery>
{
    public GetBatchStatusQueryValidator()
    {
        RuleFor(x => x.BatchId)
            .NotEmpty()
            .WithMessage("BatchId is required.");
    }
}

public sealed class GetBatchStatusQueryHandler(
    ILibraryQueryService queryService,
    ITenantProvider tenantProvider,
    ResourceAuthorizationService resourceAuthorizationService)
    : IRequestHandler<GetBatchStatusQuery, ErrorOr<BatchStatusDto>>
{
    public async Task<ErrorOr<BatchStatusDto>> Handle(
        GetBatchStatusQuery request,
        CancellationToken cancellationToken)
    {
        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");
        }

        var batch = await queryService.GetBatchStatusAsync(request.BatchId, cancellationToken);
        if (batch is null)
        {
            return Error.NotFound("Batch.NotFound", $"Access code batch '{request.BatchId}' does not exist.");
        }

        var resourceArn = batch.LibraryId.HasValue
            ? ResourceArn.ForLibrary(tenantId.Value, batch.LibraryId.Value)
            : ResourceArn.ForTenant(tenantId.Value);
        var authResult = await resourceAuthorizationService.AuthorizeAsync(Permissions.Library.Audit.Name, resourceArn, cancellationToken);
        if (authResult.IsError)
        {
            return authResult.Errors;
        }

        return batch;
    }
}
