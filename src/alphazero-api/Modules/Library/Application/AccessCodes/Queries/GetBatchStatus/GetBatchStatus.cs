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
    IPolicyEvaluatorService? policyEvaluatorService = null,
    IAuthorizationContextProvider? authorizationContextProvider = null)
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

        if (policyEvaluatorService != null)
        {
            var baseContext = authorizationContextProvider?.CurrentAuthorizationContext ?? new AuthorizationContext
            {
                AuthenticationMethod = "TenantUser"
            };
            var resourceArn = batch.LibraryId.HasValue
                ? ResourceArn.ForLibrary(tenantId.Value, batch.LibraryId.Value)
                : ResourceArn.ForTenant(tenantId.Value);
            var authResult = await policyEvaluatorService.Authorize(baseContext.ForResource("library:Audit", resourceArn));
            if (authResult.IsError)
            {
                return authResult.Errors;
            }
        }

        return batch;
    }
}
