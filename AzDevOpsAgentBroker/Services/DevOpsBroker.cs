using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace AzDevOpsAgentBroker.Services
{
    public class DevOpsBroker
    {
        // Token budget guards. Every line emitted here is re-sent to the model on each tool round trip.
        private const int ContextLines = 2;
        private const int MaxDiffLinesPerFile = 400;
        private const int MaxTotalDiffLines = 2500;
        private const int MaxAddedFileLines = 250;
        private const int MaxDescriptionChars = 400;
        private const int MaxFileContentLines = 400;

        private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

        private static readonly string[] NonReviewableExtensions =
        {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".svg", ".webp", ".pdf",
            ".woff", ".woff2", ".ttf", ".eot", ".otf",
            ".dll", ".exe", ".pdb", ".zip", ".nupkg", ".snk", ".map",
            ".resx", ".snap", ".csv", ".xlsx", ".docx"
        };

        private static readonly string[] NonReviewableFileNames =
        {
            "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "packages.lock.json", "composer.lock"
        };

        private readonly HttpClient _httpClient;
        private readonly string _orgUrl;
        private readonly string _pat;

        public DevOpsBroker(string orgUrl, string pat)
        {
            _httpClient = new HttpClient();
            _orgUrl = orgUrl.TrimEnd('/');
            _pat = pat;
        }

        public async Task<string> GetPullRequestDiff(string project, string repoId, int prId)
        {
            // 1. Get latest iteration
            var url = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/pullRequests/{prId}/iterations?api-version=7.1";
            var iterationsJson = await SendGetRequest(url);

            var iterationsObj = JsonDocument.Parse(iterationsJson);
            int iterationCount = iterationsObj.RootElement.GetProperty("count").GetInt32();

            // 2. Get change entries from the latest iteration
            var changesUrl = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/pullRequests/{prId}/iterations/{iterationCount}/changes?api-version=7.1";
            var changesJson = await SendGetRequest(changesUrl);

            var changesDoc = JsonDocument.Parse(changesJson);
            var changeEntries = changesDoc.RootElement.GetProperty("changeEntries");

            // 3. For each changed file, fetch blobs and compute diff
            var filesChanged = new List<object>();
            var skipped = new List<string>();
            var deleted = new List<string>();
            int remainingLineBudget = MaxTotalDiffLines;

            foreach (var entry in changeEntries.EnumerateArray())
            {
                if (!entry.TryGetProperty("item", out var item))
                    continue;

                string path = GetString(item, "path");
                string objectId = GetString(item, "objectId");
                string changeType = GetChangeType(entry);

                bool isFolder = item.TryGetProperty("isFolder", out var folderProp) && folderProp.ValueKind == JsonValueKind.True;
                if (string.IsNullOrEmpty(path) || isFolder || path.EndsWith("/"))
                    continue;

                // Azure DevOps omits objectId on deleted entries, so this check must come before objectId is required.
                // Deleted files can never receive inline comments, so their old content is pure token waste.
                if (changeType == "delete")
                {
                    deleted.Add(path);
                    continue;
                }

                if (string.IsNullOrEmpty(objectId))
                {
                    skipped.Add(path);
                    continue;
                }

                if (IsNonReviewable(path))
                {
                    skipped.Add(path);
                    continue;
                }

                if (remainingLineBudget <= 0)
                {
                    skipped.Add(path);
                    continue;
                }

                string diff;
                try
                {
                    if (changeType == "add")
                    {
                        string newContent = await GetBlobContent(project, repoId, objectId);
                        if (IsBinary(newContent))
                        {
                            skipped.Add(path);
                            continue;
                        }
                        diff = FormatAsAddition(newContent);
                    }
                    else
                    {
                        // edit or rename: compute diff between original and new blob
                        string originalObjectId = GetString(item, "originalObjectId");

                        string newContent = await GetBlobContent(project, repoId, objectId);
                        if (IsBinary(newContent))
                        {
                            skipped.Add(path);
                            continue;
                        }

                        if (!string.IsNullOrEmpty(originalObjectId))
                        {
                            string oldContent = await GetBlobContent(project, repoId, originalObjectId);
                            diff = ComputeUnifiedDiff(oldContent, newContent);
                        }
                        else
                        {
                            diff = FormatAsAddition(newContent);
                        }
                    }
                }
                catch (Exception ex)
                {
                    diff = $"[Error computing diff: {ex.Message}]";
                }

                if (string.IsNullOrWhiteSpace(diff))
                {
                    continue;
                }

                diff = ApplyBudget(diff, ref remainingLineBudget);
                filesChanged.Add(new { path, changeType, diff });
            }

            var result = new
            {
                pullRequestId = prId,
                format = "+N|line = added (commentable, N is the right-side line number); N|line = context; -|line = removed; ... = gap",
                filesChanged,
                deletedFiles = deleted.Count > 0 ? deleted : null,
                skippedFiles = skipped.Count > 0 ? skipped : null
            };
            return JsonSerializer.Serialize(result, CompactJson);
        }

        private static string GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }

        // VersionControlChangeType is a flags enum: the API may send "edit, rename" / "delete, sourceRename" or a combined number.
        private static string GetChangeType(JsonElement entry)
        {
            const int Add = 1, Rename = 8, Delete = 16;

            if (!entry.TryGetProperty("changeType", out var ct))
                return "edit";

            if (ct.ValueKind == JsonValueKind.Number && ct.TryGetInt32(out int flags))
            {
                if ((flags & Delete) != 0) return "delete";
                if ((flags & Add) != 0) return "add";
                if ((flags & Rename) != 0) return "rename";
                return "edit";
            }

            string text = ct.ValueKind == JsonValueKind.String ? (ct.GetString() ?? "").ToLowerInvariant() : "";
            var parts = text.Split(',').Select(p => p.Trim()).ToArray();

            if (parts.Contains("delete")) return "delete";
            if (parts.Contains("add")) return "add";
            if (parts.Contains("rename")) return "rename";
            return "edit";
        }

        private static bool IsNonReviewable(string path)
        {
            string fileName = path.Substring(path.LastIndexOf('/') + 1).ToLowerInvariant();

            if (NonReviewableFileNames.Contains(fileName))
                return true;

            if (fileName.EndsWith(".min.js") || fileName.EndsWith(".min.css") || fileName.EndsWith(".designer.cs"))
                return true;

            int dot = fileName.LastIndexOf('.');
            return dot >= 0 && NonReviewableExtensions.Contains(fileName.Substring(dot));
        }

        private static bool IsBinary(string content)
        {
            int probe = Math.Min(content.Length, 2000);
            for (int i = 0; i < probe; i++)
            {
                if (content[i] == '\0')
                    return true;
            }
            return false;
        }

        private static string ApplyBudget(string diff, ref int remainingLineBudget)
        {
            var lines = diff.Split('\n');
            int allowed = Math.Min(MaxDiffLinesPerFile, remainingLineBudget);

            if (lines.Length <= allowed)
            {
                remainingLineBudget -= lines.Length;
                return diff;
            }

            remainingLineBudget -= allowed;
            return string.Join("\n", lines.Take(allowed))
                   + $"\n... [truncated: {lines.Length - allowed} more diff lines]";
        }

        private async Task<string> GetBlobContent(string project, string repoId, string objectId)
        {
            var url = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/blobs/{objectId}?api-version=7.1&$format=text";
            return await SendGetRequest(url);
        }

        private static string ComputeUnifiedDiff(string oldText, string newText)
        {
            const int contextLines = ContextLines;
            var diffBuilder = new InlineDiffBuilder(new Differ());
            var diff = diffBuilder.BuildDiffModel(oldText, newText);
            var lines = diff.Lines;

            // Identify which line indices have changes
            var changeIndices = new HashSet<int>();
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Type != ChangeType.Unchanged)
                    changeIndices.Add(i);
            }

            // Include context lines around each change
            var includeIndices = new HashSet<int>();
            foreach (int idx in changeIndices)
            {
                for (int c = Math.Max(0, idx - contextLines); c <= Math.Min(lines.Count - 1, idx + contextLines); c++)
                    includeIndices.Add(c);
            }

            // Track line numbers in both old and new files
            int oldLineNum = 0;
            int newLineNum = 0;
            var sb = new StringBuilder();
            bool inHunk = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];

                // Advance line counters regardless of inclusion
                int currentOldLine = oldLineNum;
                int currentNewLine = newLineNum;
                switch (line.Type)
                {
                    case ChangeType.Inserted:
                        newLineNum++;
                        currentNewLine = newLineNum;
                        break;
                    case ChangeType.Deleted:
                        oldLineNum++;
                        currentOldLine = oldLineNum;
                        break;
                    case ChangeType.Modified:
                        oldLineNum++;
                        newLineNum++;
                        currentOldLine = oldLineNum;
                        currentNewLine = newLineNum;
                        break;
                    case ChangeType.Unchanged:
                        oldLineNum++;
                        newLineNum++;
                        currentOldLine = oldLineNum;
                        currentNewLine = newLineNum;
                        break;
                }

                if (!includeIndices.Contains(i))
                {
                    if (inHunk)
                    {
                        sb.AppendLine("...");
                        inHunk = false;
                    }
                    continue;
                }

                inHunk = true;
                switch (line.Type)
                {
                    case ChangeType.Inserted:
                        sb.AppendLine($"+{currentNewLine}|{line.Text.TrimEnd()}");
                        break;
                    case ChangeType.Deleted:
                        sb.AppendLine($"-|{line.Text.TrimEnd()}");
                        break;
                    case ChangeType.Modified:
                        sb.AppendLine($"-|{line.Text.TrimEnd()}");
                        sb.AppendLine($"+{currentNewLine}|{line.Text.TrimEnd()}");
                        break;
                    case ChangeType.Unchanged:
                        sb.AppendLine($"{currentNewLine}|{line.Text.TrimEnd()}");
                        break;
                }
            }
            return sb.ToString();
        }

        private static string FormatAsAddition(string content)
        {
            var sb = new StringBuilder();
            var lines = content.Split('\n');
            int emitted = Math.Min(lines.Length, MaxAddedFileLines);

            for (int i = 0; i < emitted; i++)
            {
                sb.AppendLine($"+{i + 1}|{lines[i].TrimEnd()}");
            }

            if (lines.Length > emitted)
            {
                sb.AppendLine($"... [truncated: {lines.Length - emitted} more added lines]");
            }

            return sb.ToString();
        }

        private async Task<string> SendGetRequest(string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($":{_pat}")));

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }

        public async Task<string> GetPullRequestDetails(string project, string repoId, int prId)
        {
            var url = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/pullRequests/{prId}?api-version=7.1";
            var raw = await SendGetRequest(url);

            // The raw payload carries reviewers, _links, completion options and repository blobs the reviewer never needs.
            try
            {
                var root = JsonDocument.Parse(raw).RootElement;

                string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;

                string? commitId = null;
                if (root.TryGetProperty("lastMergeSourceCommit", out var mergeCommit) &&
                    mergeCommit.TryGetProperty("commitId", out var commitProp))
                {
                    commitId = commitProp.GetString();
                }

                string? description = Str("description");
                if (description is { Length: > MaxDescriptionChars })
                    description = description.Substring(0, MaxDescriptionChars) + "...";

                var slim = new
                {
                    pullRequestId = prId,
                    title = Str("title"),
                    description,
                    sourceBranch = Str("sourceRefName"),
                    targetBranch = Str("targetRefName"),
                    status = Str("status"),
                    isDraft = root.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
                    createdBy = root.TryGetProperty("createdBy", out var author) &&
                                author.TryGetProperty("displayName", out var name)
                        ? name.GetString()
                        : null,
                    commitId
                };

                return JsonSerializer.Serialize(slim, CompactJson);
            }
            catch (JsonException)
            {
                return raw;
            }
        }

        public async Task<string> GetFileContent(string project, string repoId, string path, string commitId, int? startLine = null, int? endLine = null)
        {
            // Try as commit version first
            var url = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/items?path={path}&versionDescriptor.version={commitId}&versionDescriptor.versionType=commit&api-version=7.1";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($":{_pat}")));

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
                return Window(await response.Content.ReadAsStringAsync(), startLine, endLine);

            // Fallback: treat commitId as a blob objectId
            try
            {
                return Window(await GetBlobContent(project, repoId, commitId), startLine, endLine);
            }
            catch
            {
                return $"[Could not retrieve file: {response.StatusCode}]";
            }
        }

        private static string Window(string content, int? startLine, int? endLine)
        {
            var lines = content.Replace("\r\n", "\n").Split('\n');

            int from = Math.Max(1, startLine ?? 1);
            int to = Math.Min(lines.Length, endLine ?? lines.Length);
            if (to < from)
                to = Math.Min(lines.Length, from);

            bool capped = to - from + 1 > MaxFileContentLines;
            if (capped)
                to = from + MaxFileContentLines - 1;

            var sb = new StringBuilder();
            if (from > 1)
                sb.AppendLine($"... [lines 1-{from - 1} omitted]");

            for (int i = from; i <= to; i++)
                sb.AppendLine($"{i}|{lines[i - 1].TrimEnd()}");

            if (to < lines.Length)
                sb.AppendLine($"... [lines {to + 1}-{lines.Length} omitted; request a narrower range if needed]");

            return sb.ToString();
        }

        public async Task PostPRComment(string project, string repoId, int prId, string content, string? path = null, int? line = null)
        {
            var url = $"{_orgUrl}/{project}/_apis/git/repositories/{repoId}/pullRequests/{prId}/threads?api-version=7.1";

            object payload;

            if (!string.IsNullOrWhiteSpace(path) && line.HasValue)
            {
                payload = new
                {
                    comments = new[] { new { content, commentType = 1 } },
                    status = 1,
                    threadContext = new
                    {
                        filePath = path,
                        rightFileStart = new { line = line.Value, offset = 1 },
                        rightFileEnd = new { line = line.Value, offset = 1 }
                    }
                };
            }
            else
            {
                payload = new
                {
                    comments = new[] { new { content, commentType = 1 } },
                    status = 1
                };
            }

            var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($":{_pat}")));
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        /// <summary>Posts every review comment in one call so the model pays the context cost once instead of per comment.</summary>
        public async Task<string> PostPRComments(string project, string repoId, int prId, IEnumerable<(string Comment, string? Path, int? Line)> comments)
        {
            int posted = 0;
            var failures = new List<string>();

            foreach (var (comment, path, line) in comments)
            {
                try
                {
                    await PostPRComment(project, repoId, prId, comment, path, line);
                    posted++;
                }
                catch (Exception ex)
                {
                    failures.Add($"{path ?? "summary"}:{line?.ToString() ?? "-"} {ex.Message}");
                }
            }

            return JsonSerializer.Serialize(new
            {
                posted,
                failed = failures.Count,
                errors = failures.Count > 0 ? failures : null
            }, CompactJson);
        }
    }
}
