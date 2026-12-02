using System.Text.RegularExpressions;
using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Security;

/// <summary>
/// Enforces canonical workspace root containment, intermediate symlink/junction checks, and secret/root exclusions.
/// </summary>
public static class PathSafetyGuard
{
    private static readonly string[] DefaultBlockedNames =
    [
        ".env", "id_rsa", "id_ed25519", "credentials.json", "secrets.json"
    ];

    private static readonly string[] DefaultBlockedExtensions =
    [
        ".pem", ".key", ".pfx", ".p12"
    ];

    private static readonly string[] DefaultBlockedSegments =
    [
        ".git", "bin", "obj", "node_modules"
    ];

    public static bool IsPathWithinApprovedRoots(
        string candidatePath,
        IReadOnlyList<WorkspaceRoot> approvedRoots,
        out string canonicalPath,
        out string denialReason) =>
        TryResolveApprovedPath(candidatePath, approvedRoots, out canonicalPath, out _, out denialReason);

    public static bool TryResolveApprovedPath(
        string candidatePath,
        IReadOnlyList<WorkspaceRoot> approvedRoots,
        out string canonicalPath,
        out WorkspaceRoot? matchedRoot,
        out string denialReason)
    {
        canonicalPath = string.Empty;
        matchedRoot = null;
        denialReason = string.Empty;

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            denialReason = "Target path is empty.";
            return false;
        }

        if (candidatePath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            candidatePath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            candidatePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            denialReason = "UNC and raw Win32 device paths are blocked by default.";
            return false;
        }

        if (approvedRoots.Count == 0)
        {
            denialReason = "No approved workspace roots are registered.";
            return false;
        }

        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(candidatePath);
        }
        catch (Exception ex)
        {
            denialReason = $"Invalid path syntax: {ex.Message}";
            return false;
        }

        var resolvedTarget = ResolveFinalTarget(fullCandidate);
        if (IsExcludedSensitivePath(resolvedTarget) || IsExcludedSensitivePath(fullCandidate))
        {
            denialReason = "Target path matches a protected/excluded secret or build directory rule.";
            return false;
        }

        foreach (var root in approvedRoots)
        {
            var fullRoot = Path.GetFullPath(root.CanonicalPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var resolvedRoot = ResolveFinalTarget(fullRoot);

            if (IsSubPathOf(resolvedTarget, resolvedRoot))
            {
                var relPath = Path.GetRelativePath(resolvedRoot, resolvedTarget);
                if (relPath != "." && MatchesAnyExcludeRule(relPath, root.ExcludeRules))
                {
                    denialReason = "Target path matches a workspace root exclusion rule.";
                    return false;
                }

                canonicalPath = resolvedTarget;
                matchedRoot = root;
                return true;
            }
        }

        denialReason = "Target path is outside all approved workspace roots.";
        return false;
    }

    public static bool IsExcludedSensitivePath(string fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        if (DefaultBlockedNames.Any(n => fileName.Equals(n, StringComparison.OrdinalIgnoreCase)) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = Path.GetExtension(fullPath);
        if (DefaultBlockedExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var segments = fullPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        return segments.Any(seg => DefaultBlockedSegments.Any(b => seg.Equals(b, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool MatchesAnyExcludeRule(string relativePath, IReadOnlyList<string>? excludeRules)
    {
        if (excludeRules is null || excludeRules.Count == 0)
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(normalized);

        foreach (var rawRule in excludeRules)
        {
            if (string.IsNullOrWhiteSpace(rawRule))
            {
                continue;
            }

            var rule = rawRule.Trim().Replace('\\', '/').TrimStart('/');
            if (rule.EndsWith("/**", StringComparison.Ordinal))
            {
                var prefix = rule[..^3];
                if (normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (!rule.Contains('/') && GlobMatch(fileName, rule))
            {
                return true;
            }
            else if (GlobMatch(normalized, rule))
            {
                return true;
            }
        }

        return false;
    }

    private static bool GlobMatch(string input, string pattern)
    {
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", @"[^/]*")
            .Replace(@"\?", @"[^/]") + "$";
        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase);
    }

    private static string ResolveFinalTarget(string fullPath)
    {
        try
        {
            // Walk every existing segment from drive root down to resolve intermediate directory symlinks/junctions.
            var root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrEmpty(root))
            {
                var remainder = fullPath[root.Length..];
                var parts = remainder.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);

                var current = root;
                for (var i = 0; i < parts.Length; i++)
                {
                    current = Path.Combine(current, parts[i]);
                    if (Directory.Exists(current))
                    {
                        var dirInfo = new DirectoryInfo(current);
                        var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                        if (!string.IsNullOrEmpty(resolved))
                        {
                            current = resolved;
                        }
                    }
                    else if (File.Exists(current))
                    {
                        var fileInfo = new FileInfo(current);
                        var resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                        if (!string.IsNullOrEmpty(resolved))
                        {
                            current = resolved;
                        }
                    }
                    else
                    {
                        // Append remaining non-existent tail segments onto the resolved existing ancestor.
                        for (var j = i + 1; j < parts.Length; j++)
                        {
                            current = Path.Combine(current, parts[j]);
                        }
                        return current;
                    }
                }

                return current;
            }
        }
        catch
        {
            // Fall through to fullPath; containment check still applies.
        }

        return fullPath;
    }

    private static bool IsSubPathOf(string candidate, string root)
    {
        var normalizedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (normalizedCandidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }
}
