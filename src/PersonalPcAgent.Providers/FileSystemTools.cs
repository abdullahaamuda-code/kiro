using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Strictly workspace-root-constrained filesystem tools (Phase 4).
/// Every path is verified via PathSafetyGuard (canonical path, symlink/junction containment,
/// excluded secrets/build directories, and per-root exclusion rules).
/// </summary>
public static class FileSystemTools
{
    public const int MaxReadBytes = 256 * 1024;
    public const int MaxSearchFileBytes = 512 * 1024;

    public static IReadOnlyList<IToolHandler> CreateHandlers(
        Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> approvedRootsProvider) =>
    [
        new ListDirectoryToolHandler(approvedRootsProvider),
        new ReadFileToolHandler(approvedRootsProvider),
        new SearchFilesToolHandler(approvedRootsProvider),
        new CreateFileToolHandler(approvedRootsProvider),
        new EditFileToolHandler(approvedRootsProvider)
    ];

    internal static async Task<(bool Ok, string CanonicalPath, WorkspaceRoot? Root, string ErrorCode, string ErrorMessage)> ResolveTargetAsync(
        Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider,
        string? workspaceId,
        string? candidatePath,
        CancellationToken ct)
    {
        var roots = await rootsProvider(workspaceId, ct);
        if (roots.Count == 0)
        {
            return (false, string.Empty, null, "PATH_DENIED", "No approved workspace roots are registered.");
        }

        var pathToResolve = string.IsNullOrWhiteSpace(candidatePath) ? roots[0].CanonicalPath : candidatePath;
        if (!PathSafetyGuard.TryResolveApprovedPath(pathToResolve, roots, out var canonical, out var matchedRoot, out var reason))
        {
            return (false, string.Empty, null, "PATH_DENIED", reason);
        }

        return (true, canonical, matchedRoot, string.Empty, string.Empty);
    }

    internal static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static bool LooksBinary(byte[] bytes)
    {
        var probe = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < probe; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static ToolExecutionResult Fail(ToolInvocationRequest req, string toolName, string code, string message) =>
        new()
        {
            OperationId = req.OperationId,
            ToolName = toolName,
            Succeeded = false,
            ErrorCode = code,
            ErrorMessage = message,
            Verification = new VerificationOutcome(false, message)
        };
}

public sealed class ListDirectoryToolHandler : IToolHandler
{
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _rootsProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "fs.list_directory",
        Version = "1.0.0",
        Purpose = "List files and subdirectories inside an approved workspace root.",
        InputParameters =
        [
            new ToolParameterSpec("path", "string", false, "Directory path within an approved root (defaults to first approved root)."),
            new ToolParameterSpec("recursive", "boolean", false, "Whether to recurse into subdirectories."),
            new ToolParameterSpec("maxEntries", "integer", false, "Maximum entries to return (1-200).")
        ],
        OutputSchemaDescription = "JSON object with rootPath and entries array.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Verify listed paths remain inside approved root and exclude sensitive files.",
        Maturity = ToolMaturity.Supported
    };

    public ListDirectoryToolHandler(Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider) =>
        _rootsProvider = rootsProvider;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var requested = request.Arguments.TryGetValue("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
        var recursive = request.Arguments.TryGetValue("recursive", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        var maxEntries = request.Arguments.TryGetValue("maxEntries", out var mEl) && mEl.TryGetInt32(out var mv) ? Math.Clamp(mv, 1, 200) : 100;

        var resolved = await FileSystemTools.ResolveTargetAsync(_rootsProvider, request.WorkspaceId, requested, cancellationToken);
        if (!resolved.Ok)
        {
            return FileSystemTools.Fail(request, Definition.Name, resolved.ErrorCode, resolved.ErrorMessage);
        }

        if (!Directory.Exists(resolved.CanonicalPath))
        {
            return FileSystemTools.Fail(request, Definition.Name, "NOT_FOUND", $"Directory not found: '{resolved.CanonicalPath}'.");
        }

        var roots = await _rootsProvider(request.WorkspaceId, cancellationToken);
        var entries = new List<object>();
        var queue = new Queue<string>();
        queue.Enqueue(resolved.CanonicalPath);

        while (queue.Count > 0 && entries.Count < maxEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = queue.Dequeue();
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                continue;
            }

            foreach (var item in children)
            {
                if (entries.Count >= maxEntries) break;
                if (!PathSafetyGuard.TryResolveApprovedPath(item.FullName, roots, out var canonicalChild, out _, out _))
                {
                    continue;
                }

                var isDir = item is DirectoryInfo;
                var rel = Path.GetRelativePath(resolved.CanonicalPath, canonicalChild).Replace('\\', '/');
                entries.Add(new
                {
                    name = item.Name,
                    relativePath = rel,
                    isDirectory = isDir,
                    sizeBytes = item is FileInfo fi ? fi.Length : 0L,
                    lastWriteTimeUtc = item.LastWriteTimeUtc
                });

                if (isDir && recursive)
                {
                    queue.Enqueue(canonicalChild);
                }
            }
        }

        var payload = JsonSerializer.Serialize(new { directory = resolved.CanonicalPath, count = entries.Count, entries });
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = payload,
            Verification = new VerificationOutcome(true, $"Listed {entries.Count} approved entries in '{resolved.CanonicalPath}'.")
        };
    }
}

public sealed class ReadFileToolHandler : IToolHandler
{
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _rootsProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "fs.read_file",
        Version = "1.0.0",
        Purpose = "Read bounded UTF-8 text from a file within an approved workspace root.",
        InputParameters =
        [
            new ToolParameterSpec("path", "string", true, "File path inside an approved workspace root."),
            new ToolParameterSpec("startLine", "integer", false, "1-based starting line."),
            new ToolParameterSpec("maxLines", "integer", false, "Maximum lines to return (1-400).")
        ],
        OutputSchemaDescription = "JSON object with path, sha256, lineCount, truncated, and content.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert canonical path within approved root and SHA-256 hash computed.",
        Maturity = ToolMaturity.Supported
    };

    public ReadFileToolHandler(Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider) =>
        _rootsProvider = rootsProvider;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var requested = request.Arguments["path"].GetString() ?? string.Empty;
        var startLine = request.Arguments.TryGetValue("startLine", out var slEl) && slEl.TryGetInt32(out var sl) ? Math.Max(1, sl) : 1;
        var maxLines = request.Arguments.TryGetValue("maxLines", out var mlEl) && mlEl.TryGetInt32(out var ml) ? Math.Clamp(ml, 1, 400) : 250;

        var resolved = await FileSystemTools.ResolveTargetAsync(_rootsProvider, request.WorkspaceId, requested, cancellationToken);
        if (!resolved.Ok)
        {
            return FileSystemTools.Fail(request, Definition.Name, resolved.ErrorCode, resolved.ErrorMessage);
        }

        if (!File.Exists(resolved.CanonicalPath))
        {
            return FileSystemTools.Fail(request, Definition.Name, "NOT_FOUND", $"File not found: '{resolved.CanonicalPath}'.");
        }

        var fi = new FileInfo(resolved.CanonicalPath);
        if (fi.Length > FileSystemTools.MaxReadBytes)
        {
            return FileSystemTools.Fail(request, Definition.Name, "FILE_TOO_LARGE", $"File exceeds {FileSystemTools.MaxReadBytes / 1024} KB read limit.");
        }

        var bytes = await File.ReadAllBytesAsync(resolved.CanonicalPath, cancellationToken);
        if (FileSystemTools.LooksBinary(bytes))
        {
            return FileSystemTools.Fail(request, Definition.Name, "BINARY_FILE", "Binary files cannot be read as text.");
        }

        var hash = FileSystemTools.ComputeSha256Hex(bytes);
        var text = Encoding.UTF8.GetString(bytes);
        var allLines = text.Replace("\r\n", "\n").Split('\n');
        var slice = allLines.Skip(startLine - 1).Take(maxLines).ToArray();
        var truncated = (startLine - 1 + slice.Length) < allLines.Length;

        var payload = JsonSerializer.Serialize(new
        {
            path = resolved.CanonicalPath,
            sha256 = hash,
            totalLines = allLines.Length,
            startLine,
            returnedLines = slice.Length,
            truncated,
            content = $"<untrusted_file_content path=\"{resolved.CanonicalPath}\">\n{string.Join('\n', slice)}\n</untrusted_file_content>"
        });

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = payload,
            Verification = new VerificationOutcome(true, $"Read {slice.Length} line(s) from '{Path.GetFileName(resolved.CanonicalPath)}' (sha256={hash[..12]}...).")
        };
    }
}

public sealed class SearchFilesToolHandler : IToolHandler
{
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _rootsProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "fs.search",
        Version = "1.0.0",
        Purpose = "Search filenames and text content inside approved workspace roots.",
        InputParameters =
        [
            new ToolParameterSpec("query", "string", true, "Text or regex pattern to search."),
            new ToolParameterSpec("path", "string", false, "Directory path within an approved root."),
            new ToolParameterSpec("isRegex", "boolean", false, "Treat query as regular expression."),
            new ToolParameterSpec("maxResults", "integer", false, "Maximum matches (1-50).")
        ],
        OutputSchemaDescription = "JSON object with matches array (path, lineNumber, preview).",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert all matched paths lie within approved workspace roots.",
        Maturity = ToolMaturity.Supported
    };

    public SearchFilesToolHandler(Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider) =>
        _rootsProvider = rootsProvider;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var query = request.Arguments["query"].GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query))
        {
            return FileSystemTools.Fail(request, Definition.Name, "INVALID_ARGUMENTS", "Search query cannot be empty.");
        }

        var requestedPath = request.Arguments.TryGetValue("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
        var isRegex = request.Arguments.TryGetValue("isRegex", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        var maxResults = request.Arguments.TryGetValue("maxResults", out var mEl) && mEl.TryGetInt32(out var mv) ? Math.Clamp(mv, 1, 50) : 25;

        Regex? regex = null;
        if (isRegex)
        {
            try
            {
                regex = new Regex(query, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex)
            {
                return FileSystemTools.Fail(request, Definition.Name, "INVALID_ARGUMENTS", $"Invalid regex: {ex.Message}");
            }
        }

        var resolved = await FileSystemTools.ResolveTargetAsync(_rootsProvider, request.WorkspaceId, requestedPath, cancellationToken);
        if (!resolved.Ok)
        {
            return FileSystemTools.Fail(request, Definition.Name, resolved.ErrorCode, resolved.ErrorMessage);
        }

        if (!Directory.Exists(resolved.CanonicalPath))
        {
            return FileSystemTools.Fail(request, Definition.Name, "NOT_FOUND", $"Search root directory not found: '{resolved.CanonicalPath}'.");
        }

        var roots = await _rootsProvider(request.WorkspaceId, cancellationToken);
        var matches = new List<object>();
        var queue = new Queue<string>();
        queue.Enqueue(resolved.CanonicalPath);

        while (queue.Count > 0 && matches.Count < maxResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = queue.Dequeue();

            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                continue;
            }

            foreach (var item in children)
            {
                if (matches.Count >= maxResults) break;
                if (!PathSafetyGuard.TryResolveApprovedPath(item.FullName, roots, out var canonicalChild, out _, out _))
                {
                    continue;
                }

                if (item is DirectoryInfo)
                {
                    queue.Enqueue(canonicalChild);
                    continue;
                }

                if (item is not FileInfo fi) continue;

                // Match filename
                var nameHit = regex is not null
                    ? regex.IsMatch(fi.Name)
                    : fi.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (nameHit)
                {
                    matches.Add(new
                    {
                        path = canonicalChild,
                        lineNumber = 0,
                        matchType = "filename",
                        preview = fi.Name
                    });
                    if (matches.Count >= maxResults) break;
                }

                if (fi.Length > FileSystemTools.MaxSearchFileBytes) continue;

                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(canonicalChild, cancellationToken);
                }
                catch
                {
                    continue;
                }

                if (FileSystemTools.LooksBinary(bytes)) continue;

                var lines = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Split('\n');
                for (var idx = 0; idx < lines.Length && matches.Count < maxResults; idx++)
                {
                    var line = lines[idx];
                    var hit = regex is not null
                        ? regex.IsMatch(line)
                        : line.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (hit)
                    {
                        var trimmed = line.Trim();
                        matches.Add(new
                        {
                            path = canonicalChild,
                            lineNumber = idx + 1,
                            matchType = "content",
                            preview = trimmed.Length > 180 ? trimmed[..180] + "..." : trimmed
                        });
                    }
                }
            }
        }

        var payload = JsonSerializer.Serialize(new { root = resolved.CanonicalPath, query, count = matches.Count, matches });
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = payload,
            Verification = new VerificationOutcome(true, $"Found {matches.Count} match(es) inside approved root.")
        };
    }
}

public sealed class CreateFileToolHandler : IToolHandler
{
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _rootsProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "fs.create_file",
        Version = "1.0.0",
        Purpose = "Create a new text file inside a ReadWrite-approved workspace root (approval-gated).",
        InputParameters =
        [
            new ToolParameterSpec("path", "string", true, "Destination file path inside an approved ReadWrite root."),
            new ToolParameterSpec("content", "string", true, "UTF-8 file content."),
            new ToolParameterSpec("overwrite", "boolean", false, "Whether to overwrite an existing file (default false).")
        ],
        OutputSchemaDescription = "JSON object with path, sha256, and byteCount.",
        PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
        SideEffectClass = ToolSideEffectClass.LocalMutation,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Re-read created file bytes and assert SHA-256 hash matches written payload.",
        Maturity = ToolMaturity.Supported
    };

    public CreateFileToolHandler(Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider) =>
        _rootsProvider = rootsProvider;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var requested = request.Arguments["path"].GetString() ?? string.Empty;
        var content = request.Arguments["content"].GetString() ?? string.Empty;
        var overwrite = request.Arguments.TryGetValue("overwrite", out var ovEl) && ovEl.ValueKind == JsonValueKind.True;

        var resolved = await FileSystemTools.ResolveTargetAsync(_rootsProvider, request.WorkspaceId, requested, cancellationToken);
        if (!resolved.Ok)
        {
            return FileSystemTools.Fail(request, Definition.Name, resolved.ErrorCode, resolved.ErrorMessage);
        }

        if (File.Exists(resolved.CanonicalPath) && !overwrite)
        {
            return FileSystemTools.Fail(request, Definition.Name, "ALREADY_EXISTS", $"File already exists and overwrite=false: '{resolved.CanonicalPath}'.");
        }

        var parentDir = Path.GetDirectoryName(resolved.CanonicalPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var expectedBytes = Encoding.UTF8.GetBytes(content);
        var expectedHash = FileSystemTools.ComputeSha256Hex(expectedBytes);
        await File.WriteAllBytesAsync(resolved.CanonicalPath, expectedBytes, cancellationToken);

        var actualBytes = await File.ReadAllBytesAsync(resolved.CanonicalPath, cancellationToken);
        var actualHash = FileSystemTools.ComputeSha256Hex(actualBytes);
        var verified = string.Equals(expectedHash, actualHash, StringComparison.Ordinal);

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = verified,
            OutputJson = JsonSerializer.Serialize(new { path = resolved.CanonicalPath, sha256 = actualHash, byteCount = actualBytes.Length }),
            Verification = new VerificationOutcome(verified, verified
                ? $"Verified created file '{Path.GetFileName(resolved.CanonicalPath)}' (sha256={actualHash[..12]}...)."
                : "Post-write hash verification failed.")
        };
    }
}

public sealed class EditFileToolHandler : IToolHandler
{
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _rootsProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "fs.edit_file",
        Version = "1.0.0",
        Purpose = "Apply a targeted text replacement inside a ReadWrite-approved workspace file (approval-gated).",
        InputParameters =
        [
            new ToolParameterSpec("path", "string", true, "Existing file path inside an approved ReadWrite root."),
            new ToolParameterSpec("oldText", "string", true, "Exact text segment to replace."),
            new ToolParameterSpec("newText", "string", true, "Replacement text."),
            new ToolParameterSpec("expectedSha256", "string", false, "Optional prior file SHA-256 hash to detect concurrent edits.")
        ],
        OutputSchemaDescription = "JSON object with path, previousSha256, newSha256.",
        PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
        SideEffectClass = ToolSideEffectClass.LocalMutation,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Assert expected target match, verify concurrent-edit hash, and re-verify new SHA-256.",
        Maturity = ToolMaturity.Supported
    };

    public EditFileToolHandler(Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> rootsProvider) =>
        _rootsProvider = rootsProvider;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var requested = request.Arguments["path"].GetString() ?? string.Empty;
        var oldText = request.Arguments["oldText"].GetString() ?? string.Empty;
        var newText = request.Arguments["newText"].GetString() ?? string.Empty;
        var expectedHash = request.Arguments.TryGetValue("expectedSha256", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() : null;

        var resolved = await FileSystemTools.ResolveTargetAsync(_rootsProvider, request.WorkspaceId, requested, cancellationToken);
        if (!resolved.Ok)
        {
            return FileSystemTools.Fail(request, Definition.Name, resolved.ErrorCode, resolved.ErrorMessage);
        }

        if (!File.Exists(resolved.CanonicalPath))
        {
            return FileSystemTools.Fail(request, Definition.Name, "NOT_FOUND", $"File not found: '{resolved.CanonicalPath}'.");
        }

        var existingBytes = await File.ReadAllBytesAsync(resolved.CanonicalPath, cancellationToken);
        if (FileSystemTools.LooksBinary(existingBytes))
        {
            return FileSystemTools.Fail(request, Definition.Name, "BINARY_FILE", "Binary files cannot be edited as text.");
        }

        var previousHash = FileSystemTools.ComputeSha256Hex(existingBytes);
        if (!string.IsNullOrWhiteSpace(expectedHash) &&
            !string.Equals(previousHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return FileSystemTools.Fail(request, Definition.Name, "CONCURRENT_MODIFICATION", "File changed externally since last read; re-read before editing.");
        }

        var currentText = Encoding.UTF8.GetString(existingBytes);
        var idx = currentText.IndexOf(oldText, StringComparison.Ordinal);
        if (idx < 0)
        {
            return FileSystemTools.Fail(request, Definition.Name, "TARGET_NOT_FOUND", "Specified oldText was not found in the file.");
        }

        var updatedText = string.Concat(currentText.AsSpan(0, idx), newText, currentText.AsSpan(idx + oldText.Length));
        var updatedBytes = Encoding.UTF8.GetBytes(updatedText);
        var expectedNewHash = FileSystemTools.ComputeSha256Hex(updatedBytes);
        await File.WriteAllBytesAsync(resolved.CanonicalPath, updatedBytes, cancellationToken);

        var verifyBytes = await File.ReadAllBytesAsync(resolved.CanonicalPath, cancellationToken);
        var actualNewHash = FileSystemTools.ComputeSha256Hex(verifyBytes);
        var verified = string.Equals(expectedNewHash, actualNewHash, StringComparison.Ordinal);

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = verified,
            OutputJson = JsonSerializer.Serialize(new { path = resolved.CanonicalPath, previousSha256 = previousHash, newSha256 = actualNewHash }),
            Verification = new VerificationOutcome(verified, verified
                ? $"Verified edit to '{Path.GetFileName(resolved.CanonicalPath)}' (sha256={actualNewHash[..12]}...)."
                : "Post-edit hash verification failed.")
        };
    }
}
