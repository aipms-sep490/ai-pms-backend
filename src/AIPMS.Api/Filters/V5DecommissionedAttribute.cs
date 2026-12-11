using AIPMS.Application.Common.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AIPMS.Api.Filters;

/// <summary>
/// AI-PMS V5.2 (FPTU): Decommissions grading, cold evaluation, appeals, legacy checkpoints,
/// V4 defense room scheduling, and 3D campus map endpoints with HTTP 410 Gone (RFC ProblemDetails).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class V5DecommissionedAttribute(string? detail = null) : Attribute, IAsyncResourceFilter
{
    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var problem = new ProblemDetails
        {
            Type = "https://www.rfc-editor.org/rfc/rfc9110#section-15.5.11",
            Title = "This feature has been decommissioned in AI-PMS V5.2.",
            Status = StatusCodes.Status410Gone,
            Detail = detail ?? "Tính năng này đã được ngắt theo chuẩn nghiệp vụ AI-PMS V5.2 (Đại học FPT).",
            Instance = context.HttpContext.Request.Path
        };
        problem.Extensions["code"] = WorkflowErrorCodes.FeatureDecommissionedV5;
        problem.Extensions["errorCode"] = WorkflowErrorCodes.FeatureDecommissionedV5;

        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status410Gone,
            ContentTypes = { "application/problem+json" }
        };
        return Task.CompletedTask;
    }
}
