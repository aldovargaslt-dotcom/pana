using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Pana.Api.Api;

/// <summary>
/// Answers a rejected business rule with its reason instead of a generic 500.
/// Only exceptions thrown by this application count: a framework failure stays a 500.
/// </summary>
public class BusinessRuleExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, detail) = exception switch
        {
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict,
                "Someone else changed this at the same time. Reload and try again."),
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } =>
                (StatusCodes.Status409Conflict, "A record with the same data already exists."),
            ArgumentException when IsOurs(exception) => (StatusCodes.Status400BadRequest, exception.Message),
            InvalidOperationException when IsOurs(exception) => (StatusCodes.Status409Conflict, exception.Message),
            _ => (0, "")
        };
        if (status == 0) return false;

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(
            new ProblemDetails { Status = status, Detail = detail },
            options: null, contentType: "application/problem+json", ct);
        return true;
    }

    private static bool IsOurs(Exception exception) =>
        new StackTrace(exception).GetFrame(0)?.GetMethod()?.Module.Assembly == typeof(BusinessRuleExceptionHandler).Assembly;
}
