using AlphaZero.Modules.Assessments.Application.Repositories;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Commands.Archive;

public record ArchiveAssessmentCommand(Guid AssessmentId) : ICommand<Success>;

public class ArchiveAssessmentCommandValidator : AbstractValidator<ArchiveAssessmentCommand>
{
    public ArchiveAssessmentCommandValidator()
    {
        RuleFor(x => x.AssessmentId).NotEmpty();
    }
}

public sealed class ArchiveAssessmentCommandHandler : IRequestHandler<ArchiveAssessmentCommand, ErrorOr<Success>>
{
    private readonly IAssessmentRepository _assessmentRepository;
    private readonly ILogger<ArchiveAssessmentCommandHandler> _logger;

    public ArchiveAssessmentCommandHandler(
        IAssessmentRepository assessmentRepository,
        ILogger<ArchiveAssessmentCommandHandler> logger)
    {
        _assessmentRepository = assessmentRepository;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(ArchiveAssessmentCommand request, CancellationToken cancellationToken)
    {
        var assessment = await _assessmentRepository.GetByIdAsync(request.AssessmentId, cancellationToken);
        if (assessment is null) return Error.NotFound("Assessment.NotFound", "Assessment not found.");

        var result = assessment.Archive();
        if (result.IsError) return result.Errors;

        _assessmentRepository.Update(assessment);
        _logger.LogInformation("Assessment {AssessmentId} archived.", request.AssessmentId);

        return Result.Success;
    }
}
