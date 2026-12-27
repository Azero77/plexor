using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Commands.Update;

public record UpdateAssessmentCommand(
    Guid AssessmentId,
    string Title,
    string? Description,
    decimal PassingScore) : ICommand<Success>;

public class UpdateAssessmentCommandValidator : AbstractValidator<UpdateAssessmentCommand>
{
    public UpdateAssessmentCommandValidator()
    {
        RuleFor(x => x.AssessmentId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        RuleFor(x => x.Description).MaximumLength(1024).When(x => x.Description is not null);
        RuleFor(x => x.PassingScore).GreaterThanOrEqualTo(0);
    }
}

public sealed class UpdateAssessmentCommandHandler : IRequestHandler<UpdateAssessmentCommand, ErrorOr<Success>>
{
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly ILogger<UpdateAssessmentCommandHandler> _logger;

    public UpdateAssessmentCommandHandler(
        IAssessmentRepository assessmentRepository,
        ILogger<UpdateAssessmentCommandHandler> logger)
    {
        _assessmentRepository = assessmentRepository;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(UpdateAssessmentCommand request, CancellationToken cancellationToken)
    {
        var assessment = await _assessmentRepository.GetByIdAsync(request.AssessmentId, cancellationToken);
        if (assessment is null) return Error.NotFound("Assessment.NotFound", "Assessment not found.");

        var result = assessment.UpdateInformation(request.Title, request.Description, request.PassingScore);
        if (result.IsError) return result.Errors;

        _assessmentRepository.Update(assessment);
        _logger.LogInformation("Metadata updated for Assessment {AssessmentId}.", request.AssessmentId);

        return Result.Success;
    }
}
