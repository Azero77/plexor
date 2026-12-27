using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Commands.Publish;

public record PublishAssessmentCommand(Guid AssessmentId) : ICommand<Success>;

public class PublishAssessmentCommandValidator : AbstractValidator<PublishAssessmentCommand>
{
    public PublishAssessmentCommandValidator()
    {
        RuleFor(x => x.AssessmentId).NotEmpty();
    }
}

public sealed class PublishAssessmentCommandHandler : IRequestHandler<PublishAssessmentCommand, ErrorOr<Success>>
{
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly ILogger<PublishAssessmentCommandHandler> _logger;

    public PublishAssessmentCommandHandler(
        IAssessmentRepository assessmentRepository,
        ILogger<PublishAssessmentCommandHandler> logger)
    {
        _assessmentRepository = assessmentRepository;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(PublishAssessmentCommand request, CancellationToken cancellationToken)
    {
        var assessment = await _assessmentRepository.GetByIdAsync(request.AssessmentId, cancellationToken);
        if (assessment is null) return Error.NotFound("Assessment.NotFound", "Assessment not found.");

        var result = assessment.Publish();
        if (result.IsError) return result.Errors;

        _assessmentRepository.Update(assessment);
        _logger.LogInformation("Assessment {AssessmentId} published.", request.AssessmentId);

        return Result.Success;
    }
}
