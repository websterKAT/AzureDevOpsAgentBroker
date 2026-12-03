using AzDevOpsAgentBroker.Services;
using Azure.AI.Extensions.OpenAI;
using Azure.AI.Projects;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace AzDevOpsAgentBroker
{
    public static class GetPullRequestDiff
    {
        [Function("GetPullRequestDiff")]
        public static async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req,
            FunctionContext context)
        {
            ILogger log = context.GetLogger("GetPullRequestDiff");
            log.LogInformation("GetPullRequestDiff triggered.");

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            var input = JsonSerializer.Deserialize<PullRequestInput>(requestBody);

            if (string.IsNullOrWhiteSpace(input?.Project) || string.IsNullOrEmpty(input?.RepoId) || input.PrId <= 0)
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Project, RepoId and PrId are required.");

            string orgUrl = Environment.GetEnvironmentVariable("AzDoOrgUrl");
            string pat = Environment.GetEnvironmentVariable("AzDoPat");
            string project = input.Project;

            if (string.IsNullOrWhiteSpace(orgUrl) || string.IsNullOrWhiteSpace(pat))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.InternalServerError, "Missing AzDoOrgUrl or AzDoPat configuration.");

            var broker = new DevOpsBroker(orgUrl, pat);
            string diff = await broker.GetPullRequestDiff(project, input.RepoId, input.PrId);

            return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.OK, diff);
        }
    }

    public static class GetPullRequestDetails
    {
        [Function("GetPullRequestDetails")]
        public static async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req,
            FunctionContext context)
        {
            ILogger log = context.GetLogger("GetPullRequestDetails");
            log.LogInformation("GetPullRequestDetails triggered.");

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            var input = JsonSerializer.Deserialize<PullRequestInput>(requestBody);

            if (string.IsNullOrWhiteSpace(input?.Project) || string.IsNullOrEmpty(input?.RepoId) || input.PrId <= 0)
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Project, RepoId and PrId are required.");

            string orgUrl = Environment.GetEnvironmentVariable("AzDoOrgUrl");
            string pat = Environment.GetEnvironmentVariable("AzDoPat");
            string project = input.Project;

            if (string.IsNullOrWhiteSpace(orgUrl) || string.IsNullOrWhiteSpace(pat))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.InternalServerError, "Missing AzDoOrgUrl or AzDoPat configuration.");

            var broker = new DevOpsBroker(orgUrl, pat);
            string details = await broker.GetPullRequestDetails(project, input.RepoId, input.PrId);

            return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.OK, details);
        }
    }

    public static class GetFileContent
    {
        [Function("GetFileContent")]
        public static async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req,
            FunctionContext context)
        {
            ILogger log = context.GetLogger("GetFileContent");
            log.LogInformation("GetFileContent triggered.");

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            var input = JsonSerializer.Deserialize<FileContentInput>(requestBody);

            if (string.IsNullOrWhiteSpace(input?.Project) || string.IsNullOrEmpty(input?.RepoId) || string.IsNullOrEmpty(input?.FilePath) || string.IsNullOrEmpty(input?.CommitId))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Project, RepoId, FilePath, and CommitId are required.");

            string orgUrl = Environment.GetEnvironmentVariable("AzDoOrgUrl");
            string pat = Environment.GetEnvironmentVariable("AzDoPat");
            string project = input.Project;

            if (string.IsNullOrWhiteSpace(orgUrl) || string.IsNullOrWhiteSpace(pat))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.InternalServerError, "Missing AzDoOrgUrl or AzDoPat configuration.");

            var broker = new DevOpsBroker(orgUrl, pat);
            string content = await broker.GetFileContent(project, input.RepoId, input.FilePath, input.CommitId, input.StartLine, input.EndLine);

            return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.OK, content);
        }
    }

    public static class PostPRComment
    {
        [Function("PostPRComment")]
        public static async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req,
            FunctionContext context)
        {
            ILogger log = context.GetLogger("PostPRComment");
            log.LogInformation("PostPRComment triggered.");

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            var input = JsonSerializer.Deserialize<PostCommentInput>(requestBody);

            if (string.IsNullOrWhiteSpace(input?.Project) || string.IsNullOrEmpty(input?.RepoId) || input.PrId <= 0)
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Project, RepoId and PrId are required.");

            var items = new List<(string Comment, string? Path, int? Line)>();

            if (input.Comments is { Count: > 0 })
            {
                foreach (var c in input.Comments)
                {
                    if (string.IsNullOrWhiteSpace(c.Comment))
                        return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Every item in comments requires a non-empty comment.");
                    if (!IsValidAnchor(c.Path, c.Line))
                        return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "For inline comments, both path and line (> 0) are required.");

                    items.Add((c.Comment!, c.Path, c.Line));
                }
            }
            else if (!string.IsNullOrEmpty(input.Comment))
            {
                if (!IsValidAnchor(input.Path, input.Line))
                    return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "For inline comments, both path and line (> 0) are required.");

                items.Add((input.Comment, input.Path, input.Line));
            }
            else
            {
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Either comment or comments is required.");
            }

            string orgUrl = Environment.GetEnvironmentVariable("AzDoOrgUrl");
            string pat = Environment.GetEnvironmentVariable("AzDoPat");
            string project = input.Project;

            if (string.IsNullOrWhiteSpace(orgUrl) || string.IsNullOrWhiteSpace(pat))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.InternalServerError, "Missing AzDoOrgUrl or AzDoPat configuration.");

            var broker = new DevOpsBroker(orgUrl, pat);
            string result = await broker.PostPRComments(project, input.RepoId, input.PrId, items);

            return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.OK, result);
        }

        private static bool IsValidAnchor(string? path, int? line)
        {
            if (string.IsNullOrWhiteSpace(path) && !line.HasValue)
                return true;

            return !string.IsNullOrWhiteSpace(path) && line.HasValue && line.Value > 0;
        }
    }

    public class PRWebhookReceiver
    {
        private const string ReviewTargetRef = "refs/heads/develop";

        private static readonly string? ProjectEndpoint = FoundryHelper.GetEnvironmentValue("FoundryProjectEndpoint");
        private static readonly string? AgentName = FoundryHelper.GetEnvironmentValue("FoundryAgentName");

        private static readonly HashSet<string> ReviewableEventTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "git.pullrequest.created",
            "git.pullrequest.updated"
        };

        // Azure DevOps re-delivers a service hook that does not answer within its timeout, so the same PR iteration
        // must be remembered long enough to outlive both the retry schedule and the agent run itself.
        private static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(15);
        private static readonly ConcurrentDictionary<string, DateTimeOffset> StartedReviews = new();

        private readonly ILogger _log;

        public PRWebhookReceiver(ILoggerFactory loggerFactory)
        {
            _log = loggerFactory.CreateLogger<PRWebhookReceiver>();
        }

        [Function("PRWebhookReceiver")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req)
        {
            _log.LogInformation("Webhook received from Azure DevOps Pull Request trigger event");

            if (string.IsNullOrWhiteSpace(ProjectEndpoint) || string.IsNullOrWhiteSpace(AgentName))
            {
                _log.LogError("Missing Foundry configuration. FoundryProjectEndpoint and FoundryAgentName are required.");
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.InternalServerError, "Missing FoundryProjectEndpoint and/or FoundryAgentName configuration.");
            }

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();

            _log.LogInformation("Request: {@requestBody}", requestBody);
            var payload = JsonSerializer.Deserialize<PullRequestWebhookPayload>(requestBody);

            string? repoId = payload?.Resource?.Repository?.Id;
            string? project = payload?.Resource?.Repository?.Project?.Name;
            int prId = payload?.Resource?.PullRequestId ?? 0;
            string? targetBranch = payload?.Resource?.TargetRefName;
            string? eventType = payload?.EventType;

            if (string.IsNullOrWhiteSpace(repoId) || prId <= 0 || string.IsNullOrWhiteSpace(project))
                return await FunctionResponses.CreateTextResponse(req, HttpStatusCode.BadRequest, "Invalid webhook payload. Repository id, project, and pullRequestId are required.");

            _log.LogInformation("PR metadata parsed successfully -> PR ID: {PrId} | Repo GUID: {RepoId} | Project: {Project} | Target: {TargetBranch} | Event: {EventType}", prId, repoId, project, targetBranch, eventType);

            // Comment, vote and merge events are echoes of the agent's own activity and would loop the review.
            if (!string.IsNullOrWhiteSpace(eventType) && !ReviewableEventTypes.Contains(eventType))
            {
                _log.LogInformation("Skipping PR {PrId}: event type {EventType} does not warrant a review.", prId, eventType);
                return await FunctionResponses.CreateJsonResponse(req, HttpStatusCode.OK, new
                {
                    status = "Skipped. Event type does not trigger a review.",
                    eventType
                });
            }

            // Reviews run only for PRs into develop; uat and main PRs are acknowledged and dropped.
            if (!string.Equals(targetBranch, ReviewTargetRef, StringComparison.OrdinalIgnoreCase))
            {
                _log.LogInformation("Skipping PR {PrId}: target branch {TargetBranch} is not {ReviewTargetRef}.", prId, targetBranch, ReviewTargetRef);
                return await FunctionResponses.CreateJsonResponse(req, HttpStatusCode.OK, new
                {
                    status = "Skipped. Reviews run only for pull requests targeting develop.",
                    targetBranch
                });
            }

            string commitId = payload?.Resource?.LastMergeSourceCommit?.CommitId ?? "unknown";
            string dedupeKey = $"{repoId}:{prId}:{commitId}";

            PruneExpiredKeys();
            if (!StartedReviews.TryAdd(dedupeKey, DateTimeOffset.UtcNow))
            {
                _log.LogInformation("Skipping PR {PrId}: a review for commit {CommitId} was already started.", prId, commitId);
                return await FunctionResponses.CreateJsonResponse(req, HttpStatusCode.OK, new
                {
                    status = "Duplicate delivery. A review for this pull request iteration is already running or complete.",
                    pullRequestId = prId
                });
            }

            // The agent run takes far longer than the Azure DevOps service hook timeout, so ack first and review after.
            _ = Task.Run(() => RunReviewAsync(project, repoId, prId, dedupeKey));

            return await FunctionResponses.CreateJsonResponse(req, HttpStatusCode.Accepted, new
            {
                status = "Code review accepted and running in the background.",
                agentName = AgentName,
                pullRequestId = prId
            });
        }

        private async Task RunReviewAsync(string project, string repoId, int prId, string dedupeKey)
        {
            try
            {
                var credential = FoundryHelper.CreateCredential();
                var projectClient = new AIProjectClient(new Uri(ProjectEndpoint!), credential);

                ProjectConversation conversation = projectClient.ProjectOpenAIClient.GetProjectConversationsClient().CreateProjectConversation();

                ProjectResponsesClient responsesClient = projectClient.ProjectOpenAIClient.GetProjectResponsesClientForAgent(
                   defaultAgent: AgentName!,
                   defaultConversationId: conversation.Id);

                // Rules live in the agent's system instructions; repeating them here only burns tokens per run.
                string userPrompt = $"Review pull request. project='{project}', repositoryId='{repoId}', pullRequestId={prId}.";

                _log.LogInformation("Starting agent review for PR {PrId}. Prompt: {UserPrompt}", prId, userPrompt);
                var response = await responsesClient.CreateResponseAsync(userPrompt);
                var result = response.Value;

                // A run that fails inside Foundry (model call rejected, tool error) returns normally with an error attached; it does not throw.
                if (result.Error is not null)
                {
                    StartedReviews.TryRemove(dedupeKey, out _);
                    _log.LogError("Agent run failed for PR {PrId}. Status: {Status} | Code: {ErrorCode} | Message: {ErrorMessage}",
                        prId, result.Status, result.Error.Code, result.Error.Message);
                    return;
                }

                _log.LogInformation("Agent completed for PR {PrId}. Status: {Status}. {@OutputText}", prId, result.Status, result.GetOutputText());
            }
            catch (Exception ex)
            {
                // Release the key so a later delivery for the same iteration can retry.
                StartedReviews.TryRemove(dedupeKey, out _);
                _log.LogError(ex, "Critical error running the Agentic Review Orchestrator for PR {PrId}.", prId);
            }
        }

        private static void PruneExpiredKeys()
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow - DedupeWindow;
            foreach (var entry in StartedReviews)
            {
                if (entry.Value < cutoff)
                    StartedReviews.TryRemove(entry.Key, out _);
            }
        }
    }

    internal static class FoundryHelper
    {
        internal static Azure.Identity.DefaultAzureCredential CreateCredential()
        {
            string? tenantId = GetEnvironmentValue("AzureTenantId", "AZURE_TENANT_ID");
            return new Azure.Identity.DefaultAzureCredential(new Azure.Identity.DefaultAzureCredentialOptions
            {
                TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId,
                ExcludeVisualStudioCredential = true,
                ExcludeSharedTokenCacheCredential = true
            });
        }

        internal static string? GetEnvironmentValue(params string[] names)
        {
            foreach (var name in names)
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
            return null;
        }
    }

    internal static class FunctionResponses
    {
        internal static async Task<HttpResponseData> CreateTextResponse(HttpRequestData req, HttpStatusCode statusCode, string content)
        {
            var response = req.CreateResponse(statusCode);
            await response.WriteStringAsync(content ?? string.Empty);
            return response;
        }

        internal static async Task<HttpResponseData> CreateJsonResponse(HttpRequestData req, HttpStatusCode statusCode, object payload)
        {
            var response = req.CreateResponse(statusCode);
            await response.WriteAsJsonAsync(payload);
            return response;
        }
    }

    // Input models
    public class PullRequestInput
    {
        [JsonPropertyName("project")]
        public string? Project { get; set; }

        [JsonPropertyName("repoId")]
        public string? RepoId { get; set; }

        [JsonPropertyName("prId")]
        public int PrId { get; set; }
    }

    public class FileContentInput
    {
        [JsonPropertyName("project")]
        public string? Project { get; set; }

        [JsonPropertyName("repoId")]
        public string? RepoId { get; set; }

        [JsonPropertyName("filePath")]
        public string? FilePath { get; set; }

        [JsonPropertyName("commitId")]
        public string? CommitId { get; set; }

        [JsonPropertyName("startLine")]
        public int? StartLine { get; set; }

        [JsonPropertyName("endLine")]
        public int? EndLine { get; set; }
    }

    public class ReviewComment
    {
        [JsonPropertyName("comment")]
        public string? Comment { get; set; }

        [JsonPropertyName("path")]
        public string? Path { get; set; }

        [JsonPropertyName("line")]
        public int? Line { get; set; }
    }

    public class PostCommentInput
    {
        [JsonPropertyName("project")]
        public string? Project { get; set; }

        [JsonPropertyName("repoId")]
        public string? RepoId { get; set; }

        [JsonPropertyName("prId")]
        public int PrId { get; set; }

        [JsonPropertyName("comment")]
        public string? Comment { get; set; }

        [JsonPropertyName("comments")]
        public List<ReviewComment>? Comments { get; set; }

        [JsonPropertyName("path")]
        public string? Path { get; set; }

        [JsonPropertyName("line")]
        public int? Line { get; set; }
    }

    public class PullRequestWebhookPayload
    {
        [JsonPropertyName("eventType")]
        public string? EventType { get; set; }

        [JsonPropertyName("resource")]
        public PullRequestWebhookResource? Resource { get; set; }
    }

    public class PullRequestWebhookResource
    {
        [JsonPropertyName("repository")]
        public PullRequestWebhookRepository? Repository { get; set; }

        [JsonPropertyName("pullRequestId")]
        public int PullRequestId { get; set; }

        [JsonPropertyName("targetRefName")]
        public string? TargetRefName { get; set; }

        [JsonPropertyName("lastMergeSourceCommit")]
        public PullRequestWebhookCommit? LastMergeSourceCommit { get; set; }
    }

    public class PullRequestWebhookCommit
    {
        [JsonPropertyName("commitId")]
        public string? CommitId { get; set; }
    }

    public class PullRequestWebhookRepository
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("project")]
        public PullRequestWebhookProject? Project { get; set; }
    }

    public class PullRequestWebhookProject
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}

