using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Shared.Presentation.Middlewares;

/// <summary>
/// Global Exception Handler for any unhandled exception in the endpoints,
/// by default all the endpoints should handle exception by result pattern.
/// </summary>
public class GlobalExceptionHandler : IExceptionHandler
{
    private const string ProblemJsonContentType = "application/problem+json";
    private readonly IProblemDetailsService _problemDetailsService;
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(
        IProblemDetailsService problemDetailsService,
        ILogger<GlobalExceptionHandler> logger)
    {
        _problemDetailsService = problemDetailsService;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var status = exception switch
        {
            ApplicationException => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status500InternalServerError
        };

        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;

        _logger.LogError(
            exception,
            "Unhandled exception handled with status {StatusCode} (TraceId: {TraceId})",
            status,
            traceId);

        if (httpContext.Response.HasStarted)
        {
            return true;
        }

        var problemDetails = new ProblemDetails
        {
            Status = status,
            Title = status == StatusCodes.Status400BadRequest
                ? "The request could not be processed."
                : "An unexpected error occurred.",
            Type = status == StatusCodes.Status400BadRequest
                ? "https://tools.ietf.org/html/rfc9110#section-15.5.1"
                : "https://tools.ietf.org/html/rfc9110#section-15.6.1",
            Instance = httpContext.Request.Path.Value
        };
        problemDetails.Extensions["traceId"] = traceId;

        httpContext.Response.Clear();
        httpContext.Response.StatusCode = status;

        var written = await _problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problemDetails
        });

        if (!written)
        {
            await httpContext.Response.WriteAsJsonAsync(
                problemDetails,
                options: (JsonSerializerOptions?)null,
                contentType: ProblemJsonContentType,
                cancellationToken: cancellationToken);
        }

        return true;
    }
}
