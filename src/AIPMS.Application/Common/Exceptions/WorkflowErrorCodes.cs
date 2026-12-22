namespace AIPMS.Application.Common.Exceptions;

public static class WorkflowErrorCodes
{
    public const string FinalPackageRequired = "FINAL_PACKAGE_REQUIRED";
    public const string EvaluationWindowClosed = "EVALUATION_WINDOW_CLOSED";
    public const string PublishedRubricRequired = "PUBLISHED_RUBRIC_REQUIRED";
    public const string EvaluatorIneligible = "EVALUATOR_INELIGIBLE";
    public const string SupervisorRequired = "SUPERVISOR_REQUIRED";
    public const string StaleConcurrencyToken = "STALE_CONCURRENCY_TOKEN";
    public const string FinalizedAssignment = "FINALIZED_ASSIGNMENT";
    public const string ArchiveNotAllowed = "ARCHIVE_NOT_ALLOWED";
    public const string TaskDependencyBlocked = "TASK_DEPENDENCY_BLOCKED";
    public const string TaskAssigneesLocked = "TASK_ASSIGNEES_LOCKED";
    public const string TaskReopenReasonRequired = "TASK_REOPEN_REASON_REQUIRED";
    public const string TaskDependencyImpactPending = "TASK_DEPENDENCY_IMPACT_PENDING";
    public const string TaskApprovalManagerRequired = "TASK_APPROVAL_MANAGER_REQUIRED";
    public const string TaskCriteriaIncomplete = "TASK_CRITERIA_INCOMPLETE";
    public const string LeaderReplacementRequired = "LEADER_REPLACEMENT_REQUIRED";
    public const string ResultAlreadyExists = "RESULT_ALREADY_EXISTS";

    // Deliverables
    public const string ExecutionWindowRequired = "EXECUTION_WINDOW_REQUIRED";
    public const string ProjectNotActive = "PROJECT_NOT_ACTIVE";
    public const string DeliverableLocked = "DELIVERABLE_LOCKED";
    public const string DeliverableDeadlinePassed = "DELIVERABLE_DEADLINE_PASSED";
    public const string StaleLatestVersion = "STALE_LATEST_VERSION";
    public const string NotLatestPendingVersion = "NOT_LATEST_PENDING_VERSION";
    public const string MilestoneNotInProject = "MILESTONE_NOT_IN_PROJECT";
    public const string DeliverableHasSubmittedHistory = "DELIVERABLE_HAS_SUBMITTED_HISTORY";

    // Milestones, Tasks & Execution Window
    public const string TaskOutsideMilestone = "TASK_OUTSIDE_MILESTONE";
    public const string TaskOutsideExecutionWindow = "TASK_OUTSIDE_EXECUTION_WINDOW";
    public const string MilestoneOutsideExecutionWindow = "MILESTONE_OUTSIDE_EXECUTION_WINDOW";
    public const string ParentDateConflict = "PARENT_DATE_CONFLICT";
    public const string MilestoneDependencyCycle = "MILESTONE_DEPENDENCY_CYCLE";
    public const string MilestoneDependencyOrderViolation = "MILESTONE_DEPENDENCY_ORDER_VIOLATION";
    public const string MilestoneDependencyNotSelf = "MILESTONE_DEPENDENCY_NOT_SELF";
    public const string MilestoneDependencySameProject = "MILESTONE_DEPENDENCY_SAME_PROJECT";
    public const string ReportDeadlineInvalid = "REPORT_DEADLINE_INVALID";

    // Progress Reports
    public const string ReportAlreadyExistsForCycle = "REPORT_ALREADY_EXISTS_FOR_CYCLE";
    public const string ReportAlreadyExistsForPeriod = "REPORT_ALREADY_EXISTS_FOR_PERIOD";
    public const string ReportNotEditable = "REPORT_NOT_EDITABLE";
    public const string ReportAlreadySubmitted = "REPORT_ALREADY_SUBMITTED";
    public const string ReportCycleRequired = "REPORT_CYCLE_REQUIRED";
    public const string ReportDeadlinePassed = "REPORT_DEADLINE_PASSED";
    public const string ReportFeedbackOnDraftNotAllowed = "REPORT_FEEDBACK_ON_DRAFT_NOT_ALLOWED";

    // Core V4.0 Security, Governance & Evaluation Invariants
    public const string EvaluatorRoleConflict = "EVALUATOR_ROLE_CONFLICT";
    public const string SupervisorRoleConflict = "SUPERVISOR_ROLE_CONFLICT";
    public const string MemberMajorNotAllowed = "MEMBER_MAJOR_NOT_ALLOWED";
    public const string ProjectModeNotAllowedByPeriod = "PROJECT_MODE_NOT_ALLOWED_BY_PERIOD";
    public const string StudentAlreadyInTeam = "STUDENT_ALREADY_IN_TEAM";
    public const string InvalidAcademicScope = "INVALID_ACADEMIC_SCOPE";
    public const string AssignmentRevoked = "ASSIGNMENT_REVOKED";
    public const string ScopeAccessDenied = "SCOPE_ACCESS_DENIED";
    public const string RegistrationWindowClosed = "REGISTRATION_WINDOW_CLOSED";
    public const string IncompleteScores = "INCOMPLETE_SCORES";
    public const string RestrictedDelete = "RESTRICTED_DELETE";
    public const string Gate3NotPassed = "GATE_3_NOT_PASSED";
    public const string BlueprintNotPublished = "BLUEPRINT_NOT_PUBLISHED";
    public const string PeriodCalendarNotConfigured = "PERIOD_CALENDAR_NOT_CONFIGURED";
    public const string ImmutableVersion = "IMMUTABLE_VERSION";
    public const string TemplateInUse = "TEMPLATE_IN_USE";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string StaleEvidenceVersion = "STALE_EVIDENCE_VERSION";
    public const string IntegrationDeliverableRequired = "INTEGRATION_DELIVERABLE_REQUIRED";
    public const string AttributionLimitsRequired = "ATTRIBUTION_LIMITS_REQUIRED";
    public const string StaleReviewRound = "STALE_REVIEW_ROUND";
    public const string EvidenceRequired = "EVIDENCE_REQUIRED";
    public const string CircularDependency = "CIRCULAR_DEPENDENCY";
    public const string InvalidInitialStatus = "INVALID_INITIAL_STATUS";
    public const string ReportLocked = "REPORT_LOCKED";
    public const string AcademicProfileLocked = "ACADEMIC_PROFILE_LOCKED";
    public const string InvalidSpecializationForScope = "INVALID_SPECIALIZATION_FOR_SCOPE";
    public const string SelfEvaluationForbidden = "SELF_EVALUATION_FORBIDDEN";
    public const string InvalidCategoryForMajor = "INVALID_CATEGORY_FOR_MAJOR";
    public const string UnresolvedCriticalComments = "UNRESOLVED_CRITICAL_COMMENTS";
    public const string ColdWindowNotCompleted = "COLD_WINDOW_NOT_COMPLETED";
    public const string CouncilQuorumUnmet = "COUNCIL_QUORUM_UNMET";
    public const string ScheduleConflict = "SCHEDULE_CONFLICT";
    public const string RateLimited = "RATE_LIMITED";
    public const string FileQuarantined = "FILE_QUARANTINED";
    public const string AiFeatureDisabled = "AI_FEATURE_DISABLED";
    public const string AiDailyQuotaExceeded = "AI_DAILY_QUOTA_EXCEEDED";
    public const string RbacPermissionMatrixReadOnly = "RBAC_PERMISSION_MATRIX_READ_ONLY";
    public const string RoleCombinationConflict = "ROLE_COMBINATION_CONFLICT";
    public const string AdminNotAcademicAuthority = "ADMIN_NOT_ACADEMIC_AUTHORITY";
    public const string ActiveObligationsAcknowledgementRequired = "ACTIVE_OBLIGATIONS_ACKNOWLEDGEMENT_REQUIRED";
    public const string StudentIdentityLocked = "STUDENT_IDENTITY_LOCKED";
    public const string StudentInActiveProject = "STUDENT_IN_ACTIVE_PROJECT";
    public const string InvalidQualificationType = "INVALID_QUALIFICATION_TYPE";
    public const string QualificationAlreadyVerified = "QUALIFICATION_ALREADY_VERIFIED";
    public const string StudentOutsideDepartment = "STUDENT_OUTSIDE_DEPARTMENT";
    public const string PeriodShrinkConflictsWithUsage = "PERIOD_SHRINK_CONFLICTS_WITH_USAGE";
    public const string ApprovalReferenceRequired = "APPROVAL_REFERENCE_REQUIRED";
    public const string OfficialRosterReferenceRequired = "OFFICIAL_ROSTER_REFERENCE_REQUIRED";
    public const string GateRequirementsRequired = "GATE_REQUIREMENTS_REQUIRED";
    public const string TeamManualLockDisabled = "TEAM_MANUAL_LOCK_DISABLED";
    public const string TeamHasActiveProject = "TEAM_HAS_ACTIVE_PROJECT";
    public const string PrimarySupervisorReplaceRequired = "PRIMARY_SUPERVISOR_REPLACE_REQUIRED";
    public const string SupervisorCapacityFull = "SUPERVISOR_CAPACITY_FULL";
    public const string MaxPendingSupervisorRequestsReached = "MAX_PENDING_SUPERVISOR_REQUESTS_REACHED";
    public const string TrackModeMismatch = "TRACK_MODE_MISMATCH";
    public const string TopicCapacityFull = "TOPIC_CAPACITY_FULL";
    public const string PublishedTopicTitleLocked = "PUBLISHED_TOPIC_TITLE_LOCKED";
    public const string OverrideReasonTooShort = "OVERRIDE_REASON_TOO_SHORT";
    public const string LeadOverrideSlaNotElapsed = "LEAD_OVERRIDE_SLA_NOT_ELAPSED";
    public const string SupervisionIncomplete = "SUPERVISION_INCOMPLETE";
    public const string ReasonRequired = "REASON_REQUIRED";
    public const string ActionItemTerminalLocked = "ACTION_ITEM_TERMINAL_LOCKED";
    public const string MeetingNotesLocked = "MEETING_NOTES_LOCKED";
    public const string GateMajorReviewerLimit = "GATE_MAJOR_REVIEWER_LIMIT";
    public const string GateReviewPanelRequired = "GATE_REVIEW_PANEL_REQUIRED";
    public const string UseOverrideOrRoundDecision = "USE_OVERRIDE_OR_ROUND_DECISION";
    public const string GateImmutableLocked = "GATE_IMMUTABLE_LOCKED";
    public const string GateAlreadySubmitted = "GATE_ALREADY_SUBMITTED";
    public const string GateNotInReview = "GATE_NOT_IN_REVIEW";
    public const string GateNotPassed = "GATE_NOT_PASSED";
    public const string GateDeadlineChangeClosed = "GATE_DEADLINE_CHANGE_CLOSED";
    public const string DuplicatePendingDeadlineRequest = "DUPLICATE_PENDING_DEADLINE_REQUEST";
    public const string GateWindowClosed = "GATE_WINDOW_CLOSED";
    public const string IndividualProcessManagedBySupervisor = "INDIVIDUAL_PROCESS_MANAGED_BY_SUPERVISOR";
    public const string PrimarySupervisorRequired = "PRIMARY_SUPERVISOR_REQUIRED";
    public const string LegacyOneStepFinalLockDisabled = "LEGACY_ONE_STEP_FINAL_LOCK_DISABLED";
    public const string FinalLockPending = "FINAL_LOCK_PENDING";
    public const string EvaluationAlreadyStarted = "EVALUATION_ALREADY_STARTED";
    public const string ColdPackageRequired = "COLD_PACKAGE_REQUIRED";
    public const string ColdPackageIncomplete = "COLD_PACKAGE_INCOMPLETE";
    public const string DefenseCommitteeRequired = "DEFENSE_COMMITTEE_REQUIRED";
    public const string DefenseRoomSchedulingDisabled = "DEFENSE_ROOM_SCHEDULING_DISABLED";
    public const string DefenseNonWorkingDay = "DEFENSE_NON_WORKING_DAY";
    public const string DefenseRoomCapacity = "DEFENSE_ROOM_CAPACITY";
    public const string DefenseAlreadyScheduled = "DEFENSE_ALREADY_SCHEDULED";
    public const string ChangeRequestWindowExpired = "CHANGE_REQUEST_WINDOW_EXPIRED";
    public const string AppealProcess20NoExternalReviewer = "APPEAL_PROCESS_20_NO_EXTERNAL_REVIEWER";
    public const string DefenseAbsenceNotFound = "DEFENSE_ABSENCE_NOT_FOUND";
    public const string ProjectArchived = "PROJECT_ARCHIVED";
    public const string FeatureDisabled = "FEATURE_DISABLED";
    public const string InterdisciplinaryDefenseCommonBelowFloor = "INTERDISCIPLINARY_DEFENSE_COMMON_BELOW_FLOOR";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string InternalServerError = "INTERNAL_SERVER_ERROR";

    // AI-PMS V5.2 Business Core & Champion Box Voting
    public const string FeatureDecommissionedV5 = "FEATURE_DECOMMISSIONED_V5";
    public const string MajorQuotaFull = "MAJOR_QUOTA_FULL";
    public const string MajorNotInTeamScope = "MAJOR_NOT_IN_TEAM_SCOPE";
    public const string StageAlreadyPassed = "STAGE_ALREADY_PASSED";
    public const string PeerVotingRequired = "PEER_VOTING_REQUIRED";
    public const string MentorMktReviewRequired = "MENTOR_MKT_REVIEW_REQUIRED";
    public const string DefenseNotEligible = "DEFENSE_NOT_ELIGIBLE";
    public const string BoxVotingSumInvalid = "BOX_VOTING_SUM_INVALID";
    public const string LowRatingCommentRequired = "LOW_RATING_COMMENT_REQUIRED";

    // AI-PMS V5.3 Seamless Execution (4 Pillars)
    public const string BroadcastProjectOutOfScope = "BROADCAST_PROJECT_OUT_OF_SCOPE";
    public const string AnnotationAlreadyPublished = "ANNOTATION_ALREADY_PUBLISHED";
    public const string ChatMessageNotPromotable = "CHAT_MESSAGE_NOT_PROMOTABLE";
    public const string WeeklyFocusLimitExceeded = "WEEKLY_FOCUS_LIMIT_EXCEEDED";
    public const string StreamPdfUnsupported = "STREAM_PDF_UNSUPPORTED";

    // AI-PMS V5.2 Extended Defense Council Proposals (V5-T12)
    public const string CouncilPlanLocked = "COUNCIL_PLAN_LOCKED";
    public const string CouncilExportBlocked = "COUNCIL_EXPORT_BLOCKED";
    public const string CouncilStructureInvalid = "COUNCIL_STRUCTURE_INVALID";
    public const string CouncilRoomInvalid = "COUNCIL_ROOM_INVALID";
    public const string CouncilTimeWindowInvalid = "COUNCIL_TIME_WINDOW_INVALID";
    public const string SecondDefenseRecordIncomplete = "SECOND_DEFENSE_RECORD_INCOMPLETE";
    public const string PreviewExpiredOrStale = "PREVIEW_EXPIRED_OR_STALE";
    public const string EmptyCouncilNotAllowed = "EMPTY_COUNCIL_NOT_ALLOWED";
}
