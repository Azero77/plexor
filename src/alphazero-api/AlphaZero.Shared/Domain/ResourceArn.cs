using AlphaZero.Shared.Authorization;
using ErrorOr;
using Microsoft.AspNetCore.Components.Forms;
using System.Text.RegularExpressions;

namespace AlphaZero.Shared.Domain;

/// <summary>
/// Represents a specific, fully-qualified Resource Name.
/// Must NOT contain wildcards.
/// Format: az:{service}:{tenantId}:{resourcePath}
/// </summary>
public class ResourceArn
{
    public string Value { get; private set; } = string.Empty;

    public const string Prefix = "az";
    public const string GlobalTenant = "global";
    public static ResourceArn AppUrn => new ResourceArn("az:platform:global:platform/root");
    // Strict pattern for concrete ARNs
    private static readonly Regex ConcreteRegex = new(@"^az:(?<service>[a-zA-Z]+):(?<tenantId>[a-zA-Z0-9-]+):(?<resourcePath>[A-Za-z0-9\/\-]+)$", RegexOptions.Compiled);
    private static readonly Regex ServiceRegex = new(@"^[a-zA-Z]+$", RegexOptions.Compiled);

    private ResourceArn() { } // EF Core

    private ResourceArn(string value)
    {
        Value = value.ToLowerInvariant();
    }

    public string Service => GetPart("service");
    public string TenantIdString => GetPart("tenantId");
    public string ResourcePath => GetPart("resourcePath");

    private string GetPart(string groupName)
    {
        var match = ConcreteRegex.Match(Value);
        return match.Success ? match.Groups[groupName].Value : string.Empty;
    }

    internal static bool IsEmptyGuid(string value) =>
        Guid.TryParse(value, out var parsed) && parsed == Guid.Empty;

    private static Guid EnsureNonEmptyTenantId(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId cannot be Guid.Empty. Use 'global' for platform/outside-tenant ARNs.", nameof(tenantId));

        return tenantId;
    }

    private static string EnsureValidService(string service)
    {
        if (string.IsNullOrWhiteSpace(service) || !ServiceRegex.IsMatch(service))
            throw new ArgumentException("Service must contain letters only and cannot be empty or contain wildcards.", nameof(service));

        return service;
    }

    public static ErrorOr<ResourceArn> Create(string service, string tenantId, string resourcePath)
    {
        if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(resourcePath))
            return Error.Validation("Identity.Application", "ResourceArn segments (service, tenantId, resourcePath) cannot be empty.");

        if (service.Contains('*') || tenantId.Contains('*') || resourcePath.Contains('*'))
            return Error.Validation("Identity.Application", "ResourceArn cannot contain wildcards. Use ResourcePattern for scopes");

        if (IsEmptyGuid(tenantId))
            return Error.Validation("Identity.Application", "ResourceArn tenantId cannot be Guid.Empty. Use 'global' for platform/outside-tenant ARNs.");

        var raw = $"{Prefix}:{service}:{tenantId}:{resourcePath}";
        if (!ConcreteRegex.IsMatch(raw))
            return Error.Validation("Identity.Application", "Invalid Resource Arn format. Expected az:{service}:{tenantId}:{path}");

        return new ResourceArn(raw);
    }

    public static ErrorOr<ResourceArn> Create(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Error.Validation("Identity.Application", "Resource Arn cannot be empty.");

        var match = ConcreteRegex.Match(value);

        if (!match.Success)
            return Error.Validation("Identity.Application", "Invalid Resource Arn format. Expected az:{service}:{tenantId}:{path}");

        if (IsEmptyGuid(match.Groups["tenantId"].Value))
            return Error.Validation("Identity.Application", "ResourceArn tenantId cannot be Guid.Empty. Use 'global' for platform/outside-tenant ARNs.");

        return new ResourceArn(value);
    }

    public static bool TryParse(string value, out ResourceArn output)
    {
        output = new ResourceArn();
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = ConcreteRegex.Match(value);
        if (!match.Success || IsEmptyGuid(match.Groups["tenantId"].Value))
            return false;

        output = new ResourceArn(value);
        return true;
    }
    public override string ToString() => Value;

    public Guid? ExtractResourceId()
    {
        var last = ResourcePath.Split('/').LastOrDefault();
        return Guid.TryParse(last, out var id) ? id : null;
    }

    public override bool Equals(object? obj) => obj is ResourceArn other && Value == other.Value;
    public override int GetHashCode() => Value.GetHashCode();

    public static bool operator ==(ResourceArn? left, ResourceArn? right) =>
        ReferenceEquals(left, right) || (left is not null && right is not null && left.Value == right.Value);

    public static bool operator !=(ResourceArn? left, ResourceArn? right) => !(left == right);

    public bool ContainsSubResource(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            return false;

        var normalizedRequested = requestedPath.ToLowerInvariant();
        return ResourcePath == normalizedRequested || normalizedRequested.StartsWith(ResourcePath + "/");
    }

    public bool IsRequestedPathContainedInResource(string requestedPath) => ContainsSubResource(requestedPath);

    // --- Static Factories ---

    public static ResourceArn ForServiceRoot(string service, Guid? tenantId = null)
    {
        var validatedService = EnsureValidService(service);
        var tenantSegment = tenantId is null ? GlobalTenant : EnsureNonEmptyTenantId(tenantId.Value).ToString();
        return new($"az:{validatedService}:{tenantSegment}:root");
    }

    public static ResourceArn ForTenant(Guid tenantId) => new($"az:tenant:{EnsureNonEmptyTenantId(tenantId)}:tenants/tenant/{tenantId}");
    public static ResourceArn ForUser(Guid userId) => new($"az:user:{GlobalTenant}:identity/user/{userId}");
    public static ResourceArn ForPrincipal(Guid tenantId, Guid principalId) => new($"az:principal:{EnsureNonEmptyTenantId(tenantId)}:identity/principal/{principalId}");
    public static ResourceArn ForPolicy(Guid tenantId, Guid policyId) => new($"az:policy:{EnsureNonEmptyTenantId(tenantId)}:identity/policy/{policyId}");
    public static ResourceArn ForSubject(Guid tenantId, Guid subjectId) => new($"az:subject:{EnsureNonEmptyTenantId(tenantId)}:courses/subject/{subjectId}");
    public static ResourceArn ForCourse(Guid tenantId, Guid courseId) => new($"az:course:{EnsureNonEmptyTenantId(tenantId)}:courses/course/{courseId}");
    public static ResourceArn ForSection(Guid tenantId, Guid courseId, Guid sectionId) => new($"az:section:{EnsureNonEmptyTenantId(tenantId)}:courses/course/{courseId}/section/{sectionId}");
    public static ResourceArn ForLesson(Guid tenantId, Guid courseId, Guid sectionId, Guid lessonId) => new($"az:lesson:{EnsureNonEmptyTenantId(tenantId)}:courses/course/{courseId}/section/{sectionId}/lesson/{lessonId}");
    public static ResourceArn ForAssessment(Guid tenantId, Guid courseId, Guid sectionId, Guid assessmentId) => new($"az:assessment:{EnsureNonEmptyTenantId(tenantId)}:courses/course/{courseId}/section/{sectionId}/assessment/{assessmentId}");
    public static ResourceArn ForEnrollment(Guid tenantId, Guid enrollmentId) => new($"az:enrollment:{EnsureNonEmptyTenantId(tenantId)}:courses/enrollment/{enrollmentId}");
    public static ResourceArn ForVideo(Guid tenantId, Guid videoId) => new($"az:video:{EnsureNonEmptyTenantId(tenantId)}:videos/video/{videoId}");
    public static ResourceArn ForCourseVideo(Guid tenantId, Guid videoId, Guid courseId) => new($"az:coursevideo:{EnsureNonEmptyTenantId(tenantId)}:courses/course/{courseId}/video/{videoId}");
    public static ResourceArn ForLibrary(Guid tenantId, Guid libraryId) => new($"az:library:{EnsureNonEmptyTenantId(tenantId)}:libraries/library/{libraryId}");
    public static ResourceArn ForAccessCode(Guid tenantId, Guid codeId) => new($"az:accesscode:{EnsureNonEmptyTenantId(tenantId)}:libraries/code/{codeId}");
    public static ResourceArn ForAssessment(Guid tenantId, Guid assessmentId) => new($"az:assessment:{EnsureNonEmptyTenantId(tenantId)}:assessments/assessment/{assessmentId}");
    public static ResourceArn ForAssessmentSubmission(Guid tenantId, Guid submissionId) => new($"az:submission:{EnsureNonEmptyTenantId(tenantId)}:assessments/submission/{submissionId}");
    public static ResourceArn ForDocument(Guid tenantId, Guid documentId) => new($"az:document:{EnsureNonEmptyTenantId(tenantId)}:documents/document/{documentId}");
    public static ResourceArn ForInlineResource(Guid tenantId, Guid resourceId) => new($"az:inline:{EnsureNonEmptyTenantId(tenantId)}:inline/{resourceId}");
}
/// <summary>
/// Represents a permission scope pattern.
/// CAN contain wildcards and placeholders.
/// Strict 4-segment format: az:{service}:{tenantId}:{resourcePathPattern}
/// </summary>
public class ResourcePattern
{
    public string Value { get; private set; }

    private static readonly Regex PatternRegex = new(@"^(?<prefix>az):(?<service>[a-zA-Z*]+):(?<tenantId>[a-zA-Z0-9*-]+):(?<resourcePath>[A-Za-z0-9/*\-{}]+)$", RegexOptions.Compiled);
    private static readonly Regex PlaceholderRegex = new(@"\{[^{}/]+\}", RegexOptions.Compiled);


    private ResourcePattern(string value)
    {
        Value = value.ToLowerInvariant();
    }
    public static ErrorOr<ResourcePattern> Create(string value)
    {
        var result = IsValidPattern(value);
        if (result.IsError)
            return result.Errors;

        return new ResourcePattern(value);
    }

    public static ErrorOr<Match> IsValidPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return Error.Validation("Identity.Application", "Pattern cannot be empty.");

        var match = PatternRegex.Match(pattern);

        if (!match.Success)
            return Error.Validation("Identity.Application", "Invalid ARN pattern format. Expected strict 4-segment format: az:{service}:{tenantId}:{resourcePath}.");

        var tenantId = match.Groups["tenantId"].Value;
        if (ResourceArn.IsEmptyGuid(tenantId))
            return Error.Validation("Identity.Application", "ARN pattern tenantId cannot be Guid.Empty. Use 'global' for platform/outside-tenant scopes.");

        var resourcePath = match.Groups["resourcePath"].Value;
        if (resourcePath.Contains('*') && !resourcePath.EndsWith('*'))
            return Error.Validation("Identity.Application", "Invalid ARN pattern format: wildcard '*' is only allowed at the end of the resource path.");

        if (!IsValidPath(resourcePath))
            return Error.Validation("Identity.Application", "Invalid ARN pattern format: resource path contains invalid characters.");

        return match;
    }


    public string Service => GetPart("service");
    public string TenantIdString => GetPart("tenantId");
    public string ResourcePath => GetPart("resourcePath");

    private string GetPart(string groupName)
    {
        var match = PatternRegex.Match(Value);
        return match.Success ? match.Groups[groupName].Value : string.Empty;
    }

    public static bool IsValidPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (segment == "*") continue;
            if (segment.StartsWith("{") && segment.EndsWith("}")) continue;
            if (!Regex.IsMatch(segment, @"^[a-zA-Z0-9-]+$")) return false;
        }

        return true;
    }

    public bool IsMatch(ResourceArn arn)
    {
        var match = PatternRegex.Match(Value);
        if (!match.Success) return false;

        var pPrefix = match.Groups["prefix"].Value;
        var pService = match.Groups["service"].Value;
        var pTenantId = match.Groups["tenantId"].Value;
        var pResourcePath = match.Groups["resourcePath"].Value;

        // Prefix check (az)
        if (pPrefix != ResourceArn.Prefix) return false;

        // Service check: strictly enforce non-'*' pService
        if (pService != "*" && !string.Equals(pService, arn.Service, StringComparison.OrdinalIgnoreCase))
            return false;

        // Tenant check: strict 4-segment pattern requires explicit '*' or matching tenantId/global
        if (pTenantId != "*" && !string.Equals(pTenantId, arn.TenantIdString, StringComparison.OrdinalIgnoreCase))
            return false;

        // Resource Path check
        if (pResourcePath == "*")
            return true;

        var hasPlaceholder = pResourcePath.Contains('{');
        if (!hasPlaceholder)
        {
            if (pResourcePath.EndsWith('*'))
            {
                var prefix = pResourcePath.TrimEnd('*', '/');
                return arn.ResourcePath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                       arn.ResourcePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(pResourcePath, arn.ResourcePath, StringComparison.OrdinalIgnoreCase);
        }

        // Convert placeholder pattern (including optional trailing /* or *) into a regex.
        string pathRegexPattern;
        if (pResourcePath.EndsWith("/*", StringComparison.Ordinal))
        {
            var basePattern = ExpandPlaceholders(pResourcePath[..^2]);
            pathRegexPattern = $"^{basePattern}(?:/.*)?$";
        }
        else if (pResourcePath.EndsWith('*'))
        {
            var basePattern = ExpandPlaceholders(pResourcePath[..^1]);
            pathRegexPattern = $"^{basePattern}.*$";
        }
        else
        {
            pathRegexPattern = $"^{ExpandPlaceholders(pResourcePath)}$";
        }

        try
        {
            return Regex.IsMatch(arn.ResourcePath, pathRegexPattern, RegexOptions.IgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ExpandPlaceholders(string pattern)
    {
        var sb = new System.Text.StringBuilder();
        var lastIndex = 0;

        foreach (Match placeholder in PlaceholderRegex.Matches(pattern))
        {
            sb.Append(Regex.Escape(pattern[lastIndex..placeholder.Index]));
            sb.Append("[^/]+");
            lastIndex = placeholder.Index + placeholder.Length;
        }

        sb.Append(Regex.Escape(pattern[lastIndex..]));
        return sb.ToString();
    }

    public static ResourcePattern All => new ResourcePattern("az:*:*:*");

    public override string ToString() => Value;

    public override bool Equals(object? obj) => obj is ResourcePattern other && Value == other.Value;
    public override int GetHashCode() => Value.GetHashCode();
}
