using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIPMS.Application.Features.AcademicKnowledge;
using AIPMS.Application.Features.ProjectLabels;
using AIPMS.Infrastructure.Services.Projects;

namespace AIPMS.Infrastructure.Services;

internal sealed record SetupMemberInfo(long UserId, string FullName, string? MajorCode, string? MajorName, bool IsLeader);

/// <summary>
/// Shared 5-axis taxonomy normalizer, validator, and assistant-pipeline enrichment helper
/// for AI-generated TASK, WORK_PLAN, and PROJECT_SETUP drafts.
/// </summary>
internal static class AssistantTaskTaxonomyHelper
{
    private static readonly Regex LabelSlugRegex = new("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> CanonicalCategories =
        TaskTaxonomyCatalog.ItCategories
            .Concat(TaskTaxonomyCatalog.MktCategories)
            .Concat(TaskTaxonomyCatalog.IntegrationCategories)
            .ToDictionary(c => c, c => c, StringComparer.OrdinalIgnoreCase);

    internal static readonly int[] ValidStoryPoints = [1, 2, 3, 5, 8, 13];

    public static string? NormalizeCategory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = Regex.Replace(raw.Trim(), @"\s+", " ");
        return CanonicalCategories.TryGetValue(trimmed, out var canonical) ? canonical : null;
    }

    public static string? NormalizeSubStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var normalized = Regex.Replace(raw.Trim(), @"[\s\-]+", "_").ToUpperInvariant();
        if (TaskTaxonomyCatalog.ItSubStatuses.Contains(normalized)
            || TaskTaxonomyCatalog.MktSubStatuses.Contains(normalized))
            return normalized;
        return null;
    }

    public static string? NormalizeHandoffFlag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var normalized = Regex.Replace(raw.Trim(), @"[\s\-]+", "_").ToUpperInvariant();
        return TaskTaxonomyCatalog.HandoffFlags.Contains(normalized) ? normalized : null;
    }

    public static IReadOnlyList<string>? NormalizeLabels(IEnumerable<string>? raw)
    {
        if (raw is null) return null;
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var slug = Regex.Replace(item.Trim().ToLowerInvariant(), @"[\s_]+", "-");
            if (LabelSlugRegex.IsMatch(slug) && seen.Add(slug))
            {
                list.Add(slug);
                if (list.Count >= 10) break;
            }
        }
        return list.Count > 0 ? list : null;
    }

    public static int? NormalizeStoryPoints(int? raw) =>
        raw.HasValue && raw.Value is 1 or 2 or 3 or 5 or 8 or 13 ? raw.Value : null;

    public static int? ParseStoryPoints(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num))
            return NormalizeStoryPoints(num);
        if (el.ValueKind == JsonValueKind.String
            && int.TryParse(el.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return NormalizeStoryPoints(parsed);
        return null;
    }

    public static bool IsCategoryCompatibleWithMajor(
        string? category,
        string? primaryMajorCode,
        string? primaryMajorName,
        IReadOnlyList<(string Code, string Name)>? projectMajors = null)
    {
        if (string.IsNullOrWhiteSpace(category)) return true;
        var discipline = TaskTaxonomyCatalog.ResolveCategoryDiscipline(category);
        if (discipline == "UNKNOWN") return false;
        if (discipline is not ("IT" or "MKT")) return true;

        if (!string.IsNullOrWhiteSpace(primaryMajorCode) || !string.IsNullOrWhiteSpace(primaryMajorName))
        {
            var isMktMajor = DisciplineScopeResolver.MatchesDiscipline("MKT", primaryMajorCode, primaryMajorName);
            var isItMajor = DisciplineScopeResolver.MatchesDiscipline("IT", primaryMajorCode, primaryMajorName);
            if ((discipline == "MKT" && isItMajor) || (discipline == "IT" && isMktMajor))
                return false;
            return true;
        }

        if (projectMajors is { Count: > 0 })
        {
            var infos = projectMajors.Select(m => ((string?)m.Code, (string?)m.Name)).ToList();
            var hasMatch = DisciplineScopeResolver.MatchesAnyDiscipline(discipline, infos);
            var opposite = discipline == "IT" ? "MKT" : "IT";
            var hasOpposite = DisciplineScopeResolver.MatchesAnyDiscipline(opposite, infos);
            if (!hasMatch && hasOpposite) return false;
        }
        return true;
    }

    public static object BuildPromptTaxonomyCatalog(IReadOnlyList<string> availableLabels, bool isInterdisciplinary) =>
        new
        {
            itCategories = TaskTaxonomyCatalog.ItCategories.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            mktCategories = TaskTaxonomyCatalog.MktCategories.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            integrationCategories = TaskTaxonomyCatalog.IntegrationCategories.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            itSubStatuses = TaskTaxonomyCatalog.ItSubStatuses.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            mktSubStatuses = TaskTaxonomyCatalog.MktSubStatuses.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            handoffFlags = TaskTaxonomyCatalog.HandoffFlags.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            availableLabels,
            validStoryPoints = ValidStoryPoints,
            isInterdisciplinary
        };

    /// <summary>
    /// Enriches a TASK draft produced in the live assistant pipeline (or local fallback),
    /// recovering flattened fields, extracting explicit Vietnamese/English taxonomy requests
    /// from the user query, and deterministically inferring missing 5-axis taxonomy & labels
    /// while respecting major-category compatibility.
    /// </summary>
    public static AssistantDraftDto EnrichTaskDraftForAssistant(
        AssistantDraftDto draft,
        JsonElement? rawDraftElement,
        string? userQuery,
        IReadOnlyList<string> availableLabels,
        IReadOnlyList<(string Code, string Name)> projectMajors,
        bool isInterdisciplinary)
    {
        var task = draft.Task;
        if (task is null && rawDraftElement.HasValue && rawDraftElement.Value.ValueKind == JsonValueKind.Object)
        {
            task = AssistantActionDraftParser.ParseTaskObject(rawDraftElement.Value);
        }
        task ??= new AssistantTaskDraftDto(null, null, null, Array.Empty<string>(), null);

        var enriched = EnrichTaskFields(
            title: draft.Title,
            description: draft.Description,
            priority: task.Priority,
            primaryMajorName: task.PrimaryMajorName,
            supportingMajorNames: task.SupportingMajorNames,
            taskCategory: task.TaskCategory,
            disciplineSubStatus: task.DisciplineSubStatus,
            handoffFlag: task.HandoffFlag,
            labels: task.Labels,
            storyPoints: task.StoryPoints,
            userQuery: userQuery,
            availableLabels: availableLabels,
            projectMajors: projectMajors,
            isInterdisciplinary: isInterdisciplinary);

        return draft with
        {
            Task = task with
            {
                PrimaryMajorName = enriched.PrimaryMajorName,
                SupportingMajorNames = enriched.SupportingMajorNames,
                TaskCategory = enriched.TaskCategory,
                DisciplineSubStatus = enriched.DisciplineSubStatus,
                HandoffFlag = enriched.HandoffFlag,
                Labels = enriched.Labels,
                StoryPoints = enriched.StoryPoints
            }
        };
    }

    public static AssistantProjectSetupPlanDto EnrichSetupPlanForAssistant(
        AssistantProjectSetupPlanDto plan,
        string? userQuery,
        IReadOnlyList<string> availableLabels,
        IReadOnlyList<(string Code, string Name)> projectMajors,
        bool isInterdisciplinary,
        IReadOnlyList<SetupMemberInfo>? projectMembers = null)
    {
        var taxonomyEnriched = plan.Tasks.Select(t =>
        {
            var enriched = EnrichTaskFields(
                title: t.Title,
                description: t.Description ?? "",
                priority: t.Priority,
                primaryMajorName: t.PrimaryMajorName,
                supportingMajorNames: t.SupportingMajorNames,
                taskCategory: t.TaskCategory,
                disciplineSubStatus: t.DisciplineSubStatus,
                handoffFlag: t.HandoffFlag,
                labels: t.Labels,
                storyPoints: t.StoryPoints,
                userQuery: null,
                availableLabels: availableLabels,
                projectMajors: projectMajors,
                isInterdisciplinary: isInterdisciplinary);

            return t with
            {
                PrimaryMajorName = enriched.PrimaryMajorName,
                SupportingMajorNames = enriched.SupportingMajorNames,
                TaskCategory = enriched.TaskCategory,
                DisciplineSubStatus = enriched.DisciplineSubStatus,
                HandoffFlag = enriched.HandoffFlag,
                Labels = enriched.Labels,
                StoryPoints = enriched.StoryPoints
            };
        }).ToArray();

        if (projectMembers is not { Count: > 0 })
        {
            return plan with { Tasks = taxonomyEnriched };
        }

        var memberById = projectMembers.ToDictionary(m => m.UserId);
        var loadByUserId = projectMembers.ToDictionary(m => m.UserId, _ => 0);
        var orderByUserId = projectMembers
            .Select((m, idx) => (m.UserId, idx))
            .ToDictionary(x => x.UserId, x => x.idx);

        // Pass 1: Resolve valid AI-proposed assignees strictly within each task's required major scope and tally initial load.
        var taskPrimaryPools = new IReadOnlyList<SetupMemberInfo>[taxonomyEnriched.Length];
        var taskSupportingPools = new List<IReadOnlyList<SetupMemberInfo>>[taxonomyEnriched.Length];
        var resolvedPerTask = new List<SetupMemberInfo>[taxonomyEnriched.Length];

        for (var i = 0; i < taxonomyEnriched.Length; i++)
        {
            var t = taxonomyEnriched[i];
            var primaryPool = FilterMembersByMajor(projectMembers, t.PrimaryMajorName, projectMajors);
            var supportingMajorNames = (t.SupportingMajorNames ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s)
                    && (string.IsNullOrWhiteSpace(t.PrimaryMajorName)
                        || !string.Equals(NormalizeKey(s), NormalizeKey(t.PrimaryMajorName), StringComparison.Ordinal)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var supportingPools = supportingMajorNames
                .Select(sm => FilterMembersByMajor(projectMembers, sm, projectMajors))
                .Where(pool => pool.Count > 0)
                .ToList();

            taskPrimaryPools[i] = primaryPool;
            taskSupportingPools[i] = supportingPools;

            // Collect raw AI-proposed valid active members
            var rawProposed = new List<SetupMemberInfo>();
            var rawSeen = new HashSet<long>();
            if (t.AssigneeUserIds is { Count: > 0 })
            {
                foreach (var uid in t.AssigneeUserIds)
                {
                    if (memberById.TryGetValue(uid, out var member) && rawSeen.Add(member.UserId))
                        rawProposed.Add(member);
                }
            }
            if (rawProposed.Count == 0 && t.AssigneeNames is { Count: > 0 })
            {
                foreach (var rawName in t.AssigneeNames)
                {
                    var matched = MatchMemberByName(projectMembers, rawName);
                    if (matched is not null && rawSeen.Add(matched.UserId))
                        rawProposed.Add(matched);
                }
            }

            var resolved = new List<SetupMemberInfo>();
            var chosenIds = new HashSet<long>();

            if (supportingPools.Count > 0)
            {
                // Dual/multi-major task: keep at most 1 valid proposed member from primaryMajor and 1 from each supportingMajor.
                if (primaryPool.Count > 0)
                {
                    var primaryIds = primaryPool.Select(m => m.UserId).ToHashSet();
                    var matchedPrimary = rawProposed.FirstOrDefault(m => primaryIds.Contains(m.UserId));
                    if (matchedPrimary is not null && chosenIds.Add(matchedPrimary.UserId))
                    {
                        resolved.Add(matchedPrimary);
                        loadByUserId[matchedPrimary.UserId]++;
                    }
                }
                foreach (var suppPool in supportingPools)
                {
                    var suppIds = suppPool.Select(m => m.UserId).ToHashSet();
                    var matchedSupp = rawProposed.FirstOrDefault(m => suppIds.Contains(m.UserId) && !chosenIds.Contains(m.UserId));
                    if (matchedSupp is not null && chosenIds.Add(matchedSupp.UserId))
                    {
                        resolved.Add(matchedSupp);
                        loadByUserId[matchedSupp.UserId]++;
                    }
                }
            }
            else if (primaryPool.Count > 0)
            {
                // Single-major task: strictly keep ONLY proposed members belonging to primaryMajor (drop cross-major assignees).
                var primaryIds = primaryPool.Select(m => m.UserId).ToHashSet();
                foreach (var member in rawProposed.Where(m => primaryIds.Contains(m.UserId)))
                {
                    if (chosenIds.Add(member.UserId))
                    {
                        resolved.Add(member);
                        loadByUserId[member.UserId]++;
                    }
                }
            }
            else
            {
                // Unscoped task (no major matched): keep valid active team members.
                foreach (var member in rawProposed)
                {
                    if (chosenIds.Add(member.UserId))
                    {
                        resolved.Add(member);
                        loadByUserId[member.UserId]++;
                    }
                }
            }

            resolvedPerTask[i] = resolved;
        }

        SetupMemberInfo PickLeastLoaded(IEnumerable<SetupMemberInfo> pool, HashSet<long>? exclude = null) =>
            pool
                .Where(m => exclude is null || !exclude.Contains(m.UserId))
                .OrderBy(m => loadByUserId[m.UserId])
                .ThenBy(m => orderByUserId[m.UserId])
                .First();

        // Pass 2: Fill every missing major slot so single-major tasks get 1 same-major member
        // and dual-major tasks ALWAYS get 1 primary-major member + 1 supporting-major member (2 different majors).
        var finalTasks = new AssistantSetupTaskDto[taxonomyEnriched.Length];
        for (var i = 0; i < taxonomyEnriched.Length; i++)
        {
            var t = taxonomyEnriched[i];
            var primaryPool = taskPrimaryPools[i];
            var supportingPools = taskSupportingPools[i];
            var resolved = resolvedPerTask[i];
            var seen = resolved.Select(m => m.UserId).ToHashSet();

            if (supportingPools.Count > 0)
            {
                if (primaryPool.Count > 0)
                {
                    var primaryIds = primaryPool.Select(m => m.UserId).ToHashSet();
                    if (!resolved.Any(m => primaryIds.Contains(m.UserId)))
                    {
                        var availablePrimary = primaryPool.Where(m => !seen.Contains(m.UserId)).ToArray();
                        if (availablePrimary.Length > 0)
                        {
                            var chosenPrimary = PickLeastLoaded(availablePrimary);
                            resolved.Insert(0, chosenPrimary);
                            seen.Add(chosenPrimary.UserId);
                            loadByUserId[chosenPrimary.UserId]++;
                        }
                    }
                }

                foreach (var suppPool in supportingPools)
                {
                    var suppIds = suppPool.Select(m => m.UserId).ToHashSet();
                    if (!resolved.Any(m => suppIds.Contains(m.UserId)))
                    {
                        var availableSupp = suppPool.Where(m => !seen.Contains(m.UserId)).ToArray();
                        if (availableSupp.Length > 0)
                        {
                            var chosenSupp = PickLeastLoaded(availableSupp);
                            resolved.Add(chosenSupp);
                            seen.Add(chosenSupp.UserId);
                            loadByUserId[chosenSupp.UserId]++;
                        }
                    }
                }
            }

            if (resolved.Count == 0)
            {
                var pool = primaryPool.Count > 0 ? primaryPool : projectMembers;
                var chosenPrimary = PickLeastLoaded(pool);
                resolved.Add(chosenPrimary);
                seen.Add(chosenPrimary.UserId);
                loadByUserId[chosenPrimary.UserId]++;
            }

            finalTasks[i] = t with
            {
                AssigneeNames = resolved.Select(m => m.FullName).ToArray(),
                AssigneeUserIds = resolved.Select(m => m.UserId).ToArray()
            };
        }

        return plan with { Tasks = finalTasks };
    }

    private sealed record EnrichedTaxonomy(
        string? PrimaryMajorName,
        IReadOnlyList<string>? SupportingMajorNames,
        string? TaskCategory,
        string? DisciplineSubStatus,
        string HandoffFlag,
        IReadOnlyList<string>? Labels,
        int? StoryPoints);

    private static EnrichedTaxonomy EnrichTaskFields(
        string title,
        string description,
        string? priority,
        string? primaryMajorName,
        IReadOnlyList<string>? supportingMajorNames,
        string? taskCategory,
        string? disciplineSubStatus,
        string? handoffFlag,
        IReadOnlyList<string>? labels,
        int? storyPoints,
        string? userQuery,
        IReadOnlyList<string> availableLabels,
        IReadOnlyList<(string Code, string Name)> projectMajors,
        bool isInterdisciplinary)
    {
        var combinedText = $"{title}\n{description}\n{userQuery ?? ""}";
        var combinedLower = combinedText.ToLowerInvariant();
        var queryLower = (userQuery ?? "").ToLowerInvariant();

        // Resolve matched major metadata for discipline checks
        var matchedPrimary = FindMatchingMajor(primaryMajorName, projectMajors);
        var resolvedPrimaryName = primaryMajorName;

        // 1. Explicit category mention from query if missing
        var category = NormalizeCategory(taskCategory);
        if (category is null && !string.IsNullOrWhiteSpace(userQuery))
        {
            category = FindExplicitCategory(userQuery);
        }

        // 2. Validate existing/explicit category against target major; if mismatched, drop before re-inferring
        if (category is not null
            && !IsCategoryCompatibleWithMajor(category, matchedPrimary?.Code, matchedPrimary?.Name ?? resolvedPrimaryName, projectMajors))
        {
            category = null;
        }

        // 3. Infer category from task content respecting major discipline
        category ??= InferCategory(combinedLower, matchedPrimary?.Code, matchedPrimary?.Name ?? resolvedPrimaryName, projectMajors, isInterdisciplinary);

        // 4. If primaryMajorName is empty and project has a unique matching major for the chosen IT/MKT category, fill it!
        if (string.IsNullOrWhiteSpace(resolvedPrimaryName) && category is not null && projectMajors.Count > 0)
        {
            var catDiscipline = TaskTaxonomyCatalog.ResolveCategoryDiscipline(category);
            if (catDiscipline is "IT" or "MKT")
            {
                var matchingMajors = projectMajors
                    .Where(m => DisciplineScopeResolver.MatchesDiscipline(catDiscipline, m.Code, m.Name))
                    .ToArray();
                if (matchingMajors.Length == 1)
                {
                    resolvedPrimaryName = matchingMajors[0].Name;
                    matchedPrimary = matchingMajors[0];
                }
            }
            else if (projectMajors.Count == 1)
            {
                resolvedPrimaryName = projectMajors[0].Name;
                matchedPrimary = projectMajors[0];
            }
        }

        // 5. Supporting majors: clean duplicates & if integration category on interdisciplinary project with 2 majors, suggest the counterpart major if none set
        var supporting = (supportingMajorNames ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Where(s => string.IsNullOrWhiteSpace(resolvedPrimaryName)
                || !string.Equals(NormalizeKey(s), NormalizeKey(resolvedPrimaryName), StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (supporting.Count == 0
            && isInterdisciplinary
            && category is not null
            && TaskTaxonomyCatalog.ResolveCategoryDiscipline(category) == "INTEGRATION"
            && matchedPrimary is not null
            && projectMajors.Count == 2)
        {
            var counterpart = projectMajors.FirstOrDefault(m => !string.Equals(m.Code, matchedPrimary.Value.Code, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(counterpart.Name))
                supporting.Add(counterpart.Name);
        }

        // 6. Discipline sub-status: explicit from draft or user query (leave null = "Mặc định" unless clearly indicated)
        var subStatus = NormalizeSubStatus(disciplineSubStatus);
        if (subStatus is null && !string.IsNullOrWhiteSpace(userQuery))
        {
            subStatus = FindExplicitSubStatus(userQuery);
        }
        // Keep subStatus consistent with major discipline when primary major is clearly IT or MKT
        if (subStatus is not null && matchedPrimary is not null)
        {
            var isMkt = DisciplineScopeResolver.MatchesDiscipline("MKT", matchedPrimary.Value.Code, matchedPrimary.Value.Name);
            var isIt = DisciplineScopeResolver.MatchesDiscipline("IT", matchedPrimary.Value.Code, matchedPrimary.Value.Name);
            if ((isIt && TaskTaxonomyCatalog.MktSubStatuses.Contains(subStatus))
                || (isMkt && TaskTaxonomyCatalog.ItSubStatuses.Contains(subStatus)))
            {
                subStatus = null;
            }
        }

        // 7. Handoff flag: explicit from draft, then explicit from text/query, else "NONE"
        var flag = NormalizeHandoffFlag(handoffFlag);
        if (flag is null || flag == "NONE")
        {
            var detectedFlag = DetectHandoffFlag(combinedLower);
            if (detectedFlag is not null) flag = detectedFlag;
        }
        flag ??= "NONE";

        // 8. Labels: normalize existing + explicit from query + infer from content (restricted to availableLabels when provided)
        var allowedSet = availableLabels.Count > 0
            ? new HashSet<string>(availableLabels, StringComparer.OrdinalIgnoreCase)
            : null;
        var labelList = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        void AddLabel(string slug)
        {
            if (labelList.Count >= 4) return;
            if (allowedSet is not null && !allowedSet.Contains(slug)) return;
            if (LabelSlugRegex.IsMatch(slug) && seenLabels.Add(slug))
                labelList.Add(slug);
        }

        foreach (var existingLbl in NormalizeLabels(labels) ?? [])
        {
            if (labelList.Count >= 10) break;
            if (seenLabels.Add(existingLbl)) labelList.Add(existingLbl);
        }
        if (labelList.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(queryLower) && availableLabels.Count > 0)
            {
                foreach (var avail in availableLabels)
                {
                    if (Regex.IsMatch(queryLower, $@"(?<![a-z0-9-]){Regex.Escape(avail)}(?![a-z0-9-])", RegexOptions.CultureInvariant))
                        AddLabel(avail);
                }
            }
            InferLabels(combinedLower, category, priority, isInterdisciplinary, AddLabel);
        }

        // 9. Story points: explicit from draft, then explicit from query, then priority-based default
        var sp = NormalizeStoryPoints(storyPoints);
        if (sp is null && !string.IsNullOrWhiteSpace(queryLower))
        {
            sp = ExtractStoryPointsFromQuery(queryLower);
        }
        sp ??= InferStoryPoints(priority);

        return new EnrichedTaxonomy(
            resolvedPrimaryName,
            supporting.Count > 0 ? supporting : null,
            category,
            subStatus,
            flag,
            labelList.Count > 0 ? labelList : null,
            sp);
    }

    private static (string Code, string Name)? FindMatchingMajor(
        string? majorName,
        IReadOnlyList<(string Code, string Name)> projectMajors)
    {
        if (string.IsNullOrWhiteSpace(majorName) || projectMajors.Count == 0) return null;
        var norm = NormalizeKey(majorName);
        var exact = projectMajors.Where(m => NormalizeKey(m.Name) == norm || NormalizeKey(m.Code) == norm).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    private static string? FindExplicitCategory(string text)
    {
        foreach (var canonical in CanonicalCategories.Values)
        {
            if (text.Contains(canonical, StringComparison.OrdinalIgnoreCase))
                return canonical;
        }
        return null;
    }

    private static string? FindExplicitSubStatus(string text)
    {
        foreach (var s in TaskTaxonomyCatalog.ItSubStatuses.Concat(TaskTaxonomyCatalog.MktSubStatuses))
        {
            if (text.Contains(s, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return null;
    }

    private static string? DetectHandoffFlag(string lower)
    {
        if (Regex.IsMatch(lower, @"(chờ\s*(bên\s*)?(mkt|marketing)|đợi\s*(bên\s*)?(mkt|marketing)|waiting[\s_\-]*for[\s_\-]*mkt|cần\s*(bên\s*)?(mkt|marketing)\s*(chốt|duyệt|gửi|cung\s*cấp|bàn\s*giao))", RegexOptions.CultureInvariant))
            return "WAITING_FOR_MKT";
        if (Regex.IsMatch(lower, @"(chờ\s*(bên\s*)?(it|dev|kỹ\s*thuật)|đợi\s*(bên\s*)?(it|dev|kỹ\s*thuật)|waiting[\s_\-]*for[\s_\-]*it|cần\s*(bên\s*)?(it|dev)\s*(chốt|duyệt|gửi|cung\s*cấp|bàn\s*giao|cài|triển\s*khai))", RegexOptions.CultureInvariant))
            return "WAITING_FOR_IT";
        return null;
    }

    private static string? InferCategory(
        string lower,
        string? primaryMajorCode,
        string? primaryMajorName,
        IReadOnlyList<(string Code, string Name)> projectMajors,
        bool isInterdisciplinary)
    {
        bool CanUse(string candidate) => IsCategoryCompatibleWithMajor(candidate, primaryMajorCode, primaryMajorName, projectMajors);

        // Integration categories (valid across all majors)
        if (ContainsAny(lower, "tracking", "ga4", "pixel", "utm", "event spec", "sự kiện đo lường"))
            return "Event & Tracking Spec";
        if (ContainsAny(lower, "landing page", "landing & conversion", "conversion", "chuyển đổi", "funnel"))
            return "Landing & Conversion";
        if (ContainsAny(lower, "pilot", "a/b test", "a/b experiment", "thử nghiệm thị trường", "khảo sát thực nghiệm"))
            return "Pilot & A/B Experiment";
        if (ContainsAny(lower, "joint demo", "pitch", "slide bảo vệ", "thuyết trình bảo vệ", "demo liên ngành"))
            return "Joint Demo & Pitch";
        if (isInterdisciplinary && ContainsAny(lower, "product-market", "chốt sản phẩm", "phối hợp liên ngành", "đồng bộ it", "đồng bộ mkt"))
            return "Product-Market Align";

        // MKT categories
        if (CanUse("Market Research"))
        {
            if (ContainsAny(lower, "nghiên cứu thị trường", "market research", "khảo sát khách hàng", "phân tích đối thủ", "swot", "khách hàng mục tiêu", "chân dung khách hàng", "persona", "insight"))
                return "Market Research";
            if (ContainsAny(lower, "chiến lược", "stp", "định vị", "positioning", "4p", "marketing plan", "kế hoạch marketing"))
                return "Strategy & STP";
            if (ContainsAny(lower, "content", "copywriting", "nội dung bài", "kịch bản", "caption", "bài viết", "blog", "thông điệp"))
                return "Content & Copy";
            if (ContainsAny(lower, "poster", "banner", "visual", "nhận diện thương hiệu", "brand guideline", "ấn phẩm", "creative", "video quảng cáo"))
                return "Creative/Visual";
            if (ContainsAny(lower, "chiến dịch", "campaign", "facebook ads", "tiktok", "kênh truyền thông", "seeding", "social media", "email marketing"))
                return "Campaign/Channel";
            if (ContainsAny(lower, "ngân sách", "budget", "media plan", "chi phí quảng cáo", "kế hoạch truyền thông"))
                return "Budget & Media";
            if (ContainsAny(lower, "phân tích hiệu quả", "analytics", "báo cáo chiến dịch", "roi", "roas", "đo lường hiệu quả", "kpi marketing"))
                return "Analytics & Report";
            if (ContainsAny(lower, "chỉnh sửa thương hiệu", "brand fix", "sửa ấn phẩm", "hiệu chỉnh nhận diện"))
                return "Revision/Brand Fix";
        }

        // IT categories
        if (CanUse("Backend"))
        {
            if (ContainsAny(lower, "fix bug", "sửa lỗi", "refactor", "debug", "khắc phục lỗi", "xử lý lỗi"))
                return "Fix Bug/Refactor";
            if (ContainsAny(lower, "kiểm thử", "test case", "unit test", "integration test", "e2e", "uat", "qa", "testing"))
                return "Testing/QA";
            if (ContainsAny(lower, "deploy", "docker", "ci/cd", "staging", "production", "nginx", "devops", "triển khai hạ tầng"))
                return "DevOps/Deploy";
            if (ContainsAny(lower, "tích hợp", "oauth", "google drive", "livekit", "vnpay", "payment", "external api", "webhook", "third-party"))
                return "Integration/External API";
            if (ContainsAny(lower, "ui/ux", "figma", "wireframe", "mockup", "prototype", "thiết kế giao diện"))
                return "UI/UX Design";
            if (ContainsAny(lower, "frontend", "react", "vue", "angular", "component", "màn hình", "giao diện web", "tailwind", "css"))
                return "Frontend";
            if (ContainsAny(lower, "kiến trúc", "erd", "database", "cơ sở dữ liệu", "schema", "migration", "sdd", "architecture"))
                return "Architecture/DB";
            if (ContainsAny(lower, "backend", "api", "endpoint", "controller", "service", "auth", "jwt", "server", "crud", "mã nguồn", "lập trình"))
                return "Backend";
            if (ContainsAny(lower, "srs", "use case", "yêu cầu", "đặc tả", "phân tích hệ thống", "phạm vi", "requirement", "nghiệp vụ"))
                return "Requirement/SRS";
        }

        // Safe discipline fallback
        if (CanUse("Requirement/SRS") && !CanUse("Market Research")) return "Requirement/SRS";
        if (CanUse("Market Research") && !CanUse("Requirement/SRS")) return "Market Research";
        return isInterdisciplinary ? "Product-Market Align" : "Requirement/SRS";
    }

    private static void InferLabels(
        string lower,
        string? category,
        string? priority,
        bool isInterdisciplinary,
        Action<string> add)
    {
        if (category == "Fix Bug/Refactor" || ContainsAny(lower, "bug", "lỗi", "fix ", "khắc phục"))
            add("bug");

        if (category is "Requirement/SRS" or "Architecture/DB" or "Market Research" or "Strategy & STP" or "Analytics & Report" or "Content & Copy"
            || ContainsAny(lower, "tài liệu", "srs", "sdd", "báo cáo", "đặc tả", "nghiên cứu", "kế hoạch", "document"))
            add("documentation");

        if ((isInterdisciplinary || TaskTaxonomyCatalog.ResolveCategoryDiscipline(category) == "INTEGRATION")
            && (TaskTaxonomyCatalog.ResolveCategoryDiscipline(category) == "INTEGRATION"
                || ContainsAny(lower, "tích hợp", "liên ngành", "tracking", "landing", "chờ mkt", "chờ it")))
            add("integration");

        if (category == "Pilot & A/B Experiment" || ContainsAny(lower, "pilot", "a/b", "thử nghiệm thị trường", "khảo sát"))
            add("pilot-data");

        if (string.Equals(priority, "CRITICAL", StringComparison.OrdinalIgnoreCase)
            || ContainsAny(lower, "gvhd xem", "duyệt gấp", "review gấp", "ưu tiên duyệt"))
            add("priority-review");

        if (ContainsAny(lower, "cần làm rõ", "chưa rõ", "hỏi lại", "question"))
            add("question");

        if (ContainsAny(lower, "cần hỗ trợ", "nhờ mentor", "help wanted"))
            add("help-wanted");

        // Fallback when none of the targeted signals matched
        if (category is "Frontend" or "Backend" or "UI/UX Design" or "Integration/External API" or "DevOps/Deploy" or "Testing/QA" or "Creative/Visual" or "Campaign/Channel")
            add("enhancement");
    }

    private static int? ExtractStoryPointsFromQuery(string lower)
    {
        var m = Regex.Match(lower, @"(?:story\s*points?|sp|độ\s*phức\s*tạp)\s*[:=]?\s*(\d{1,2})\b|\b(\d{1,2})\s*(?:story\s*points?|sp)\b", RegexOptions.CultureInvariant);
        if (!m.Success) return null;
        var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
            ? NormalizeStoryPoints(num)
            : null;
    }

    private static int InferStoryPoints(string? priority) => priority?.Trim().ToUpperInvariant() switch
    {
        "CRITICAL" => 8,
        "HIGH" => 5,
        "MEDIUM" => 3,
        "LOW" => 2,
        _ => 3
    };

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));

    private static SetupMemberInfo? MatchMemberByName(IReadOnlyList<SetupMemberInfo> members, string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return null;
        var norm = NormalizeKey(rawName);
        var exact = members.Where(m => NormalizeKey(m.FullName) == norm).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1) return null;

        var folded = NormalizeFolded(rawName);
        var byFolded = members.Where(m => NormalizeFolded(m.FullName) == folded).ToArray();
        return byFolded.Length == 1 ? byFolded[0] : null;
    }

    private static IReadOnlyList<SetupMemberInfo> FilterMembersByMajor(
        IReadOnlyList<SetupMemberInfo> members,
        string? majorName,
        IReadOnlyList<(string Code, string Name)> projectMajors)
    {
        if (string.IsNullOrWhiteSpace(majorName)) return Array.Empty<SetupMemberInfo>();
        var norm = NormalizeKey(majorName);
        var folded = NormalizeFolded(majorName);
        var matchedMajor = FindMatchingMajor(majorName, projectMajors);
        var targetCodeNorm = matchedMajor is null ? null : NormalizeKey(matchedMajor.Value.Code);
        var targetNameNorm = matchedMajor is null ? norm : NormalizeKey(matchedMajor.Value.Name);

        var direct = members.Where(m =>
            (!string.IsNullOrWhiteSpace(m.MajorName)
                && (NormalizeKey(m.MajorName) == targetNameNorm || NormalizeFolded(m.MajorName) == folded))
            || (!string.IsNullOrWhiteSpace(m.MajorCode)
                && (NormalizeKey(m.MajorCode) == norm || (targetCodeNorm is not null && NormalizeKey(m.MajorCode) == targetCodeNorm)))).ToArray();
        if (direct.Length > 0) return direct;

        var targetCode = matchedMajor?.Code;
        var targetName = matchedMajor?.Name ?? majorName;
        var targetDiscipline = DisciplineScopeResolver.MatchesDiscipline("MKT", targetCode, targetName)
            ? "MKT"
            : DisciplineScopeResolver.MatchesDiscipline("IT", targetCode, targetName)
                ? "IT"
                : null;
        if (targetDiscipline is null) return Array.Empty<SetupMemberInfo>();

        return members
            .Where(m => DisciplineScopeResolver.MatchesDiscipline(targetDiscipline, m.MajorCode, m.MajorName))
            .ToArray();
    }

    internal static string NormalizeFolded(string value)
    {
        var formD = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch)
            });
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static string NormalizeKey(string value) =>
        Regex.Replace(value.Normalize(NormalizationForm.FormC).Trim(), @"\s+", " ").ToLowerInvariant();
}
