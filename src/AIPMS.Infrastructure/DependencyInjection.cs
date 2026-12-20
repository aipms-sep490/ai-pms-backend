using System.Runtime.CompilerServices;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.FinalSubmissions.Abstractions;
using AIPMS.Application.Features.Results.Abstractions;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Email;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Abstractions.Projects;
using AIPMS.Application.Features.Deliverables.Abstractions;
using AIPMS.Infrastructure.Storage;
using AIPMS.Infrastructure.Services;
using AIPMS.Application.Features.Academic.Abstractions;
using AIPMS.Application.Features.AccountSecurity.Abstractions;
using AIPMS.Application.Features.Auth.Abstractions;
using AIPMS.Application.Features.Meetings.Abstractions;
using AIPMS.Application.Features.Milestones.Abstractions;
using AIPMS.Application.Features.MilestoneTemplates.Abstractions;
using AIPMS.Application.Features.ProgressReports.Abstractions;
using AIPMS.Application.Features.Notifications.Abstractions;
using AIPMS.Application.Features.Contributions.Abstractions;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Semesters.Abstractions;
using AIPMS.Application.Features.Supervisors.Abstractions;
using AIPMS.Application.Features.Tasks.Abstractions;
using AIPMS.Application.Features.TaskComments.Abstractions;
using AIPMS.Application.Features.Teams.Abstractions;
using AIPMS.Infrastructure.Email;
using AIPMS.Infrastructure.Identity;
using AIPMS.Infrastructure.Identity.Configuration;
using AIPMS.Infrastructure.Persistence.Configuration;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Auditing;
using AIPMS.Infrastructure.Services.Projects;
using AIPMS.Infrastructure.Services.Teams;
using AIPMS.Infrastructure.Video;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

[assembly: InternalsVisibleTo("AIPMS.UnitTests")]
[assembly: InternalsVisibleTo("AIPMS.IntegrationTests")]

namespace AIPMS.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services)
    {
        services.AddScoped<AIPMS.Application.Features.StudentRosters.Abstractions.IStudentRosterService, Services.StudentRosters.StudentRosterService>();
        services.AddScoped<AIPMS.Application.Common.Security.IAcademicDirectoryScopeReader, Services.AcademicDirectoryScopeReader>();
        services.AddScoped<AIPMS.Application.Features.StudentRosters.Abstractions.IStudentAccountImportService, Services.StudentRosters.StudentAccountImportService>();
        services.AddScoped<AIPMS.Application.Features.StudentRosters.Abstractions.ITeamRosterExportService, Services.StudentRosters.TeamRosterExportService>();
        services.AddScoped<AIPMS.Application.Features.DepartmentStudents.Abstractions.IDepartmentStudentService, Services.DepartmentStudents.DepartmentStudentService>();
        services.AddOptions<AIPMS.Application.Features.Chat.ChatSettings>().BindConfiguration("Chat").ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<Chat.ChatAccessService>();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatAccessService>(sp => sp.GetRequiredService<Chat.ChatAccessService>());
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatService, Chat.ChatService>();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatOutbox, Chat.ChatOutboxQueue>();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatUploadCleanup, Chat.ChatUploadCleanup>();
        services.AddScoped<AIPMS.Application.Features.Chat.Abstractions.IChatNotificationPolicy, Chat.ChatNotificationPolicy>();
        services.AddSingleton<AIPMS.Application.Features.Chat.Abstractions.IChatWakeSignal, Chat.ChatWakeSignal>();
        services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(ExecutionConcurrencyBehavior<,>));
        services.AddScoped<IMeetingGovernanceService, MeetingGovernanceService>();
        services.AddScoped<IMeetingCollaborationService, MeetingCollaborationService>();
        services.AddScoped<AIPMS.Application.Features.Sprints.Abstractions.ISprintService, SprintService>();
        services.AddScoped<AiActorScope>();
        services.AddScoped<IScopedProgressAnalysisService, ScopedProgressAnalysisService>();
        services.AddScoped<AIPMS.Application.Features.Dashboards.Abstractions.IActorDashboardService, ActorDashboardService>();
        services.AddScoped<AIPMS.Application.Features.ActionAggregators.Abstractions.IActionAggregatorService, ActionAggregatorService>();
        services.AddScoped<AiEvidenceCapture>();
        services.AddScoped<AIPMS.Application.Features.AiAssistant.Abstractions.IAiContextRetriever, ScopedAiContextRetriever>();
        services.AddScoped<AIPMS.Application.Features.AiAssistant.Abstractions.IAiRunStore, AiRunStore>();
        services.AddScoped<AIPMS.Application.Features.AiAssistant.Abstractions.IAiAssistantService, RecordedAiAssistantService>();
        services.AddScoped<AIPMS.Application.Features.AcademicKnowledge.Abstractions.IAcademicKnowledgeService, AcademicKnowledgeService>();
        services.AddScoped<AIPMS.Application.Features.AiTelemetry.Abstractions.IAiTelemetryService, AiTelemetryService>();
        services.AddScoped<AIPMS.Application.Features.AcademicBlueprints.Abstractions.IAcademicBlueprintService, AcademicBlueprintService>();
        services.AddScoped<AIPMS.Application.Features.ProjectChecklists.Abstractions.IProjectChecklistService, ProjectChecklistService>();
        services.AddScoped<AIPMS.Application.Features.ProjectLabels.Abstractions.IProjectLabelService, ProjectLabelService>();
        services.AddScoped<AIPMS.Application.Features.ProjectHub.Abstractions.IProjectHubService, ProjectHubService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IDefenseSchedulerV4Service, DefenseSchedulerV4Service>();
        services.AddScoped<AIPMS.Application.Features.CampusMap.Abstractions.ICampusMapService, Services.CampusMap.CampusMapService>();
        services.AddScoped<AIPMS.Application.Features.DepartmentDocuments.Abstractions.IDepartmentDocumentService, DepartmentDocumentService>();
        services.AddScoped<AIPMS.Application.Features.Files.Abstractions.IOfficePreviewService, OfficePreviewService>();
        services.AddSingleton<AIPMS.Application.Features.Files.Abstractions.IOfficePdfConverter, Services.Files.GotenbergOfficePdfConverter>();
        services.AddSingleton<IFileSecurityScanner, Services.Files.BasicSignatureAndArchiveScanner>();
        services.AddSingleton<ISignedPreviewTokenService, Services.Files.SignedPreviewTokenService>();
        services.AddScoped<AIPMS.Application.Features.AcademicKnowledge.Abstractions.IWorkflowAssistanceService, WorkflowAssistanceService>();
        services.AddScoped<AIPMS.Application.Features.AcademicKnowledge.Abstractions.IDeliverableReviewService, DeliverableReviewService>();
        services.AddScoped<AIPMS.Application.Features.AcademicKnowledge.Abstractions.IAiSetupService, ProjectAiSetupService>();
        services.AddScoped<AIPMS.Application.Features.Academic.Abstractions.IPreSemesterSetupService, Services.Academic.PreSemesterRolloverService>();
        services.AddScoped<AIPMS.Application.Features.StudentQualifications.Abstractions.IStudentQualificationImportService, Services.StudentQualifications.StudentQualificationImportService>();
        services.AddScoped<AIPMS.Application.Features.Tasks.Abstractions.ITaskCriteriaService, TaskCriteriaService>();
        services.AddScoped<AIPMS.Application.Features.Topics.Abstractions.ITopicSimilarityReviewService,
            Services.Topics.TopicSimilarityReviewService>();
        services.AddOptions<GoogleAuthSettings>().Configure<IConfiguration>((settings, config) =>
            {
                settings.Enabled = bool.TryParse(config["GoogleAuth:Enabled"], out var enabled) && enabled;
                settings.ClientId = config["GoogleAuth:ClientId"] ?? "";
                settings.DriveClientId = config["GoogleDrive:ClientId"] ?? "";
                settings.AllowedOrigins = config.GetSection("GoogleAuth:AllowedOrigins").GetChildren()
                    .Select(x => x.Value ?? "").ToArray();
                settings.AllowedAuthorizedParties = config.GetSection("GoogleAuth:AllowedAuthorizedParties").GetChildren()
                    .Select(x => (x.Value ?? "").Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToArray();
            })
            .Validate(static settings => settings.IsValid(), "GoogleAuth requires a Web Client ID and explicit secure origins.")
            .ValidateOnStart();
        services.AddSingleton<IGoogleSigningKeys>(sp => new GoogleSigningKeys(
            new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) },
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IGoogleIdentityVerifier, GoogleIdentityVerifier>();
        services.AddScoped<IGoogleAuthService, GoogleAuthService>();
        services.AddOptions<DatabaseSettings>()
            .Configure<IConfiguration>(static (settings, configuration) =>
            {
                settings.DefaultConnection =
                    configuration.GetConnectionString("DefaultConnection") ?? string.Empty;
            })
            .Validate(
                static settings => !string.IsNullOrWhiteSpace(settings.DefaultConnection),
                "DefaultConnection is not configured.")
            .ValidateOnStart();

        services.AddOptions<JwtSettings>()
            .Configure<IConfiguration>(static (settings, configuration) =>
            {
                settings.Issuer = configuration["Jwt:Issuer"] ?? string.Empty;
                settings.Audience = configuration["Jwt:Audience"] ?? string.Empty;
                settings.SigningKey = configuration["Jwt:SigningKey"] ?? string.Empty;
                settings.AccessTokenMinutes = int.TryParse(
                    configuration["Jwt:AccessTokenMinutes"],
                    out var minutes)
                    ? minutes
                    : 60;
            })
            .Validate(static settings => !string.IsNullOrWhiteSpace(settings.Issuer),
                "Jwt:Issuer is not configured.")
            .Validate(static settings => !string.IsNullOrWhiteSpace(settings.Audience),
                "Jwt:Audience is not configured.")
            .Validate(static settings => settings.SigningKey.Length >= 32,
                "Jwt:SigningKey must contain at least 32 characters.")
            .Validate(
                static settings => !settings.SigningKey.StartsWith(
                    "REPLACE_",
                    StringComparison.OrdinalIgnoreCase),
                "Jwt:SigningKey cannot use the placeholder value.")
            .Validate(static settings => settings.AccessTokenMinutes is >= 5 and <= 1440,
                "Jwt:AccessTokenMinutes must be between 5 and 1440.")
            .ValidateOnStart();

        services.AddOptions<AccountSecuritySettings>()
            .Configure<IConfiguration>(static (settings, configuration) =>
            {
                settings.FailedLoginThreshold = int.TryParse(
                    configuration["AccountSecurity:FailedLoginThreshold"], out var threshold)
                    ? threshold : settings.FailedLoginThreshold;
                settings.LockoutMinutes = int.TryParse(
                    configuration["AccountSecurity:LockoutMinutes"], out var lockoutMinutes)
                    ? lockoutMinutes : settings.LockoutMinutes;
                settings.RefreshTokenDays = int.TryParse(
                    configuration["AccountSecurity:RefreshTokenDays"], out var refreshDays)
                    ? refreshDays : settings.RefreshTokenDays;
                settings.PasswordResetMinutes = int.TryParse(
                    configuration["AccountSecurity:PasswordResetMinutes"], out var resetMinutes)
                    ? resetMinutes : settings.PasswordResetMinutes;
            })
            .Validate(static settings => settings.FailedLoginThreshold is >= 3 and <= 20,
                "AccountSecurity:FailedLoginThreshold must be between 3 and 20.")
            .Validate(static settings => settings.LockoutMinutes is >= 1 and <= 1440,
                "AccountSecurity:LockoutMinutes must be between 1 and 1440.")
            .Validate(static settings => settings.RefreshTokenDays is >= 1 and <= 90,
                "AccountSecurity:RefreshTokenDays must be between 1 and 90.")
            .Validate(static settings => settings.PasswordResetMinutes is >= 5 and <= 1440,
                "AccountSecurity:PasswordResetMinutes must be between 5 and 1440.")
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<EmailSettings>, IntegrationConfigurationValidator>();
        services.AddSingleton<ISmtpTransport, SmtpTransport>();
        services.AddPasswordRecovery();
        services.AddOptions<EmailSettings>()
            .Configure<IConfiguration>(static (settings, configuration) =>
            {
                settings.Host = configuration["Email:Host"] ?? settings.Host;
                settings.Port = int.TryParse(configuration["Email:Port"], out var port)
                    ? port : settings.Port;
                settings.EnableSsl = bool.TryParse(
                    configuration["Email:EnableSsl"], out var enableSsl)
                    ? enableSsl : settings.EnableSsl;
                settings.SenderAddress = configuration["Email:SenderAddress"] ?? settings.SenderAddress;
                settings.SenderName = configuration["Email:SenderName"] ?? settings.SenderName;
                settings.Username = configuration["Email:Username"] ?? settings.Username;
                settings.Password = configuration["Email:Password"] ?? settings.Password;
                settings.TimeoutSeconds = int.TryParse(configuration["Email:TimeoutSeconds"], out var timeout)
                    ? timeout : settings.TimeoutSeconds;
                settings.PasswordResetUrl =
                    configuration["Email:PasswordResetUrl"] ?? settings.PasswordResetUrl;
                var configuredFrontend = configuration["Email:FrontendBaseUrl"];
                if (!string.IsNullOrWhiteSpace(configuredFrontend))
                {
                    settings.FrontendBaseUrl = configuredFrontend.Trim().TrimEnd('/');
                }
                else
                {
                    var corsOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
                    var httpsOrigin = corsOrigins
                        .Where(o => Uri.TryCreate(o, UriKind.Absolute, out var u)
                            && u.Scheme == Uri.UriSchemeHttps
                            && !u.IsLoopback)
                        .LastOrDefault();
                    if (!string.IsNullOrWhiteSpace(httpsOrigin))
                    {
                        settings.FrontendBaseUrl = httpsOrigin.Trim().TrimEnd('/');
                    }
                }
            })
            .Validate(static settings => settings.Port is >= 1 and <= 65535,
                "Email:Port must be a valid TCP port.")
            .Validate(static settings => settings.TimeoutSeconds is >= 1 and <= 300,
                "Email:TimeoutSeconds must be between 1 and 300.")
            .Validate(
                static settings => Uri.TryCreate(
                    settings.PasswordResetUrl,
                    UriKind.Absolute,
                    out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
                "Email:PasswordResetUrl must be an absolute HTTP or HTTPS URL.")
            .Validate(
                static settings => string.IsNullOrWhiteSpace(settings.FrontendBaseUrl)
                    || (Uri.TryCreate(settings.FrontendBaseUrl, UriKind.Absolute, out var fUri)
                        && (fUri.Scheme == Uri.UriSchemeHttp || fUri.Scheme == Uri.UriSchemeHttps)),
                "Email:FrontendBaseUrl must be an absolute HTTP or HTTPS URL.")
            .ValidateOnStart();

        services.AddDbContext<AipmsDbContext>((serviceProvider, options) =>
        {
            var settings = serviceProvider
                .GetRequiredService<IOptions<DatabaseSettings>>()
                .Value;

            options.UseSqlServer(settings.DefaultConnection);
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHashingService, PasswordHashingService>();
        services.AddSingleton<IAccessTokenService, JwtAccessTokenService>();
        services.AddSingleton<IOpaqueTokenService, OpaqueTokenService>();
        services.AddSingleton<IAccountSecurityPolicy>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<AccountSecuritySettings>>().Value);
        services.AddScoped<IAuthRepository, AuthRepository>();
        services.AddScoped<AIPMS.Application.Features.WorkflowContext.Abstractions.IWorkflowContextReader,
            Services.WorkflowContext.WorkflowContextReader>();
        services.AddScoped<IAccessTokenAccountValidator, AccessTokenAccountValidator>();
        services.AddScoped<IUserAccountRepository, AccountSecurityRepository>();
        services.AddScoped<IRolePermissionRepository, AccountSecurityRepository>();
        services.AddScoped<IAuditLogRepository, AccountSecurityRepository>();
        services.AddScoped<IProjectAccessService, ProjectAccessService>();
        services.AddScoped<AIPMS.Application.Features.Projects.Abstractions.IProjectGovernanceService,
            Services.Projects.ProjectGovernanceService>();
        services.AddScoped<AIPMS.Application.Features.Calendar.Abstractions.ICalendarService,
            Services.Projects.CalendarService>();
        services.AddScoped<IProjectExecutionGuard, ProjectExecutionGuard>();
        services.AddScoped<IExecutionWindowService, ExecutionWindowService>();
        services.AddScoped<IProjectActivationService, ProjectActivationService>();
        services.AddScoped<IAcademicStructureRepository, AcademicStructureRepository>();
        services.AddScoped<IAcademicProfileRepository, AcademicProfileRepository>();
        services.AddScoped<Application.Features.Supervisors.Abstractions.ISupervisorProfileRepository, SupervisorProfileRepository>();
        services.AddScoped<ISupervisorCandidateRepository, SupervisorCandidateRepository>();
        services.AddScoped<AIPMS.Application.Features.Supervisors.Abstractions.ISupervisorReplacementService,
            AIPMS.Infrastructure.Services.Projects.SupervisorReplacementService>();
        services.AddScoped<AIPMS.Application.Features.Supervisors.Abstractions.ISupervisorDirectAssignmentService,
            AIPMS.Infrastructure.Services.Projects.SupervisorDirectAssignmentService>();
        services.AddScoped<ISupervisorRequestRepository, SupervisorRequestRepository>();
        services.AddScoped<ISupervisorAssignmentRepository, SupervisorAssignmentRepository>();
        services.AddScoped<IDeliverableRepository, DeliverableRepository>();
        services.AddSingleton<ProjectFileUploadSessionStore>();
        services.AddSingleton<AIPMS.Application.Features.Files.Abstractions.IProjectFileUploadSessions>(sp => sp.GetRequiredService<ProjectFileUploadSessionStore>());
        services.AddScoped<ProjectFileUploadProcessor>();
        services.AddHostedService<ProjectFileUploadWorker>();
        services.AddScoped<IFinalSubmissionDraftRepository, FinalSubmissionDraftRepository>();
        services.AddScoped<IFinalSubmissionRepository, FinalSubmissionRepository>();
        services.AddSingleton<IFileStorage>(sp =>
            string.Equals(sp.GetRequiredService<IConfiguration>()["FileStorage:Provider"], "GoogleDrive", StringComparison.OrdinalIgnoreCase)
                ? new GoogleDriveFileStorage(sp.GetRequiredService<IConfiguration>())
                : new LocalFileStorage(sp.GetRequiredService<IConfiguration>()));
        services.AddScoped<AIPMS.Application.Features.AccountSecurity.Abstractions.IUserAvatarService,
            Services.AccountSecurity.UserAvatarService>();
        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<IProjectRequirementsService, ProjectRequirementsService>();
        services.AddScoped<Application.Features.Disciplines.Abstractions.IDisciplineService, DisciplineService>();
        services.AddScoped<ISemesterRepository, SemesterRepository>();
        services.AddScoped<IRubricRepository, RubricRepository>();
        services.AddScoped<Application.Features.Topics.Abstractions.ITopicRepository, TopicRepository>();
        services.AddScoped<Application.Features.Topics.Services.TopicWorkflow>();
        services.AddScoped<Application.Features.Topics.Abstractions.ITopicSelectionGuard, Application.Features.Topics.Services.TopicSelectionGuard>();
        services.AddScoped<IEvaluationDraftRepository, EvaluationDraftRepository>();
        services.AddScoped<AIPMS.Application.Features.Evaluations.Abstractions.IEvaluationAssignmentAccessService,
            Services.Projects.EvaluationAssignmentAccessService>();
        services.AddScoped<IEvaluationSchemeService, EvaluationSchemeService>();
        services.AddScoped<IIndividualProcessScoringService, IndividualProcessScoringService>();
        services.AddScoped<IResultHistoryService, ResultHistoryService>();
        services.AddScoped<ResultRevisionStore>();
        services.AddScoped<Application.Features.Appeals.Abstractions.IAppealService, ResultAppealService>();
        services.AddScoped<Application.Features.Results.Abstractions.IResultReconciliationExportService, Services.Projects.ResultReconciliationExportService>();
        services.AddScoped<IDepartmentDailyDigestService, DepartmentDailyDigestService>();
        services.AddScoped<INotificationEmailAdminService, NotificationEmailAdminService>();
        services.AddScoped<Application.Features.V52.Abstractions.IExternalResultSyncAdapter, Services.V52.FapResultSyncAdapter>();
        services.AddScoped<Application.Features.V52.Abstractions.IV52AcademicPortalService, Services.V52.V52AcademicPortalService>();
        services.AddScoped<Application.Features.V52.Abstractions.IV52StageReviewScheduleService, Services.V52.V52StageReviewScheduleService>();
        services.AddScoped<Application.Features.V52.Abstractions.IV52CouncilProposalService, Services.V52.V52CouncilProposalService>();
        services.AddScoped<Application.Features.V52.Abstractions.IEduNextReminderService, Services.V52.EduNextSubmissionReminderService>();
        services.AddScoped<Application.Features.WeeklyFocus.Abstractions.IWeeklyFocusService, Services.Projects.WeeklyFocusService>();
        services.AddScoped<Application.Features.Broadcasts.Abstractions.ISupervisorBroadcastService, Services.Projects.SupervisorBroadcastService>();
        services.AddScoped<Application.Features.Chat.Abstractions.IChatPromotionService, Chat.ChatPromotionService>();
        services.AddScoped<Application.Features.DocumentAnnotations.Abstractions.IDocumentAnnotationService, Services.Projects.DocumentAnnotationService>();
        services.AddSingleton<Services.Files.OfficePdfPrewarmWorker>();
        services.AddSingleton<Application.Features.Files.Abstractions.IOfficePdfPrewarmer>(sp => sp.GetRequiredService<Services.Files.OfficePdfPrewarmWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<Services.Files.OfficePdfPrewarmWorker>());
        services.AddTransient<MediatR.INotificationHandler<Application.Features.Tasks.Events.TaskStatusChangedNotification>, Chat.TaskStatusChangedChatSyncHandler>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<
            Application.Features.Chat.Abstractions.IChatRealtimeNotifier,
            Chat.NullChatRealtimeNotifier>(services);
        services.AddOptions<Application.Common.Options.ExecutionConcurrencySettings>().BindConfiguration(Application.Common.Options.ExecutionConcurrencySettings.SectionName);
        services.AddOptions<Application.Common.Options.DepartmentDigestSettings>().BindConfiguration(Application.Common.Options.DepartmentDigestSettings.SectionName);
        services.AddOptions<Application.Features.Appeals.AppealSettings>().BindConfiguration("Appeals");
        services.AddOptions<AIPMS.Application.Features.Evaluations.Models.RubricOptions>().BindConfiguration(AIPMS.Application.Features.Evaluations.Models.RubricOptions.SectionName);
        services.AddScoped<Application.Features.AcademicTracking.Abstractions.IAcademicTrackingService, AcademicTrackingService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IDefenseCatalogService, DefenseCatalogService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IAutoScheduleService, AutoScheduleService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IReviewGate3ScheduleService, ReviewGate3ScheduleService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IReviewGateOnlineScheduleService, ReviewGateOnlineScheduleService>();
        services.AddScoped<AIPMS.Application.Features.AcademicTracking.Abstractions.IDefenseChangeRequestService, DefenseChangeRequestService>();
        services.AddScoped<AIPMS.Application.Features.ReviewGates.Abstractions.IReviewGateService, ReviewGateService>();
        services.AddScoped<AIPMS.Application.Features.ReviewGates.Abstractions.IDualDeptSlaService, DualDeptSlaService>();
        services.AddScoped<AIPMS.Application.Features.Projects.Abstractions.IProjectHealthPulseCalculator, ProjectHealthPulseCalculator>();
        services.AddScoped<AIPMS.Application.Features.ReviewGates.Abstractions.IGateSessionScriptService, GateSessionScriptService>();
        services.AddScoped<Application.Features.WeeklyAssessments.Abstractions.IWeeklyAssessmentService, WeeklyAssessmentService>();
        services.AddScoped<Application.Features.WorkingAgreements.Abstractions.IWorkingAgreementService, WorkingAgreementService>();
        services.AddOptions<Application.Features.WorkingAgreements.WorkingAgreementSettings>().BindConfiguration("WorkingAgreement");
        services.AddOptions<Application.Features.WeeklyAssessments.WeeklyAssessmentSettings>().BindConfiguration("WeeklyAssessment")
            .Validate(s => { if (string.IsNullOrWhiteSpace(s.TimeZoneId)) return false; try { _ = TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId); return true; } catch (TimeZoneNotFoundException) { return false; } catch (InvalidTimeZoneException) { return false; } },
                "WeeklyAssessment:TimeZoneId must name an installed time zone.").ValidateOnStart();
        services.AddScoped<ColdSubmissionService>();
        services.AddScoped<AIPMS.Application.Features.Cold.Abstractions.IColdSubmissionService>(p => p.GetRequiredService<ColdSubmissionService>());
        services.AddScoped<AIPMS.Application.Features.Evaluations.Abstractions.IRubricWorkbookService, RubricWorkbookService>();
        services.AddScoped<Application.Features.Semesters.Abstractions.IPeriodPolicyService, PeriodPolicyService>();
        services.AddScoped<AIPMS.Application.Features.Semesters.Abstractions.IPeriodCalendarService, PeriodCalendarService>();
        services.AddScoped<AIPMS.Application.Features.Semesters.Abstractions.IWorkingDayCalculator, WorkingDayCalculator>();
        services.AddScoped<IProjectResultRepository, ProjectResultRepository>();
        services.AddScoped<IMilestoneRepository, MilestoneRepository>();
        services.AddScoped<IMilestoneTemplateRepository, MilestoneTemplateRepository>();
        services.AddScoped<ITaskCommentRepository, TaskCommentRepository>();
        services.AddScoped<INotificationInboxRepository, NotificationInboxRepository>();
        services.AddScoped<IWorkflowNotificationWriter, WorkflowNotificationWriter>();
        services.AddScoped<IScheduledNotificationService, ScheduledNotificationService>();
        services.AddScoped<IMeetingReminderService, MeetingReminderService>();
        services.AddScoped<AIPMS.Application.Features.Projects.Abstractions.IRiskAlertService, Persistence.Repositories.RiskAlertService>();
        services.AddScoped<INotificationEmailQueue, NotificationEmailQueue>();
        services.AddSingleton<INotificationEmailSender, SmtpNotificationEmailSender>();
        services.AddScoped<IContributionRepository, ContributionRepository>();
        services.AddSingleton<AIPMS.Application.Features.Contributions.Abstractions.IContributionWorkbookExporter, ContributionWorkbookExporter>();
        services.AddScoped<Application.Features.Dashboards.Abstractions.IDashboardRepository, DashboardRepository>();
        services.AddScoped<ITaskRepository, TaskRepository>();
        services.AddScoped<AIPMS.Application.Features.Tasks.Abstractions.ITaskDependencyImpactService, TaskDependencyImpactService>();
        services.AddScoped<AIPMS.Application.Features.Tasks.Abstractions.ITaskBoardSummaryReader, TaskBoardSummaryReader>();
        services.AddScoped<AIPMS.Application.Features.ExecutionCapabilities.Abstractions.IExecutionCapabilityService,
            Services.ExecutionCapabilities.ExecutionCapabilityService>();
        services.AddScoped<AIPMS.Application.Features.ExecutionCapabilities.Abstractions.IProjectCapabilityService,
            Services.ExecutionCapabilities.ProjectCapabilityService>();
        services.AddScoped<IProgressReportRepository, ProgressReportRepository>();
        services.AddScoped<IProgressReportEvidenceService, Services.Projects.ProgressReportEvidenceService>();
        services.AddScoped<IReportingCycleRepository, ReportingCycleRepository>();
        services.AddScoped<IBulkReportingCycleService, BulkReportingCycleService>();
        services.AddScoped<IProjectScopeResolver, ProjectScopeResolver>();
        services.AddScoped<AIPMS.Application.Features.ActionItems.Abstractions.IProjectActionItemRepository, ProjectActionItemRepository>();
        services.AddScoped<IMeetingRepository, MeetingRepository>();
        services.AddScoped<IMeetingVideoMetadataRepository, MeetingVideoMetadataRepository>();
        services.AddScoped<AIPMS.Application.Features.Meetings.Abstractions.IMeetingVideoService, MeetingVideoService>();
        services.AddScoped<AIPMS.Application.Features.Meetings.Abstractions.IMeetingVideoAiService, MeetingVideoAiService>();
        services.AddScoped<AIPMS.Application.Features.AiSuite.Abstractions.IAiSuiteService, Services.AiSuite.AiSuiteService>();
        services.AddScoped<AIPMS.Application.Features.Meetings.Abstractions.IVideoProviderEventService, VideoProviderEventService>();
        services.AddScoped<AIPMS.Application.Features.Meetings.Abstractions.IVideoCleanupScheduler, VideoCleanupScheduler>();
        services.AddScoped<IProjectProgressDataReader, ProjectProgressDataReader>();
        services.AddScoped<Application.Features.Teams.Abstractions.ITeamRepository, TeamRepository>();
        services.AddScoped<Application.Features.Teams.Abstractions.ITeamEligibilityRepository, Persistence.Repositories.TeamEligibilityRepository>();
        services.AddScoped<Application.Features.Teams.Abstractions.ITeamEligibilityAccessService, Services.Teams.TeamEligibilityAccessService>();
        services.AddScoped<ITeamLeaderChangeRequestRepository, TeamLeaderChangeRequestRepository>();
        services.AddScoped<AIPMS.Application.Features.StudentQualifications.Abstractions.IStudentQualificationRepository, StudentQualificationRepository>();
        services.AddScoped<ITeamInvitationCandidateReader, TeamInvitationCandidateReader>();
        services.AddScoped<Application.Features.Teams.Abstractions.ITeamFormationPolicyProvider, DatabaseTeamFormationPolicyProvider>();
        services.AddScoped<IAuditTrail, DatabaseAuditTrail>();
        services.AddScoped<IPasswordResetNotifier, SmtpPasswordResetNotifier>();
        services.AddScoped<VideoCleanupProcessor>();
        services.AddVideoMeetings();

        services.AddScoped<Application.Features.Supervisors.Services.SupervisorCandidatePolicy>();
        services.AddScoped<Application.Features.Supervisors.Abstractions.ISupervisorRecommendationService, SupervisorRecommendationService>();
        services.AddOptions<Application.Features.Supervisors.DTOs.SupervisorRecommendationSettings>().BindConfiguration("SupervisorRecommendations");
        services.AddScoped<Application.Features.PeerEvaluations.Abstractions.IPeerEvaluationService, PeerEvaluationService>();
        services.AddOptions<Application.Features.PeerEvaluations.PeerEvaluationSettings>().BindConfiguration("PeerEvaluation");
        services.AddScoped<AIPMS.Application.Features.Notifications.Abstractions.IUserDeviceTokenService, Services.Notifications.UserDeviceTokenService>();
        services.AddSingleton<AIPMS.Application.Features.Notifications.Abstractions.IPushNotificationSender, Services.Notifications.NoOpPushNotificationSender>();
        return services;
    }
}

