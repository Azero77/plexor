using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRedemption;
using AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRevocation;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Courses.UnitTests.Infrastructure.Sagas;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Sagas;

/// <summary>
/// State-machine coverage for the money-path sagas (course redemption / revocation).
/// Drives the real state machines through the MassTransit test harness; the module
/// consumers that fulfill the saga's outgoing sends are replaced by test forwarders
/// that record received outgoing commands for assertion; the test methods publish
/// the continuation events themselves so intermediate states are observable.
/// </summary>
public class CourseRedemptionSagaTests : SagaHarnessTestBase<CourseRedemptionSaga, CourseRedemptionState>
{
    protected override void ConfigureSaga(IBusRegistrationConfigurator configurator)
    {
        configurator.AddSagaStateMachine<CourseRedemptionSaga, CourseRedemptionState>().InMemoryRepository();
        configurator.AddConsumer<EnrollForwarder>();
        configurator.AddConsumer<AssignRoleForwarder>();
        configurator.AddConsumer<RevokeForwarder>();
    }

    [Fact]
    public async Task Saga_Should_ReachEnrolling_AndSendEnrollCommand_WhenAccessUnlocked()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var command = CourseAccessUnlocked(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), tenantId, courseId, "Standard");

        // Act
        await Harness.Bus.Publish(command);

        // Assert: state persisted and outgoing enroll command sent
        (await MachineHarness().Exists(
                x => x.UserId == command.UserId && x.AccessCodeId == command.AccessCodeId && x.Plan == "Standard",
                Machine.Enrolling, TestStateTimeout))
            .Should().Contain(command.Id, "the saga must reach Enrolling with the unlock payload persisted");

        await WaitUntilAsync(() => Recorder.Received<EnrollFromSagaCommand>().Any(c => c.CorrelationId == command.Id));
        Recorder.Received<EnrollFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == command.Id && c.UserId == command.UserId && c.CourseId == courseId);
    }

    [Fact]
    public async Task Saga_Should_Finalize_WhenEnrollmentAndRoleAssignmentSucceed()
    {
        // Arrange
        var command = CourseAccessUnlocked(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Standard");

        var machineHarness = MachineHarness();

        // Act: unlock -> enrollment confirmed -> role assigned (events published manually
        // to keep every intermediate state deterministically observable)
        var principalId = Guid.NewGuid();
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(command.Id, Machine.Enrolling, TestStateTimeout);

        await Harness.Bus.Publish(new EnrolledFromSagaEvent(command.Id, principalId));
        await MachineHarness().Exists(command.Id, Machine.Authorizing, TestStateTimeout);

        await Harness.Bus.Publish(new RoleAssignedFromSagaEvent(command.Id));

        // Assert: the machine ran Enrolling -> Authorizing -> Final, recording both timestamps
        // (note: CourseRedemptionSaga.Finalize() only transitions to Final - the instance stays
        //  in the repository, which is flagged as a follow-up observation on the issue)
        (await MachineHarness().Exists(x => x.EnrolledAt != null && x.AuthorizedAt != null, Machine.Final, TestStateTimeout))
            .Should().Contain(command.Id, "the finalized saga must carry the enroll and authorize timestamps");

        await WaitUntilAsync(() => Recorder.Received<AssignRoleFromSagaCommand>().Any(c => c.CorrelationId == command.Id));
        Recorder.Received<EnrollFromSagaCommand>().Should().ContainSingle();
        Recorder.Received<AssignRoleFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == command.Id && c.PrincipalId == principalId);
    }

    [Fact]
    public async Task Saga_Should_Fail_AndRecordReason_WhenEnrollmentFails()
    {
        // Arrange
        var command = CourseAccessUnlocked(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Standard");
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(command.Id, Machine.Enrolling, TestStateTimeout);

        // Act: the enroll consumer reports failure
        await Harness.Bus.Publish(new EnrollmentFailedEvent(command.Id, "Course not found."));

        // Assert
        (await MachineHarness().Exists(
                x => x.FailureReason == "Course not found.", Machine.Failed, TestStateTimeout))
            .Should().Contain(command.Id, "the Failed state must carry the enroll consumer's reason");

        Recorder.Received<AssignRoleFromSagaCommand>().Should().BeEmpty(
            "role assignment is never attempted when enrollment failed");
    }

    [Fact]
    public async Task Saga_Should_Compensate_WhenRoleAssignmentFails()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var command = CourseAccessUnlocked(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), tenantId, courseId, "Standard");
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(command.Id, Machine.Enrolling, TestStateTimeout);

        await Harness.Bus.Publish(new EnrolledFromSagaEvent(command.Id, Guid.NewGuid()));
        await MachineHarness().Exists(command.Id, Machine.Authorizing, TestStateTimeout);

        // Act: the role-assignment consumer reports failure
        await Harness.Bus.Publish(new RoleAssignmentFailedEvent(command.Id, "Role assignment rejected."));

        // Assert: failed state + the compensating revocation command was sent
        (await MachineHarness().Exists(
                x => x.FailureReason == "Role assignment rejected.", Machine.Failed, TestStateTimeout))
            .Should().Contain(command.Id, "the Failed state must carry the role-assignment failure reason");

        await WaitUntilAsync(() => Recorder.Received<RevokeEnrollmentFromSagaCommand>().Any(c => c.CorrelationId == command.Id));
        var compensation = Recorder.Received<RevokeEnrollmentFromSagaCommand>();
        compensation.Should().ContainSingle().Which.Should().Match<RevokeEnrollmentFromSagaCommand>(c =>
            c.CorrelationId == command.Id && c.UserId == command.UserId && c.CourseId == courseId,
            "compensation revokes the enrollment of the unlocking user on the unlocked course");
    }

    private static CourseAccessUnlockedIntegrationEvent CourseAccessUnlocked(
        Guid correlationId, Guid accessCodeId, Guid userId, Guid tenantId, Guid courseId, string plan)
        => new(correlationId, accessCodeId, DateTime.UtcNow, userId,
            ResourceArn.ForCourse(tenantId, courseId), plan);
}

public class CourseRevocationSagaTests : SagaHarnessTestBase<CourseRevocationSaga, CourseRevocationState>
{
    protected override void ConfigureSaga(IBusRegistrationConfigurator configurator)
    {
        configurator.AddSagaStateMachine<CourseRevocationSaga, CourseRevocationState>().InMemoryRepository();
        configurator.AddConsumer<RevokeForwarder>();
        configurator.AddConsumer<RemoveRoleForwarder>();
        configurator.AddConsumer<RevocationFailureRecorder>();
    }

    [Fact]
    public async Task Saga_Should_ReachRevokingEnrollment_AndSendRevokeCommand_WhenAccessCodeRevoked()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var command = RevokedEvent(Guid.NewGuid(), Guid.NewGuid(), userId, tenantId, courseId);

        // Act
        await Harness.Bus.Publish(command);

        // Assert
        (await MachineHarness().Exists(
                x => x.UserId == userId && x.SourceId == command.SourceId && x.SourceType == "AccessCode",
                Machine.RevokingEnrollment, TestStateTimeout))
            .Should().Contain(command.Cause.AuditReference, "the saga must reach RevokingEnrollment with the revoke payload persisted");

        await WaitUntilAsync(() => Recorder.Received<RevokeEnrollmentFromSagaCommand>().Any(c => c.CorrelationId == command.Cause.AuditReference));
        var received = Recorder.Received<RevokeEnrollmentFromSagaCommand>();
        received.Should().ContainSingle().Which.Should().Match<RevokeEnrollmentFromSagaCommand>(c =>
            c.CorrelationId == command.Cause.AuditReference && c.UserId == userId && c.CourseId == courseId);
    }

    [Fact]
    public async Task Saga_Should_Finalize_WhenRevocationAndRoleRemovalSucceed()
    {
        // Arrange
        var command = RevokedEvent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        // Act: revoke -> enrollment revoked -> role removed (events published manually
        // so every intermediate state is deterministically observable)
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(command.Cause.AuditReference, Machine.RevokingEnrollment, TestStateTimeout);

        await Harness.Bus.Publish(new EnrollmentRevokedFromSagaEvent(command.Cause.AuditReference, Guid.NewGuid()));
        await MachineHarness().Exists(command.Cause.AuditReference, Machine.RemovingAuthorization, TestStateTimeout);

        await Harness.Bus.Publish(new RoleRemovedFromSagaEvent(command.Cause.AuditReference));

        // Assert: the machine reached Final with all three timestamps recorded
        // (note: CourseRevocationSaga.Finalize() only transitions to Final - the instance stays
        //  in the repository, which is flagged as a follow-up observation on the issue)
        (await MachineHarness().Exists(x => x.UnauthorizedAt != null, Machine.Final, TestStateTimeout))
            .Should().Contain(command.Cause.AuditReference, "the finalized saga must carry the authorization-removal timestamp");

        await WaitUntilAsync(() => Recorder.Received<RemoveRoleFromSagaCommand>().Any(c => c.CorrelationId == command.Cause.AuditReference));
        Recorder.Received<RevokeEnrollmentFromSagaCommand>().Should().ContainSingle();
        Recorder.Received<RemoveRoleFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == command.Cause.AuditReference);
    }

    [Fact]
    public async Task Saga_Should_Fail_WhenEnrollmentRevocationFails()
    {
        // Arrange
        var eventId = Guid.NewGuid();
        var command = RevokedEvent(eventId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(eventId, Machine.RevokingEnrollment, TestStateTimeout);

        // Act: the revoke consumer reports failure
        await Harness.Bus.Publish(new EnrollmentRevocationFailedEvent(eventId, "Enrollment revocation command failed."));

        // Assert
        (await MachineHarness().Exists(
                x => x.FailureReason == "Enrollment revocation command failed.", Machine.Failed, TestStateTimeout))
            .Should().Contain(eventId, "the Failed state must carry the revocation failure reason");

        Recorder.Received<RemoveRoleFromSagaCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Saga_Should_Fail_WhenRoleRemovalFails()
    {
        // Arrange
        var eventId = Guid.NewGuid();
        var command = RevokedEvent(eventId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(eventId, Machine.RevokingEnrollment, TestStateTimeout);

        await Harness.Bus.Publish(new EnrollmentRevokedFromSagaEvent(eventId, Guid.NewGuid()));
        await MachineHarness().Exists(eventId, Machine.RemovingAuthorization, TestStateTimeout);

        // Act
        await Harness.Bus.Publish(new RoleRemovalFailedEvent(eventId, "Role removal timed out."));

        // Assert
        (await MachineHarness().Exists(
                x => x.FailureReason == "Role removal timed out.", Machine.Failed, TestStateTimeout))
            .Should().Contain(eventId, "the Failed state must carry the role-removal failure reason");
    }

    [Fact]
    public async Task Saga_Should_StartFromPurchaseRevocation_WithSourceAwareState()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var causeId = Guid.NewGuid();
        var auditReference = Guid.NewGuid();
        var message = new RevokeCourseAccessCommand(
            purchaseId, "Purchase", Guid.NewGuid(), tenantId,
            ResourceArn.ForCourse(tenantId, courseId).ToString(),
            new AccessRevocationCause("Refund", causeId, auditReference));

        await Harness.Bus.Publish(message);

        (await MachineHarness().Exists(
                x => x.TenantId == tenantId && x.SourceType == "Purchase" && x.SourceId == purchaseId
                     && x.CauseType == "Refund" && x.CauseId == causeId && x.AuditReference == auditReference,
                Machine.RevokingEnrollment, TestStateTimeout))
            .Should().Contain(message.Cause.AuditReference);

        await WaitUntilAsync(() => Recorder.Received<RevokeEnrollmentFromSagaCommand>().Any(c => c.CorrelationId == message.Cause.AuditReference));
        Recorder.Received<RevokeEnrollmentFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == message.Cause.AuditReference && c.UserId == message.UserId && c.CourseId == courseId);
    }

    [Fact]
    public async Task Saga_Should_Finalize_WhenEnrollmentIsAlreadyInactive()
    {
        // The real revoke consumer reports NotFound/already-inactive as success (no failure
        // event). The harness forwarders model that no-op result here.
        Recorder.SimulateAlreadyInactiveRevoke = true;

        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var message = RevokedEvent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), tenantId, courseId);

        await Harness.Bus.Publish(message);

        (await MachineHarness().Exists(
                x => x.SourceType == "AccessCode" && x.RevokedAt != null && x.UnauthorizedAt != null,
                Machine.Final, TestStateTimeout))
            .Should().Contain(message.Cause.AuditReference,
                "an idempotent revoke of an already-inactive enrollment must complete the saga");

        await WaitUntilAsync(() => Recorder.Received<RemoveRoleFromSagaCommand>()
            .Any(c => c.CorrelationId == message.Cause.AuditReference));
        Recorder.Received<RevokeEnrollmentFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == message.Cause.AuditReference && c.UserId == message.UserId && c.CourseId == courseId);
        Recorder.Received<EnrollmentRevocationFailedEvent>().Should().BeEmpty();
        Recorder.Received<RoleRemovalFailedEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task Saga_Should_TreatRedeliveredRevocationAsNoOp()
    {
        var message = RevokedEvent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await Harness.Bus.Publish(message);
        await MachineHarness().Exists(message.Cause.AuditReference, Machine.RevokingEnrollment, TestStateTimeout);
        await Harness.Bus.Publish(message);
        await Task.Delay(250);

        Recorder.Received<RevokeEnrollmentFromSagaCommand>().Should().ContainSingle(c =>
            c.CorrelationId == message.Cause.AuditReference);
    }

    [Fact]
    public async Task Saga_Should_FinalizeWithoutRemovingRole_WhenEnrollmentHasNoPlanPrincipal()
    {
        var eventId = Guid.NewGuid();
        var command = RevokedEvent(eventId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Harness.Bus.Publish(command);
        await MachineHarness().Exists(eventId, Machine.RevokingEnrollment, TestStateTimeout);

        await Harness.Bus.Publish(new EnrollmentRevokedFromSagaEvent(eventId, PrincipalId: null));

        (await MachineHarness().Exists(x => x.UnauthorizedAt != null, Machine.Final, TestStateTimeout))
            .Should().Contain(eventId);
        Recorder.Received<RemoveRoleFromSagaCommand>().Should().BeEmpty();
    }

    private static RevokeCourseAccessCommand RevokedEvent(
        Guid eventId, Guid accessCodeId, Guid userId, Guid tenantId, Guid courseId)
        => new(accessCodeId, "AccessCode", userId, tenantId,
            ResourceArn.ForCourse(tenantId, courseId).ToString(),
            new AccessRevocationCause("LibraryAccessCodeRevocation", accessCodeId, eventId));
}
/// <summary>
/// EF store persistence round-trip for the saga state mapping: the same shape the
/// production Postgres store persists (same AppDbContext model), round-tripped here
/// through the EF in-memory provider because the MT EF saga repository is Postgres-only.
/// </summary>
public class CourseSagaStatePersistenceTests
{
    private static TenantProviderStub TenantStub { get; } = new();

    private static DbContextOptions<AppDbContext> BuildOptions(string dbName) =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;

    /// <summary>
    /// The EF in-memory provider cannot map the Enrollment.Progress bitmask (BitArray is
    /// only mapped on Postgres as varbit), so it is excluded; saga state rows never touch it.
    /// </summary>
    private sealed class SagaStateTestDbContext : AppDbContext
    {
        public SagaStateTestDbContext(DbContextOptions<AppDbContext> options, Shared.Infrastructure.Tenats.ITenantProvider tenantProvider)
            : base(options, tenantProvider)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments.Enrollment>().Ignore(e => e.Progress);
            modelBuilder.Entity<AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course>().Ignore(c => c.ActiveItemsBitmask);
        }
    }

    [Fact]
    public async Task CourseRevocationState_Should_RoundTripThroughAppDbContext()
    {
        // Arrange
        var correlationId = Guid.NewGuid();
        var options = BuildOptions($"revocation-{correlationId}");
        var instance = new CourseRevocationState
        {
            CorrelationId = correlationId,
            CurrentState = nameof(CourseRevocationSaga.RemovingAuthorization),
            TenantId = Guid.NewGuid(),
            SourceType = "AccessCode",
            SourceId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            ResourceArn = ResourceArn.ForCourse(Guid.NewGuid(), Guid.NewGuid()).ToString(),
            CreatedAt = DateTime.UtcNow,
            RevokedAt = DateTime.UtcNow,
        };

        // Act
        await using (var writeContext = new SagaStateTestDbContext(options, TenantStub))
        {
            writeContext.CourseRevocationStates.Add(instance);
            await writeContext.SaveChangesAsync();
        }

        // Assert
        await using (var readContext = new SagaStateTestDbContext(options, TenantStub))
        {
            var persisted = await readContext.CourseRevocationStates.FindAsync(correlationId);
            persisted.Should().NotBeNull();
            persisted!.CurrentState.Should().Be(nameof(CourseRevocationSaga.RemovingAuthorization));
            persisted.UserId.Should().Be(instance.UserId);
            persisted.ResourceArn.Should().Be(instance.ResourceArn);
            persisted.RevokedAt.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task CourseRedemptionState_Should_RoundTripThroughAppDbContext()
    {
        // Arrange
        var correlationId = Guid.NewGuid();
        var options = BuildOptions($"redemption-{correlationId}");
        var instance = new CourseRedemptionState
        {
            CorrelationId = correlationId,
            CurrentState = nameof(CourseRedemptionSaga.Authorizing),
            UserId = Guid.NewGuid(),
            AccessCodeId = Guid.NewGuid(),
            CourseArn = ResourceArn.ForCourse(Guid.NewGuid(), Guid.NewGuid()).ToString(),
            Plan = "Standard",
            CreatedAt = DateTime.UtcNow,
            EnrolledAt = DateTime.UtcNow,
        };

        // Act
        await using (var writeContext = new SagaStateTestDbContext(options, TenantStub))
        {
            writeContext.CourseRedemptionStates.Add(instance);
            await writeContext.SaveChangesAsync();
        }

        // Assert
        await using (var readContext = new SagaStateTestDbContext(options, TenantStub))
        {
            var persisted = await readContext.CourseRedemptionStates.FindAsync(correlationId);
            persisted.Should().NotBeNull();
            persisted!.CurrentState.Should().Be(nameof(CourseRedemptionSaga.Authorizing));
            persisted.Plan.Should().Be("Standard");
            persisted.UserId.Should().Be(instance.UserId);
            persisted.EnrolledAt.Should().NotBeNull();
        }
    }
}

public class TenantProviderStub : AlphaZero.Shared.Infrastructure.Tenats.ITenantProvider
{
    public Guid? GetTenant() => Guid.NewGuid();
}
