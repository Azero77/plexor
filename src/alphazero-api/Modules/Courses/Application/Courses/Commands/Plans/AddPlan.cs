using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Plans;

/// <summary>
/// Adds a plan to a course. Every plan references an independent, pre-created Identity principal
/// (<see cref="PrincipalId"/>) validated via <see cref="IPrincipalLookupService"/>.
/// </summary>
public record AddPlanCommand(Guid CourseId, string Name, Guid PrincipalId, int? AccessWindowDays = null) : ICommand<Guid>;

public class AddPlanCommandValidator : AbstractValidator<AddPlanCommand>
{
    public AddPlanCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(128);
        RuleFor(x => x.PrincipalId).NotEmpty();
    }
}

public sealed class AddPlanCommandHandler : IRequestHandler<AddPlanCommand, ErrorOr<Guid>>
{
    private readonly ICourseRepository _courseRepository;
    private readonly IPrincipalLookupService _principalLookupService;
    private readonly ILogger<AddPlanCommandHandler> _logger;

    public AddPlanCommandHandler(
        ICourseRepository courseRepository,
        IPrincipalLookupService principalLookupService,
        ILogger<AddPlanCommandHandler> logger)
    {
        _courseRepository = courseRepository;
        _principalLookupService = principalLookupService;
        _logger = logger;
    }

    public async Task<ErrorOr<Guid>> Handle(AddPlanCommand request, CancellationToken cancellationToken)
    {
        var course = await _courseRepository.Query(request.CourseId)
            .WithPlans()
            .ExecuteAsync(cancellationToken);
        if (course is null) return Error.NotFound("Course.NotFound", "Course not found.");

        var validationResult = await _principalLookupService.EnsureActiveTenantPrincipalAsync(
            request.PrincipalId,
            course.TenantId,
            $"Principal '{request.PrincipalId}' has been deleted and cannot be assigned to a plan.",
            cancellationToken);
        if (validationResult.IsError) return validationResult.Errors;

        if (await _courseRepository.IsPrincipalInUseAsync(request.PrincipalId, cancellationToken))
        {
            return Error.Conflict("Course.PlanPrincipalExists", $"Principal '{request.PrincipalId}' is already assigned to a plan.");
        }

        var planResult = course.AddPlan(request.Name, request.PrincipalId, request.AccessWindowDays);
        if (planResult.IsError) return planResult.Errors;

        _courseRepository.Update(course);

        _logger.LogInformation(
            "Plan '{PlanName}' added to Course {CourseId} (windowed: {IsWindowed}, principal {PrincipalId}).",
            request.Name, request.CourseId, request.AccessWindowDays is not null, request.PrincipalId);

        return planResult.Value.Id;
    }
}
