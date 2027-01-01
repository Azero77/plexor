using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using VideoUploading.Tests.Integration.Abstractions;
using Xunit;

namespace VideoUploading.Tests.Integration;

public class OfflineVideoKeyTests : BaseIntegrationTest
{
    private readonly RSA _rsa;
    private readonly string _publicKeyPem;

    public OfflineVideoKeyTests(ApiFactory factory) : base(factory)
    {
        _rsa = RSA.Create();
        _publicKeyPem = _rsa.ExportRSAPublicKeyPem();
    }

    private string GenerateSignature(string path, string timestamp)
    {
        var dataToVerify = $"{path}:{timestamp}";
        var dataBytes = Encoding.UTF8.GetBytes(dataToVerify);
        var signatureBytes = _rsa.SignData(dataBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signatureBytes);
    }

    [Fact]
    public async Task GetVideoKey_ShouldReturnForbidden_WhenRequestMissingSignature()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        var videoId = Guid.NewGuid();
        var user = TenantUser.Create(tenantId, "test-user", "Test User").Value;
        user.RegisterDevice("My Phone", DevicePlatform.Android, _publicKeyPem, DateTime.UtcNow);
        var deviceId = user.Devices.First().Id;
        user.SetMainDevice(deviceId, DateTime.UtcNow);
        DbContext.TenantUsers.Add(user);

        var condition = new ConditionNode("DeviceId", Operator.IsMainDevice, JsonDocument.Parse("true").RootElement);
        var managedPolicy = new ManagedPolicy(Guid.NewGuid(), "VideoPolicy", new() 
        { 
            ManagedPolicyStatement.Create("S1", new() { "video:Stream" }, true, condition) .Value
        });

        var principal = Principal.Create(Guid.NewGuid(), "video-role", "hash", "Role", PrincipalType.Role, null, tenantId).Value;
        principal.AddPolicy(managedPolicy);
        Resolve<IManagedPolicyRepository>().Add(managedPolicy);
        Resolve<IPrincipalRepository>().Add(principal);

        var assignment = TenantUserPrincipalAssignment.Create(tenantId, user, principal, $"az:video:{tenantId}:videos/video/{videoId}", DateTime.UtcNow).Value;
        DbContext.TenantPrincipalAssignments.Add(assignment);
        await DbContext.SaveChangesAsync();

        // Act - No signature headers
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/video/keys/{videoId}");
        request.Headers.Add("X-Test-User-Id", user.Id.ToString());
        request.Headers.Add("X-TenantId", tenantId.ToString());

        var response = await Client.SendAsync(request);

        // Assert
        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "because unauthorized access should be blocked. Response: " + responseBody);
    }

    [Fact]
    public async Task GetVideoKey_ShouldPassAuthorization_WhenRequestHasValidSignatureFromMainDevice()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        SetTenant(tenantId);

        var videoId = Guid.NewGuid();
        var user = TenantUser.Create(tenantId, "test-user-2", "Test User").Value;
        user.RegisterDevice("My Phone", DevicePlatform.Android, _publicKeyPem, DateTime.UtcNow);
        var deviceId = user.Devices.First().Id;
        user.SetMainDevice(deviceId, DateTime.UtcNow);
        DbContext.TenantUsers.Add(user);

        var condition = new ConditionNode("DeviceId", Operator.IsMainDevice, JsonDocument.Parse("true").RootElement);
        var managedPolicy = new ManagedPolicy(Guid.NewGuid(), "VideoPolicy2", new() 
        { 
            ManagedPolicyStatement.Create("S1", new() { "video:Stream" }, true, condition) .Value
        });

        var principal = Principal.Create(Guid.NewGuid(), "video-role-2", "hash", "Role", PrincipalType.Role, null, tenantId).Value;
        principal.AddPolicy(managedPolicy);
        Resolve<IManagedPolicyRepository>().Add(managedPolicy);
        Resolve<IPrincipalRepository>().Add(principal);

        var assignment = TenantUserPrincipalAssignment.Create(tenantId, user, principal, $"az:video:{tenantId}:videos/video/{videoId}", DateTime.UtcNow).Value;
        DbContext.TenantPrincipalAssignments.Add(assignment);
        await DbContext.SaveChangesAsync();

        // Act - Valid headers
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var path = $"videos/video/{videoId}";
        var signature = GenerateSignature(path, timestamp);

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/video/keys/{videoId}");
        request.Headers.Add("X-Test-User-Id", user.Id.ToString());
        request.Headers.Add("X-TenantId", tenantId.ToString());
        request.Headers.Add("X-Device-Id", deviceId.ToString());
        request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Signature", signature);

        var response = await Client.SendAsync(request);

        // Assert
        // We expect NotFound (404) because the video doesn't actually exist in the VideoUploading module's DB.
        // If authorization failed, it would have returned 403 Forbidden.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetVideoKey_ShouldPassAuthorization_WhenValidPlaybackTicketProvidedInHeader()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var ticketSigner = Resolve<AlphaZero.Shared.Security.IPlaybackTicketSigner>();
        var ticket = ticketSigner.GenerateTicket(tenantId, userId, videoId);

        // Act - Request with matching tenant/user and valid ticket in header
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/video/keys/{videoId}");
        request.Headers.Add("X-TenantId", tenantId.ToString());
        request.Headers.Add("X-Test-User-Id", userId.ToString());
        request.Headers.Add("X-Playback-Ticket", ticket);

        var response = await Client.SendAsync(request);

        // Assert - 404 means authorization succeeded and reached handler (secret not found for dummy video)
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetVideoKey_ShouldPassAuthorization_WhenValidPlaybackTicketProvidedInQuery()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var ticketSigner = Resolve<AlphaZero.Shared.Security.IPlaybackTicketSigner>();
        var ticket = ticketSigner.GenerateTicket(tenantId, userId, videoId);

        // Act - Request with matching tenant/user and valid ticket in query param
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/video/keys/{videoId}?ticket={Uri.EscapeDataString(ticket)}");
        request.Headers.Add("X-TenantId", tenantId.ToString());
        request.Headers.Add("X-Test-User-Id", userId.ToString());

        var response = await Client.SendAsync(request);

        // Assert - 404 means authorization succeeded and reached handler
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetVideoKey_ShouldReturnForbidden_WhenInvalidPlaybackTicketProvided()
    {
        // Arrange
        var videoId = Guid.NewGuid();

        // Act - Request with tampered ticket
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/video/keys/{videoId}?ticket=tampered.ticket.payload");

        var response = await Client.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
