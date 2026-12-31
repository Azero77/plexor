using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MassTransit;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Commands.Create;

public record CreateAssessmentCommand(
    string Title, 
    string? Description, 
    string Type, 
    decimal PassingScore,
    AssessmentContent? InitialContent = null,
    string? TargetResourceArn = null) : ICommand<Guid>;

public class CreateAssessmentCommandValidator : AbstractValidator<CreateAssessmentCommand>
{
    public CreateAssessmentCommandValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        RuleFor(x => x.PassingScore).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Type)
            .NotEmpty()
            .IsEnumName(typeof(AssessmentType), caseSensitive: false)
            .WithMessage("Invalid assessment type.");
    }
}

public sealed class CreateAssessmentCommandHandler : IRequestHandler<CreateAssessmentCommand, ErrorOr<Guid>>
{
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<CreateAssessmentCommandHandler> _logger;
    private readonly IAssestmentValidtorFactory _assestmentValidtorFactory;
    private readonly IPublishEndpoint _publishEndpoint;

    public CreateAssessmentCommandHandler(
        IAssessmentRepository assessmentRepository,
        ITenantProvider tenantProvider,
        ILogger<CreateAssessmentCommandHandler> logger,
        IAssestmentValidtorFactory assestmentValidtorFactory,
        IPublishEndpoint publishEndpoint)
    {
        _assessmentRepository = assessmentRepository;
        _tenantProvider = tenantProvider;
        _logger = logger;
        _assestmentValidtorFactory = assestmentValidtorFactory;
        _publishEndpoint = publishEndpoint;
    }

    public async Task<ErrorOr<Guid>> Handle(CreateAssessmentCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        string? normalizedTargetArn = null;
        if (!string.IsNullOrWhiteSpace(request.TargetResourceArn))
        {
            if (!ResourceArn.TryParse(request.TargetResourceArn, out var targetArn))
                return Error.Validation("Assessment.InvalidTargetResourceArn", "TargetResourceArn is not a valid resource ARN.");

            if (!string.Equals(targetArn.TenantIdString, tenantId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase))
                return Error.Forbidden("Assessment.InvalidTargetTenant", "TargetResourceArn does not belong to the current tenant.");

            var segments = targetArn.ResourcePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 3 || !Guid.TryParse(segments[2], out _))
                return Error.Validation("Assessment.InvalidTargetContainer", "TargetResourceArn must reference a valid container resource.");

            normalizedTargetArn = targetArn.Value;
        }

        var assessmentType = Enum.Parse<AssessmentType>(request.Type, ignoreCase: true);

        if (assessmentType != AssessmentType.MCQ)
            return Error.Validation("Assessment.UnsupportedType", "Only MCQ assessments are supported in MVP.");

        var assessmentId = Guid.NewGuid();
        var assessmentResult = Assessment.Create(
            assessmentId, 
            tenantId.Value, 
            request.Title, 
            request.Description, 
            assessmentType, 
            request.PassingScore);

        if (assessmentResult.IsError) return assessmentResult.Errors;

        var assessment = assessmentResult.Value;
        
        if (request.InitialContent != null)
        {
            var contentResult = assessment.UpdateContent(request.InitialContent, _assestmentValidtorFactory.CreateValidator(assessmentType));
            if (contentResult.IsError) return contentResult.Errors;
        }

        _assessmentRepository.Add(assessment);
        await _publishEndpoint.Publish(
            new AssessmentCreatedIntegrationEvent(assessmentId, tenantId.Value, request.Title, normalizedTargetArn),
            cancellationToken);
        _logger.LogInformation("Assessment {AssessmentId} created of type {Type}.", assessmentId, assessmentType);

        return assessmentId;
    }
}
