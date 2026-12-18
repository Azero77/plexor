using System.Reflection;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Infrastructure.CrossModule;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Modules.Payments.Presentation;
using FluentAssertions;

namespace Payments.UnitTests.Architecture;

/// <summary>
/// design.md §8: Payments publishes integration events; Courses translates them into its own
/// grant/revoke commands. No Payments type may consume or otherwise reference those commands.
/// </summary>
public class PaymentsDoesNotConsumeCoursesAccessCommandsTests
{
    private static readonly string[] ForbiddenCommands = ["GrantCourseAccessCommand", "RevokeCourseAccessCommand"];

    private static readonly Assembly[] PaymentsAssemblies =
    [
        typeof(Money).Assembly,
        typeof(PurchaseActivatedIntegrationEvent).Assembly,
        typeof(IPaymentsModule).Assembly,
        typeof(PayableEligibilityChecker).Assembly,
        typeof(PaymentsModule).Assembly,
    ];

    [Fact]
    public void Payments_assemblies_never_reference_Courses_access_commands()
    {
        var violations = new List<string>();

        foreach (var assembly in PaymentsAssemblies)
        {
            var assemblyName = assembly.GetName().Name;
            if (assembly.GetReferencedAssemblies().Any(reference =>
                    reference.Name == "AlphaZero.Modules.Courses.Application"))
            {
                violations.Add($"{assemblyName} references Courses.Application");
            }

            foreach (var type in assembly.GetTypes())
            {
                var signatures = new[] { type.FullName }
                    .Concat(type.GetInterfaces().Select(i => i.FullName))
                    .Concat(type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                            BindingFlags.Instance | BindingFlags.Static |
                                            BindingFlags.DeclaredOnly)
                        .SelectMany(method => new[] { method.ReturnType.FullName }
                            .Concat(method.GetParameters().Select(p => p.ParameterType.FullName))));

                foreach (var signature in signatures)
                foreach (var forbidden in ForbiddenCommands)
                {
                    if (signature?.Contains(forbidden, StringComparison.Ordinal) == true)
                        violations.Add($"{type.FullName} mentions {forbidden}");
                }
            }
        }

        violations.Should().BeEmpty("Payments only publishes access integration events; Courses owns grant/revoke");
    }
}
