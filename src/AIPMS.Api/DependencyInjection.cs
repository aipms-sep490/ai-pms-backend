using Microsoft.AspNetCore.Mvc;
using System.Net;
using AIPMS.Api.Middleware;
using System.Security.Claims;
using System.Threading.RateLimiting;
using AIPMS.Api.Configuration;
using AIPMS.Api.Security;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Evaluations.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Serilog;
using Serilog.Formatting.Compact;

namespace AIPMS.Api;

public static class DependencyInjection
{
    public static IServiceCollection AddApi(this IServiceCollection services)
    {
        services.AddTrustedProxyHeaders();
        services.AddOptions<RateLimitingSettings>()
            .BindConfiguration(RateLimitingSettings.SectionName);
        services.AddOptions<ScheduledNotificationSettings>()
            .BindConfiguration(ScheduledNotificationSettings.SectionName)
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<NotificationEmailSettings>()
            .BindConfiguration(NotificationEmailSettings.SectionName)
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<MeetingReminderSettings>()
            .BindConfiguration(MeetingReminderSettings.SectionName)
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AIPMS.Application.Features.Projects.Models.RiskAlertSettings>()
            .BindConfiguration(AIPMS.Application.Features.Projects.Models.RiskAlertSettings.SectionName)
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<DualDeptSlaSettings>()
            .BindConfiguration(DualDeptSlaSettings.SectionName)
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AIPMS.Application.Common.Options.DepartmentDigestSettings>()
            .BindConfiguration(AIPMS.Application.Common.Options.DepartmentDigestSettings.SectionName);
        services.AddOptions<AIPMS.Application.Common.Options.ExecutionConcurrencySettings>()
            .BindConfiguration(AIPMS.Application.Common.Options.ExecutionConcurrencySettings.SectionName);
        services.AddOptions<AIPMS.Application.Common.Options.FinalSubmissionSettings>()
            .BindConfiguration(AIPMS.Application.Common.Options.FinalSubmissionSettings.SectionName);
        services.AddHostedService<Services.MeetingReminderWorker>();
        services.AddHostedService<Services.ScheduledNotificationWorker>();
        services.AddHostedService<Services.RiskAlertWorker>();
        services.AddHostedService<Services.EduNextReminderWorker>();
        services.AddHostedService<Services.DualDeptSlaWorker>();
        services.AddHostedService<Services.DepartmentDailyDigestWorker>();
        services.AddHostedService<Services.NotificationEmailWorker>();
        services.AddHostedService<Services.PasswordRecoveryWorker>();
        services.AddHostedService<Services.GoogleChallengeCleanupWorker>();
        services.AddHostedService<Services.VideoCleanupWorker>();
        services.AddHostedService<Services.ChatOutboxWorker>();
        services.AddHostedService<Services.NotificationRealtimeWorker>();
        services.AddHostedService<Services.ChatUploadCleanupWorker>();
        services.AddSingleton<Hubs.ChatConnections>();
        services.AddScoped<Hubs.ChatDelivery>();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatRealtimeNotifier, Hubs.ApiChatRealtimeNotifier>();
        services.AddSingleton<Hubs.ChatHubFilter>();
        services.AddOptions<CorsSettings>()
            .BindConfiguration(CorsSettings.SectionName)
            .ValidateDataAnnotations()
            .Validate(
                static settings => settings.AllowedOrigins.All(IsAbsoluteHttpOrigin),
                "Every CORS origin must be an absolute HTTP or HTTPS URL.")
            .ValidateOnStart();

        services.AddHttpContextAccessor();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatCredentialGuard, ChatCredentialGuard>();
        services.AddRateLimiter(options => options.AddPolicy("chat-read", context =>
            RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 180, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        services.AddRateLimiter(options => options.AddPolicy("chat-write", context =>
            RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = context.RequestServices.GetRequiredService<IOptions<AIPMS.Application.Features.Chat.ChatSettings>>().Value.SendsPerMinute,
                    Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        services.AddScoped<ICurrentUser, HttpContextCurrentUser>();
        services.AddScoped<IRequestContext, HttpRequestContext>();
        services.AddScoped<IAuthorizationHandler, ProjectAccessAuthorizationHandler>();
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();

            options.AddPolicy(
                AuthorizationPolicies.AdminOnly,
                policy => policy.RequireRole(AppRoles.Admin));
            options.AddPolicy(
                AuthorizationPolicies.AccountSecurityManagement,
                policy => policy.RequireRole(AppRoles.Admin));
            options.AddPolicy(
                AuthorizationPolicies.AcademicManagement,
                policy => policy.RequireRole(AppRoles.Admin, AppRoles.DepartmentStaff));
            options.AddPolicy(
                AuthorizationPolicies.LecturerOnly,
                policy => policy.RequireRole(AppRoles.Lecturer));
            options.AddPolicy(
                AuthorizationPolicies.StudentOnly,
                policy => policy.RequireRole(AppRoles.Student));
            options.AddPolicy(
                AuthorizationPolicies.ProjectAccess,
                policy =>
                {
                    policy.RequireAuthenticatedUser();
                    policy.AddRequirements(new ProjectAccessRequirement());
                });
        });

        services.AddOptions<ObservabilitySettings>()
            .BindConfiguration(ObservabilitySettings.SectionName)
            .ValidateDataAnnotations()
            .Validate(
                static settings => !string.IsNullOrWhiteSpace(settings.LogFilePath),
                "The observability log file path cannot be empty.")
            .ValidateOnStart();

        services.AddSerilog((serviceProvider, loggerConfiguration) =>
        {
            var settings = serviceProvider
                .GetRequiredService<IOptions<ObservabilitySettings>>()
                .Value;

            loggerConfiguration
                .MinimumLevel.Is(settings.MinimumLevel)
                .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Application", settings.ApplicationName)
                .WriteTo.Console()
                .WriteTo.File(
                    new CompactJsonFormatter(),
                    settings.LogFilePath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: settings.RetainedFileCountLimit,
                    shared: true);
        });

        services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                var problem = context.ProblemDetails;
                var http = context.HttpContext;
                var status = problem.Status ?? http.Response.StatusCode;
                problem.Status ??= status;
                problem.Instance ??= http.Request.Path;

                if (!problem.Extensions.ContainsKey("traceId"))
                {
                    problem.Extensions["traceId"] = http.TraceIdentifier;
                }
                if (!problem.Extensions.ContainsKey("correlationId"))
                {
                    problem.Extensions["correlationId"] = ExceptionHandlingMiddleware.ResolveCorrelationId(http);
                }
                if (!problem.Extensions.ContainsKey("message"))
                {
                    problem.Extensions["message"] = problem.Detail ?? problem.Title ?? "An error occurred.";
                }

                if (!problem.Extensions.ContainsKey("code"))
                {
                    var fallbackCode = status switch
                    {
                        StatusCodes.Status400BadRequest => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.ValidationFailed,
                        StatusCodes.Status401Unauthorized => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.Unauthorized,
                        StatusCodes.Status403Forbidden => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.Forbidden,
                        StatusCodes.Status404NotFound => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.NotFound,
                        StatusCodes.Status413PayloadTooLarge => "UPLOAD_TOO_LARGE",
                        StatusCodes.Status429TooManyRequests => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.RateLimited,
                        StatusCodes.Status500InternalServerError => AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.InternalServerError,
                        _ => null
                    };
                    if (fallbackCode is not null)
                    {
                        problem.Extensions["code"] = fallbackCode;
                    }
                }

                if (problem.Extensions.TryGetValue("code", out var codeValue) && !problem.Extensions.ContainsKey("errorCode"))
                {
                    problem.Extensions["errorCode"] = codeValue;
                }

                if (!problem.Extensions.ContainsKey("retryable"))
                {
                    problem.Extensions["retryable"] = status is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable;
                }

                if (problem is ValidationProblemDetails validationProblem
                    && status is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
                    && !problem.Extensions.ContainsKey("fieldErrors"))
                {
                    problem.Extensions["fieldErrors"] = validationProblem.Errors;
                }
            };
        });
        services.AddControllers(options =>
        {
            // The iterative FluentValidation tree validator handles rubric descendants.
            options.ModelMetadataDetailsProviders.Add(new SuppressChildValidationMetadataProvider(typeof(RubricCriterionInput)));
        }).AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.MaxDepth = 2 * RubricHierarchy.MaxNodes + 16;
            options.JsonSerializerOptions.Converters.Add(new AIPMS.Application.Common.Serialization.UtcDateTimeJsonConverter());
            options.JsonSerializerOptions.Converters.Add(new AIPMS.Application.Common.Serialization.NullableUtcDateTimeJsonConverter());
        });
        services.Configure<ApiBehaviorOptions>(options =>
        {
            var originalFactory = options.InvalidModelStateResponseFactory;
            options.InvalidModelStateResponseFactory = context =>
            {
                var isMultipartExceeded = context.ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Any(e => e.ErrorMessage.Contains("Multipart body length limit", StringComparison.OrdinalIgnoreCase)
                           || e.ErrorMessage.Contains("Request body too large", StringComparison.OrdinalIgnoreCase));

                if (isMultipartExceeded)
                {
                    var endpoint = context.HttpContext.GetEndpoint();
                    var limitMeta = endpoint?.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>();
                    var maxBytes = limitMeta?.MaxRequestBodySize
                        ?? context.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;

                    var problem = new ProblemDetails
                    {
                        Status = StatusCodes.Status413PayloadTooLarge,
                        Title = "Request entity too large.",
                        Type = "https://www.rfc-editor.org/rfc/rfc9110#section-15.5.14",
                        Instance = context.HttpContext.Request.Path
                    };
                    problem.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
                    problem.Extensions["correlationId"] = ExceptionHandlingMiddleware.ResolveCorrelationId(context.HttpContext);
                    problem.Extensions["message"] = "Request entity too large.";
                    problem.Extensions["code"] = "UPLOAD_TOO_LARGE";
                    problem.Extensions["errorCode"] = "UPLOAD_TOO_LARGE";
                    problem.Extensions["retryable"] = false;
                    if (maxBytes.HasValue)
                    {
                        problem.Extensions["maxBytes"] = maxBytes.Value;
                    }
                    return new ObjectResult(problem) { StatusCode = StatusCodes.Status413PayloadTooLarge };
                }

                return originalFactory(context);
            };
        });
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SchemaFilter<AIPMS.Api.OpenApi.WorkflowProblemDetailsSchemaFilter>();
            options.SchemaFilter<AIPMS.Api.OpenApi.DepartContractSchemaFilter>();
            options.OperationFilter<AIPMS.Api.OpenApi.DepartAuthorityOperationFilter>();
            options.OperationFilter<AIPMS.Api.OpenApi.StudentRosterOperationFilter>();
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "AI-PMS API",
                Version = "v1",
                Description = "Academic project lifecycle management and AI decision support."
            });

            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Enter the JWT access token."
            });
            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                }] = Array.Empty<string>()
            });
        });

        services.AddSingleton<IConfigureOptions<CorsOptions>, ConfigureCorsOptions>();
        services.AddCors();
        services.AddRateLimiter(options =>
        {
            // Keep an aggregate authentication quota per IP in addition to the
            // email/IP partition below, so rotating fake emails cannot bypass it.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                if (!HttpMethods.IsPost(httpContext.Request.Method)
                    || !httpContext.Request.Path.Equals("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase))
                    return RateLimitPartition.GetNoLimiter("non-auth");

                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var settings = httpContext.RequestServices
                    .GetService<IOptions<RateLimitingSettings>>()?.Value?.Authentication
                    ?? new AuthenticationRateLimitSettings();
                var isLoopback = httpContext.Connection.RemoteIpAddress is not null
                    && IPAddress.IsLoopback(httpContext.Connection.RemoteIpAddress);

                return RateLimitPartition.GetFixedWindowLimiter(
                    $"auth-ip:{ip}",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = isLoopback ? settings.AggregateLoopbackPermitLimit : settings.AggregatePermitLimit,
                        Window = TimeSpan.FromMinutes(Math.Max(1, settings.WindowMinutes)),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                var isAuth = context.HttpContext.Request.Path.StartsWithSegments("/api/v1/auth");
                await Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: isAuth ? "Too many authentication requests." : "Too many requests.",
                    detail: "Wait before retrying this operation.",
                    instance: context.HttpContext.Request.Path,
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.RateLimited,
                        ["errorCode"] = AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.RateLimited,
                        ["message"] = "Wait before retrying this operation.",
                        ["traceId"] = context.HttpContext.TraceIdentifier,
                        ["correlationId"] = ExceptionHandlingMiddleware.ResolveCorrelationId(context.HttpContext),
                        ["retryable"] = true
                    })
                    .ExecuteAsync(context.HttpContext);
            };
            options.AddPolicy("authentication", httpContext =>
            {
                var settings = httpContext.RequestServices
                    .GetService<IOptions<RateLimitingSettings>>()?.Value?.Authentication
                    ?? new AuthenticationRateLimitSettings();

                var remoteIp = httpContext.Connection.RemoteIpAddress;
                var ipStr = remoteIp?.ToString() ?? "unknown";
                var isLoopback = remoteIp != null && IPAddress.IsLoopback(remoteIp);

                string partitionKey;
                if (httpContext.Items.TryGetValue(AuthRateLimitingKeyMiddleware.AuthEmailItemKey, out var emailObj)
                    && emailObj is string email && !string.IsNullOrWhiteSpace(email))
                {
                    partitionKey = $"email:{email}_{ipStr}";
                }
                else if (httpContext.User.Identity?.IsAuthenticated == true)
                {
                    var userId = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? httpContext.User.FindFirst("sub")?.Value;
                    partitionKey = !string.IsNullOrWhiteSpace(userId)
                        ? $"user:{userId}_{ipStr}"
                        : $"ip:{ipStr}";
                }
                else
                {
                    partitionKey = $"ip:{ipStr}";
                }

                var permitLimit = isLoopback ? settings.LoopbackPermitLimit : settings.PermitLimit;
                var window = TimeSpan.FromMinutes(Math.Max(1, settings.WindowMinutes));

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = window,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
            options.AddPolicy("ai-assistant", httpContext =>
            {
                string partitionKey;
                if (httpContext.User.Identity?.IsAuthenticated == true)
                {
                    var userId = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? httpContext.User.FindFirst("sub")?.Value;

                    partitionKey = !string.IsNullOrWhiteSpace(userId)
                        ? $"user:{userId}"
                        : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                }
                else
                {
                    var ip = httpContext.Connection.RemoteIpAddress?.ToString();
                    partitionKey = string.IsNullOrWhiteSpace(ip) ? "ip:unknown" : $"ip:{ip}";
                }

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    static _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
        });

        services.AddSingleton<AIPMS.Api.Filters.AiDailyQuotaTracker>();
        services.AddHttpClient(AIPMS.Api.Health.GotenbergReadinessHealthCheck.HttpClientName);
        services.AddHealthChecks()
            .AddCheck<AIPMS.Api.Health.SqlReadinessHealthCheck>("sql", tags: ["ready"])
            .AddCheck<AIPMS.Api.Health.FileStorageReadinessHealthCheck>("storage", tags: ["ready"])
            .AddCheck<AIPMS.Api.Health.GotenbergReadinessHealthCheck>("gotenberg", tags: ["ready"])
            .AddCheck<AIPMS.Api.Health.OnnxRiskReadinessHealthCheck>("onnx_risk", tags: ["ready"]);

        return services;
    }

    private static bool IsAbsoluteHttpOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
