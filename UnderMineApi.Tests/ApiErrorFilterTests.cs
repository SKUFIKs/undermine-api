using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using UnderMineApi.Middleware;
using Xunit;

namespace UnderMineApi.Tests;

public class ApiErrorFilterTests
{
    private static ResultExecutingContext CreateContext(IActionResult result)
    {
        var httpContext = new DefaultHttpContext();
        var actionContext = new ActionContext(
            httpContext, new RouteData(), new ActionDescriptor());

        return new ResultExecutingContext(
            actionContext,
            Array.Empty<IFilterMetadata>(),
            result,
            controller: new object());
    }

    [Fact]
    public void PhysicalFileResult_IsLeftUntouched()
    {
        var file = new PhysicalFileResult("/tmp/example.json", "application/json");
        var context = CreateContext(file);

        new ApiErrorNormalizationFilter().OnResultExecuting(context);

        Assert.Same(file, context.Result);
        Assert.Equal(StatusCodes.Status200OK, context.HttpContext.Response.StatusCode);
    }

    [Fact]
    public void BadRequestObjectResult_IsNormalized()
    {
        var context = CreateContext(new BadRequestObjectResult(new
        {
            error = "INVALID_PATH",
            message = "Path is invalid."
        }));

        new ApiErrorNormalizationFilter().OnResultExecuting(context);

        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
    }

    [Fact]
    public void ExtraErrorFields_ArePreserved()
    {
        var challengeId = Guid.NewGuid();
        var context = CreateContext(new ObjectResult(new
        {
            status = StatusCodes.Status403Forbidden,
            error = "TELEGRAM_NOT_VERIFIED",
            message = "Account requires Telegram verification.",
            challengeId,
            botLink = "https://t.me/UnderMineBot?start=link_test",
            expiresAt = new DateTime(2026, 12, 3, 13, 35, 0, DateTimeKind.Utc)
        })
        {
            StatusCode = StatusCodes.Status403Forbidden
        });

        new ApiErrorNormalizationFilter().OnResultExecuting(context);

        var result = Assert.IsType<ObjectResult>(context.Result);
        var payload = JsonSerializer.SerializeToElement(result.Value);

        Assert.Equal("TELEGRAM_NOT_VERIFIED", payload.GetProperty("error").GetString());
        Assert.Equal(challengeId, payload.GetProperty("challengeId").GetGuid());
        Assert.Equal(
            "https://t.me/UnderMineBot?start=link_test",
            payload.GetProperty("botLink").GetString());
        Assert.True(payload.TryGetProperty("expiresAt", out _));
    }
}
